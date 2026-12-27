using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using KeyTrace.Updates;

namespace KeyTrace.Bridge;

internal sealed class LocalBridgeServer(string baseDir, Func<bool> isPaused, Func<long?> getLastEventTs) : IDisposable
{
    private const string DatePattern = @"[0-9]{4}-[0-9]{2}-[0-9]{2}";
    private const int MaxWebBackupBytes = 15 * 1024 * 1024;
    private readonly string _events = Path.Combine(baseDir, "events");
    private readonly string _webBackupPath = Path.Combine(baseDir, "web-backup.json");
    private readonly string _webBackupBakPath = Path.Combine(baseDir, "web-backup.json.bak");
    private readonly string _webBackupTmpPath = Path.Combine(baseDir, "web-backup.json.tmp");
    private readonly object _backupLock = new();
    private HttpListener? _listener;

    internal int? BindError { get; private set; }
    public int? Port { get; private set; }
    public bool IsRunning => _listener?.IsListening == true;

    public void Start()
    {
        if (IsRunning) return;

        for (int port = 18321; port <= 18325; port++)
        {
            HttpListener? candidate = null;
            try
            {
                candidate = new HttpListener();
                candidate.Prefixes.Add($"http://127.0.0.1:{port}/");
                candidate.Start();
                _listener = candidate;
                BindError = null;
                Port = port;
                _ = ListenAsync(candidate);
                return;
            }
            catch (Exception ex) when (ex is HttpListenerException or InvalidOperationException or NotSupportedException)
            {
                candidate?.Close();
                BindError = (ex as HttpListenerException)?.ErrorCode;
                System.Diagnostics.Debug.WriteLine(ex.Message);
            }
        }
    }

    public void Dispose()
    {
        _listener?.Close();
        _listener = null;
        Port = null;
    }

    private async Task ListenAsync(HttpListener listener)
    {
        try
        {
            while (listener.IsListening)
            {
                HttpListenerContext context = await listener.GetContextAsync().ConfigureAwait(false);
                _ = ServeAsync(context);
            }
        }
        catch (Exception ex) when (ex is HttpListenerException or InvalidOperationException)
        {
            System.Diagnostics.Debug.WriteLine(ex.Message);
        }
    }

    private async Task ServeAsync(HttpListenerContext context)
    {
        using HttpListenerResponse target = context.Response;
        HttpListenerRequest request = context.Request;
        try
        {
            string? requestBody = null;
            bool payloadTooLarge = false;
            if (string.Equals(request.HttpMethod, "PUT", StringComparison.OrdinalIgnoreCase))
            {
                if (request.ContentLength64 > MaxWebBackupBytes)
                {
                    payloadTooLarge = true;
                }
                else
                {
                    (requestBody, payloadTooLarge) = await ReadBodyLimitedAsync(request.InputStream, MaxWebBackupBytes).ConfigureAwait(false);
                }
            }

            using var response = payloadTooLarge
                ? BuildPayloadTooLarge(request.Headers["Origin"] ?? "")
                : Handle(request.HttpMethod, request.RawUrl ?? "", request.Headers["Origin"] ?? "", requestBody);
            target.StatusCode = (int)response.StatusCode;
            foreach (var header in response.Headers)
            {
                target.Headers[header.Key] = string.Join(", ", header.Value);
            }
            if (response.Content.Headers.ContentType is { } contentType)
            {
                target.ContentType = contentType.ToString();
            }
            await response.Content.CopyToAsync(target.OutputStream).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex.Message);
            target.Abort();
        }
    }

    private static bool IsAllowedOrigin(string origin) =>
        origin is "https://app.keytrace.me" or "https://keytrace.me" ||
        (Regex.IsMatch(origin, @"^http://(?:localhost|127\.0\.0\.1):[0-9]{1,5}\z") &&
         Uri.TryCreate(origin, UriKind.Absolute, out _));

    private static void ApplyCommonHeaders(HttpResponseMessage response, string origin, bool allowed)
    {
        if (allowed)
        {
            response.Headers.Add("Access-Control-Allow-Origin", origin);
            response.Headers.Add("Vary", "Origin");
            response.Headers.Add("Access-Control-Allow-Methods", "GET, PUT, OPTIONS");
            response.Headers.Add("Access-Control-Allow-Headers", "Content-Type");
            response.Headers.Add("Access-Control-Allow-Private-Network", "true");
        }
        response.Headers.Add("Cache-Control", "no-store");
    }

    private static HttpResponseMessage BuildPayloadTooLarge(string origin)
    {
        HttpResponseMessage response = new(HttpStatusCode.RequestEntityTooLarge);
        ApplyCommonHeaders(response, origin, IsAllowedOrigin(origin));
        response.Content = JsonContent.Create(new { ok = false, error = "payload_too_large" });
        return response;
    }

    private static async Task<(string? Body, bool TooLarge)> ReadBodyLimitedAsync(Stream stream, int maxBytes)
    {
        using MemoryStream ms = new();
        byte[] buffer = new byte[16384];
        int total = 0;
        while (true)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length)).ConfigureAwait(false);
            if (read <= 0) break;
            total += read;
            if (total > maxBytes)
            {
                return (null, true);
            }
            ms.Write(buffer, 0, read);
        }
        return (Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length), false);
    }

    internal HttpResponseMessage Handle(string method, string rawUrl, string origin, string? requestBody = null)
    {
        HttpResponseMessage response = new();
        try
        {
            bool allowed = IsAllowedOrigin(origin);
            ApplyCommonHeaders(response, origin, allowed);

            if (method == "OPTIONS")
            {
                response.StatusCode = HttpStatusCode.NoContent;
                return response;
            }

            string[] parts = rawUrl.Split('?', 2);
            string path = parts[0];
            string query = parts.Length > 1 ? parts[1] : "";

            if (method == "PUT")
            {
                if (path != "/v1/web-backup")
                {
                    response.StatusCode = HttpStatusCode.MethodNotAllowed;
                    return response;
                }
                if (!string.IsNullOrEmpty(origin) && !allowed)
                {
                    response.StatusCode = HttpStatusCode.Forbidden;
                    return response;
                }
                return HandlePutWebBackup(response, requestBody);
            }

            if (method != "GET")
            {
                response.StatusCode = HttpStatusCode.MethodNotAllowed;
                return response;
            }

            if (path == "/v1/web-backup")
            {
                return HandleGetWebBackup(response);
            }

            // 零明文隐私架构：彻底移除 /v1/days 与 /v1/day/{date} 原始日志接口，仅提供脱敏聚合统计
            if (path is not ("/v1/health" or "/v1/summary" or "/v1/sync"))
            {
                response.StatusCode = HttpStatusCode.NotFound;
                return response;
            }

            var days = ListDays();
            string todayDate = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            long todayBytes = days.Find(day => day.date == todayDate)?.size ?? 0L;
            bool paused = isPaused();

            if (path == "/v1/health")
            {
                response.Content = JsonContent.Create(new
                {
                    ok = true,
                    version = UpdateService.GetDesktopVersion(),
                    port = Port,
                    paused,
                    active = !paused,
                    todayDate,
                    todayBytes,
                    daysAvailable = days.Count,
                    lastEventTs = getLastEventTs(),
                    privacyMode = "zero-plaintext",
                    webBackupSupported = true,
                    hasWebBackup = HasValidWebBackup(),
                });
                return response;
            }

            if (path == "/v1/summary")
            {
                int reqDays = ParseQueryInt(query, "days", 14);
                object summary = BridgeStatsService.BuildSummary(
                    _events,
                    reqDays,
                    active: !paused,
                    liveLastEventTs: getLastEventTs(),
                    todayBytes,
                    daysAvailable: days.Count);
                response.Content = JsonContent.Create(summary);
                return response;
            }

            long sinceTs = ParseQueryLong(query, "since", 0);
            bool migrate = ParseQueryInt(query, "migrate", 0) == 1;
            object sync = BridgeStatsService.BuildSync(_events, sinceTs, migrate);
            response.Content = JsonContent.Create(sync);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex.ToString());
            response.StatusCode = ex is FileNotFoundException or DirectoryNotFoundException
                ? HttpStatusCode.NotFound : HttpStatusCode.InternalServerError;
        }
        return response;
    }

    private bool HasValidWebBackup()
    {
        lock (_backupLock)
        {
            return TryReadValidBackupJson(_webBackupPath) is not null ||
                   TryReadValidBackupJson(_webBackupBakPath) is not null;
        }
    }

    private static bool IsValidBackupJson(string json)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            bool hasResults = doc.RootElement.TryGetProperty("results", out JsonElement r) && r.ValueKind == JsonValueKind.Array;
            bool hasSettings = doc.RootElement.TryGetProperty("settings", out JsonElement s) && s.ValueKind == JsonValueKind.Object;
            return hasResults || hasSettings;
        }
        catch
        {
            return false;
        }
    }

    private static bool HasMeaningfulBackupContent(string json)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            if (doc.RootElement.TryGetProperty("results", out JsonElement r) &&
                r.ValueKind == JsonValueKind.Array &&
                r.GetArrayLength() > 0)
            {
                return true;
            }
            if (doc.RootElement.TryGetProperty("settings", out JsonElement s) &&
                s.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty _ in s.EnumerateObject())
                {
                    return true;
                }
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static string? TryReadValidBackupJson(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            FileInfo info = new(path);
            if (info.Length <= 0 || info.Length > MaxWebBackupBytes) return null;
            string text = File.ReadAllText(path, Encoding.UTF8);
            return IsValidBackupJson(text) ? text : null;
        }
        catch
        {
            return null;
        }
    }

    private HttpResponseMessage HandleGetWebBackup(HttpResponseMessage response)
    {
        string? json;
        lock (_backupLock)
        {
            json = TryReadValidBackupJson(_webBackupPath) ?? TryReadValidBackupJson(_webBackupBakPath);
        }
        if (json is null)
        {
            response.StatusCode = HttpStatusCode.NotFound;
            return response;
        }
        response.StatusCode = HttpStatusCode.OK;
        response.Content = new StringContent(json, Encoding.UTF8, "application/json");
        return response;
    }

    private HttpResponseMessage HandlePutWebBackup(HttpResponseMessage response, string? requestBody)
    {
        if (string.IsNullOrWhiteSpace(requestBody))
        {
            response.StatusCode = HttpStatusCode.BadRequest;
            response.Content = JsonContent.Create(new { ok = false, error = "invalid_backup_payload" });
            return response;
        }
        byte[] utf8Bytes = Encoding.UTF8.GetBytes(requestBody);
        if (utf8Bytes.Length > MaxWebBackupBytes)
        {
            response.StatusCode = HttpStatusCode.RequestEntityTooLarge;
            response.Content = JsonContent.Create(new { ok = false, error = "payload_too_large" });
            return response;
        }
        if (!IsValidBackupJson(requestBody))
        {
            response.StatusCode = HttpStatusCode.BadRequest;
            response.Content = JsonContent.Create(new { ok = false, error = "invalid_backup_payload" });
            return response;
        }

        lock (_backupLock)
        {
            if (!HasMeaningfulBackupContent(requestBody))
            {
                string? existing = TryReadValidBackupJson(_webBackupPath) ?? TryReadValidBackupJson(_webBackupBakPath);
                if (existing is not null && HasMeaningfulBackupContent(existing))
                {
                    response.StatusCode = HttpStatusCode.Conflict;
                    response.Content = JsonContent.Create(new { ok = false, error = "empty_overwrite_prevented" });
                    return response;
                }
            }

            Directory.CreateDirectory(baseDir);
            File.WriteAllBytes(_webBackupTmpPath, utf8Bytes);
            if (File.Exists(_webBackupPath))
            {
                File.Copy(_webBackupPath, _webBackupBakPath, overwrite: true);
            }
            File.Move(_webBackupTmpPath, _webBackupPath, overwrite: true);
        }

        response.StatusCode = HttpStatusCode.OK;
        response.Content = JsonContent.Create(new
        {
            ok = true,
            bytes = utf8Bytes.Length,
            updatedAt = DateTimeOffset.UtcNow.ToString("O"),
        });
        return response;
    }

    private sealed record Day(string date, long size, long mtimeMs, bool gzip);

    private List<Day> ListDays()
    {
        SortedDictionary<string, Day> days = new(StringComparer.Ordinal);
        if (!Directory.Exists(_events)) return [];

        foreach (FileInfo file in new DirectoryInfo(_events).EnumerateFiles())
        {
            if (!Regex.IsMatch(file.Name, "^" + DatePattern + @"\.jsonl(\.gz)?\z")) continue;
            string date = file.Name[..10];
            bool gzip = file.Extension == ".gz";
            if (gzip && days.ContainsKey(date)) continue;
            long modified = new DateTimeOffset(file.LastWriteTimeUtc).ToUnixTimeMilliseconds();
            days[date] = new Day(date, file.Length, modified, gzip);
        }
        return [.. days.Values];
    }

    private static int ParseQueryInt(string query, string key, int fallback) =>
        int.TryParse(GetQueryParam(query, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : fallback;

    private static long ParseQueryLong(string query, string key, long fallback) =>
        long.TryParse(GetQueryParam(query, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out long v) ? v : fallback;

    private static string? GetQueryParam(string query, string key)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        foreach (string pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] kv = pair.Split('=', 2);
            if (kv.Length == 2 && kv[0].Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                return Uri.UnescapeDataString(kv[1]);
            }
        }
        return null;
    }
}

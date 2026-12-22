using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using KeyTrace.Updates;

namespace KeyTrace.Bridge;

internal sealed class LocalBridgeServer(string baseDir, Func<bool> isPaused, Func<long?> getLastEventTs) : IDisposable
{
    private const string DatePattern = @"[0-9]{4}-[0-9]{2}-[0-9]{2}";
    private readonly string _events = Path.Combine(baseDir, "events");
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
            using var response = Handle(request.HttpMethod, request.RawUrl ?? "", request.Headers["Origin"] ?? "");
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

    internal HttpResponseMessage Handle(string method, string rawUrl, string origin)
    {
        HttpResponseMessage response = new();
        try
        {
            bool allowed = origin is "https://app.keytrace.me" or "https://keytrace.me" ||
                (Regex.IsMatch(origin, @"^http://(?:localhost|127\.0\.0\.1):[0-9]{1,5}\z") &&
                 Uri.TryCreate(origin, UriKind.Absolute, out _));
            if (allowed)
            {
                response.Headers.Add("Access-Control-Allow-Origin", origin);
                response.Headers.Add("Vary", "Origin");
                response.Headers.Add("Access-Control-Allow-Methods", "GET, OPTIONS");
                response.Headers.Add("Access-Control-Allow-Headers", "Content-Type");
                response.Headers.Add("Access-Control-Allow-Private-Network", "true");
            }
            response.Headers.Add("Cache-Control", "no-store");

            if (method != "GET")
            {
                response.StatusCode = method == "OPTIONS" ? HttpStatusCode.NoContent : HttpStatusCode.MethodNotAllowed;
                return response;
            }

            string[] parts = rawUrl.Split('?', 2);
            string path = parts[0];
            string query = parts.Length > 1 ? parts[1] : "";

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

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
    private const string DayPrefix = "/v1/day/";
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

            // Validate before URI normalization can collapse traversal segments.
            string path = rawUrl.Split('?', 2)[0];
            if (path == "/v1/day" || path.StartsWith(DayPrefix, StringComparison.Ordinal))
            {
                string date = path.Length > DayPrefix.Length ? path[DayPrefix.Length..] : "";
                if (!Regex.IsMatch(date, "^" + DatePattern + @"\z"))
                {
                    response.StatusCode = HttpStatusCode.BadRequest;
                    return response;
                }

                string file = Path.Combine(_events, date + ".jsonl");
                bool gzip = !File.Exists(file);
                FileStream input = new(gzip ? file + ".gz" : file, FileMode.Open,
                    FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true);
                // Disposing the response closes the stream, including the underlying gzip file.
                response.Content = new StreamContent(gzip ? new GZipStream(input, CompressionMode.Decompress) : input);
                response.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("text/plain; charset=utf-8");
                return response;
            }

            if (path is not ("/v1/health" or "/v1/days"))
            {
                response.StatusCode = HttpStatusCode.NotFound;
                return response;
            }

            var days = ListDays();
            if (path == "/v1/days")
            {
                response.Content = JsonContent.Create(new { days });
                return response;
            }

            string todayDate = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            bool paused = isPaused();
            response.Content = JsonContent.Create(new
            {
                ok = true, version = UpdateService.GetDesktopVersion(), port = Port,
                paused, active = !paused, todayDate,
                todayBytes = days.Find(day => day.date == todayDate)?.size ?? 0L,
                daysAvailable = days.Count, lastEventTs = getLastEventTs()
            });
        }
        catch (Exception ex)
        {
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
}

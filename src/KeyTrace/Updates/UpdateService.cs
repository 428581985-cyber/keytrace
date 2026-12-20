using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace KeyTrace.Updates;

internal sealed record ReleaseInfo(
    string TagName,
    string HtmlUrl,
    string Body,
    string? ZipAssetName,
    string? ZipDownloadUrl,
    string? ChecksumsUrl,
    bool IsSuiteInstaller = false);

internal sealed record UpdateCheckResult(
    string CurrentVersion,
    ReleaseInfo? Latest,
    bool HasUpdate,
    string? ErrorMessage);

internal sealed record UpdateProgress(
    string Message,
    double? Percent = null);

/// <summary>
/// 手动触发的 GitHub Releases 检查更新与一键自更新服务。
/// 严格遵循离线隐私原则：除非用户主动点击「检查更新」，否则绝不发起任何网络请求；
/// 更新过程仅替换程序目录文件，绝不触碰 ~/.keytrace/ 中的历史记录与配置。
/// </summary>
internal static class UpdateService
{
    internal const string RepoReleasesPageUrl = "https://github.com/428581985-cyber/keytrace/releases";
    internal const string SuiteReleasesPageUrl = "https://github.com/428581985-cyber/keytrace-web/releases";
    private const string LatestReleaseApiUrl = "https://api.github.com/repos/428581985-cyber/keytrace/releases/latest";
    private const string LatestSuiteReleaseApiUrl = "https://api.github.com/repos/428581985-cyber/keytrace-web/releases/latest";

    internal static string? TryGetSuiteRoot()
    {
        string? exeDir = Path.GetDirectoryName(Environment.ProcessPath);
        if (string.IsNullOrWhiteSpace(exeDir))
        {
            return null;
        }

        string? suiteRoot = Path.GetDirectoryName(exeDir);
        if (string.IsNullOrWhiteSpace(suiteRoot))
        {
            return null;
        }

        return File.Exists(Path.Combine(suiteRoot, "web", "index.js")) ? suiteRoot : null;
    }

    internal static bool IsSuiteInstall => TryGetSuiteRoot() is not null;

    internal static string ActiveReleasesPageUrl => IsSuiteInstall ? SuiteReleasesPageUrl : RepoReleasesPageUrl;

    internal const string BuiltInChangelog =
        "v0.4.5\r\n" +
        "- 新增两层快捷键与输入场景过滤：自动过滤 Ctrl/Alt/Win 组合快捷键与 F1–F24 功能键，并默认通过 UIA 焦点识别「仅在文本输入框内录制」（网页看视频按空格、按单键快捷键不再污染打字统计，可在设置页热切换）。\r\n" +
        "- 桌面端与套件统一版本号，修复旧套件版本号混显问题。\r\n" +
        "- 下载更新新增可视化翠绿进度条，实时显示已下载 MB 与百分比。\r\n" +
        "- 套件静默自更新完成后只弹出 KeyTrace 主窗口，不再强行弹浏览器。\r\n" +
        "- 网页端新增全拼/双拼与模糊音自动识别（永久忽略）、模糊音方块视觉合并、停滞检测算法优化，以及 Windows 侧边栏直链下载 .exe。\r\n\r\n" +
        "v0.4.4\r\n" +
        "- 套件模式支持双端一键联动自更新（桌面端 + 本地网页 + 启动脚本一次性同步升级，保留全部本地打字数据）。\r\n" +
        "- 新增「嵌入任务栏」极简单行状态模式、4 板块设置页、开机自启与透明镂空翠绿 K 图标。\r\n" +
        "- 更新日志支持 Markdown 富文本排版渲染，主窗口与右键菜单新增「打开练习页面」。";

    public static string GetCurrentVersion()
    {
        string? suiteRoot = TryGetSuiteRoot();
        if (!string.IsNullOrWhiteSpace(suiteRoot))
        {
            string verFile = Path.Combine(suiteRoot, "suite-version.txt");
            if (File.Exists(verFile))
            {
                try
                {
                    string raw = File.ReadAllText(verFile, Encoding.UTF8).Trim();
                    if (!string.IsNullOrWhiteSpace(raw))
                    {
                        return raw.StartsWith('v') || raw.StartsWith('V') ? raw : "v" + raw;
                    }
                }
                catch
                {
                    // Fall back to legacy marker below
                }
            }

            return "v0.0.0";
        }

        return GetDesktopVersion();
    }

    public static string GetDisplayVersionLabel()
    {
        if (IsSuiteInstall)
        {
            string ver = GetCurrentVersion();
            return ver == "v0.0.0" ? "KeyTrace Suite 旧版" : $"KeyTrace Suite {ver}";
        }

        return $"KeyTrace {GetDesktopVersion()}";
    }

    public static string GetDesktopVersion()
    {
        Assembly assembly = typeof(UpdateService).Assembly;
        string? info = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            int plus = info.IndexOf('+');
            string clean = plus >= 0 ? info[..plus] : info;
            return clean.StartsWith('v') || clean.StartsWith('V') ? clean : "v" + clean;
        }

        Version? v = assembly.GetName().Version;
        return v is null ? "v0.1.0" : $"v{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
    }

    public static bool IsNewerVersion(string currentVersion, string latestVersion)
    {
        if (!TryParseSemVer(currentVersion, out Version? cur) ||
            !TryParseSemVer(latestVersion, out Version? lat))
        {
            return false;
        }

        return lat > cur;
    }

    internal static bool TryParseSemVer(string raw, out Version? version)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string s = raw.Trim();
        if (s.StartsWith('v') || s.StartsWith('V'))
        {
            s = s[1..];
        }

        int cut = s.IndexOfAny(['-', '+']);
        if (cut >= 0)
        {
            s = s[..cut];
        }

        string[] parts = s.Split('.');
        if (parts.Length < 2 || parts.Length > 3)
        {
            return false;
        }

        if (!int.TryParse(parts[0], out int major) || !int.TryParse(parts[1], out int minor))
        {
            return false;
        }

        int patch = 0;
        if (parts.Length == 3 && !int.TryParse(parts[2], out patch))
        {
            return false;
        }

        if (major < 0 || minor < 0 || patch < 0)
        {
            return false;
        }

        version = new Version(major, minor, patch);
        return true;
    }

    internal static ReleaseInfo? ParseReleaseJson(string json, bool preferSuiteInstaller = false)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string tagName = root.TryGetProperty("tag_name", out JsonElement tagEl) && tagEl.ValueKind == JsonValueKind.String
            ? tagEl.GetString() ?? ""
            : "";
        if (string.IsNullOrWhiteSpace(tagName))
        {
            return null;
        }

        string defaultPage = preferSuiteInstaller ? SuiteReleasesPageUrl : RepoReleasesPageUrl;
        string htmlUrl = root.TryGetProperty("html_url", out JsonElement urlEl) && urlEl.ValueKind == JsonValueKind.String
            ? urlEl.GetString() ?? defaultPage
            : defaultPage;
        string body = root.TryGetProperty("body", out JsonElement bodyEl) && bodyEl.ValueKind == JsonValueKind.String
            ? bodyEl.GetString() ?? ""
            : "";

        string? assetName = null;
        string? assetUrl = null;
        bool isSuiteInstaller = false;
        string? sumsUrl = null;
        if (root.TryGetProperty("assets", out JsonElement assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement asset in assetsEl.EnumerateArray())
            {
                string name = asset.TryGetProperty("name", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.String
                    ? nEl.GetString() ?? ""
                    : "";
                string dl = asset.TryGetProperty("browser_download_url", out JsonElement dEl) && dEl.ValueKind == JsonValueKind.String
                    ? dEl.GetString() ?? ""
                    : "";
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(dl))
                {
                    continue;
                }

                if (name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                {
                    sumsUrl = dl;
                }
                else if (preferSuiteInstaller &&
                    name.StartsWith("KeyTrace-Suite-Setup-", StringComparison.OrdinalIgnoreCase) &&
                    name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    assetName = name;
                    assetUrl = dl;
                    isSuiteInstaller = true;
                }
                else if (!isSuiteInstaller && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    bool isPreferred = preferSuiteInstaller
                        ? name.StartsWith("KeyTrace-Suite-", StringComparison.OrdinalIgnoreCase)
                        : name.Contains("win-x64", StringComparison.OrdinalIgnoreCase);
                    if (assetUrl is null || isPreferred)
                    {
                        assetName = name;
                        assetUrl = dl;
                    }
                }
            }
        }

        return new ReleaseInfo(tagName, htmlUrl, body, assetName, assetUrl, sumsUrl, isSuiteInstaller);
    }

    internal static string? ParseSha256ForAsset(string sumsText, string assetName)
    {
        if (string.IsNullOrWhiteSpace(sumsText) || string.IsNullOrWhiteSpace(assetName))
        {
            return null;
        }

        using StringReader reader = new(sumsText);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            string[] parts = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                string filePart = parts[^1].TrimStart('*');
                if (filePart.Equals(assetName, StringComparison.OrdinalIgnoreCase))
                {
                    return parts[0].ToLowerInvariant();
                }
            }
        }

        return null;
    }

    public static async Task<UpdateCheckResult> CheckLatestAsync(CancellationToken ct = default)
    {
        bool suiteMode = IsSuiteInstall;
        string current = GetCurrentVersion();
        string apiUrl = suiteMode ? LatestSuiteReleaseApiUrl : LatestReleaseApiUrl;
        try
        {
            using HttpClient http = CreateHttpClient();
            using HttpResponseMessage resp = await http.GetAsync(apiUrl, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(current, null, false, $"GitHub API 返回 {(int)resp.StatusCode}，可稍后重试或打开发布页手动查看。");
            }

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            ReleaseInfo? release = ParseReleaseJson(json, preferSuiteInstaller: suiteMode);
            if (release is null)
            {
                return new UpdateCheckResult(current, null, false, "未能解析版本信息。");
            }

            bool hasUpdate = IsNewerVersion(current, release.TagName);
            return new UpdateCheckResult(current, release, hasUpdate, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new UpdateCheckResult(current, null, false, "无法连接 GitHub（离线或网络超时），可点击下方按钮手动打开发布页。");
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(current, null, false, $"检查更新失败：{ex.Message}");
        }
    }

    public static async Task<(bool Ok, string Message)> DownloadAndApplyUpdateAsync(
        ReleaseInfo release,
        IProgress<UpdateProgress>? progress,
        Action requestExit,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(release.ZipDownloadUrl) || string.IsNullOrWhiteSpace(release.ZipAssetName))
        {
            return (false, "该版本未附带 Windows 安装包，请打开发布页手动下载。");
        }

        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            return (false, "无法定位当前程序路径，请打开发布页手动更新。");
        }

        string appDir = Path.GetDirectoryName(exePath) ?? "";
        string stageRoot = Path.Combine(Path.GetTempPath(), "keytrace-update-" + Guid.NewGuid().ToString("N")[..8]);
        string zipPath = Path.Combine(stageRoot, release.ZipAssetName);
        string extractDir = Path.Combine(stageRoot, "extract");
        Directory.CreateDirectory(stageRoot);

        try
        {
            using HttpClient http = CreateHttpClient(timeoutSeconds: 300);
            progress?.Report(new UpdateProgress($"正在连接下载 {release.ZipAssetName}…", 0));

            using (HttpResponseMessage dlResp = await http.GetAsync(release.ZipDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                dlResp.EnsureSuccessStatusCode();
                long? totalBytes = dlResp.Content.Headers.ContentLength;
                await using Stream netStream = await dlResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using FileStream fileStream = new(zipPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

                byte[] buffer = new byte[81920];
                long received = 0;
                long lastReportTick = 0;
                int read;
                while ((read = await netStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    received += read;
                    long now = Environment.TickCount64;
                    if (now - lastReportTick >= 100)
                    {
                        lastReportTick = now;
                        if (totalBytes is > 0)
                        {
                            double pct = Math.Clamp(received * 100.0 / totalBytes.Value, 0, 100);
                            progress?.Report(new UpdateProgress(
                                $"正在下载 {received / 1048576.0:F1} / {totalBytes.Value / 1048576.0:F1} MB  {pct:F0}%",
                                pct));
                        }
                        else
                        {
                            progress?.Report(new UpdateProgress($"正在下载 {received / 1048576.0:F1} MB…", null));
                        }
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(release.ChecksumsUrl))
            {
                progress?.Report(new UpdateProgress("正在校验 SHA256…", 100));
                string sumsText = await http.GetStringAsync(release.ChecksumsUrl, ct).ConfigureAwait(false);
                string? expected = ParseSha256ForAsset(sumsText, release.ZipAssetName);
                if (!string.IsNullOrWhiteSpace(expected))
                {
                    await using FileStream verifyStream = File.OpenRead(zipPath);
                    byte[] hashBytes = await SHA256.HashDataAsync(verifyStream, ct).ConfigureAwait(false);
                    string actual = Convert.ToHexString(hashBytes).ToLowerInvariant();
                    if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                    {
                        return (false, "SHA256 校验失败，已中止更新以保障安全。");
                    }
                }
            }

            if (release.IsSuiteInstaller)
            {
                progress?.Report(new UpdateProgress("校验通过，正在启动静默升级…", 100));
                string suiteRoot = TryGetSuiteRoot() ?? Path.GetDirectoryName(appDir) ?? appDir;
                string suiteScriptPath = Path.Combine(stageRoot, "apply-suite-update.cmd");
                int suitePid = Environment.ProcessId;
                string suiteScript =
                    "@echo off\r\n" +
                    ":wait\r\n" +
                    $"tasklist /FI \"PID eq {suitePid}\" 2>nul | find \"{suitePid}\" >nul\r\n" +
                    "if not errorlevel 1 (\r\n" +
                    "  timeout /t 1 /nobreak >nul\r\n" +
                    "  goto wait\r\n" +
                    ")\r\n" +
                    $"powershell -NoProfile -ExecutionPolicy Bypass -Command \"Get-CimInstance Win32_Process -Filter \\\"Name='node.exe'\\\" | Where-Object {{ $_.CommandLine -like '*{suiteRoot.Replace("'", "''")}*' }} | ForEach-Object {{ Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }}\" >nul 2>nul\r\n" +
                    "timeout /t 1 /nobreak >nul\r\n" +
                    $"\"{zipPath}\" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP- /DIR=\"{suiteRoot}\"\r\n" +
                    $"if exist \"{suiteRoot}\\Start-KeyTrace-Suite.bat\" (\r\n" +
                    $"  start \"\" /min \"{suiteRoot}\\Start-KeyTrace-Suite.bat\" --no-browser\r\n" +
                    ") else (\r\n" +
                    $"  start \"\" \"{exePath}\" run\r\n" +
                    ")\r\n" +
                    $"rmdir /S /Q \"{stageRoot}\" >nul 2>nul\r\n";
                await File.WriteAllTextAsync(suiteScriptPath, suiteScript, Encoding.ASCII, ct).ConfigureAwait(false);

                Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c \"{suiteScriptPath}\"",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                });

                requestExit();
                return (true, "正在静默升级套件（桌面端与本地网页），完成后自动重启…");
            }

            progress?.Report(new UpdateProgress("正在解压并准备重启…", 100));
            ZipFile.ExtractToDirectory(zipPath, extractDir, overwriteFiles: true);
            string[] foundExes = Directory.GetFiles(extractDir, "keytrace.exe", SearchOption.AllDirectories);
            if (foundExes.Length == 0)
            {
                return (false, "压缩包中未找到 keytrace.exe，请打开发布页手动更新。");
            }

            string sourceDir = Path.GetDirectoryName(foundExes[0]) ?? extractDir;
            string scriptPath = Path.Combine(stageRoot, "apply-update.cmd");
            int currentPid = Environment.ProcessId;
            string script =
                "@echo off\r\n" +
                ":wait\r\n" +
                $"tasklist /FI \"PID eq {currentPid}\" 2>nul | find \"{currentPid}\" >nul\r\n" +
                "if not errorlevel 1 (\r\n" +
                "  timeout /t 1 /nobreak >nul\r\n" +
                "  goto wait\r\n" +
                ")\r\n" +
                $"xcopy /E /Y /Q \"{sourceDir}\\*\" \"{appDir}\\\" >nul\r\n" +
                $"start \"\" \"{exePath}\" run\r\n" +
                $"rmdir /S /Q \"{stageRoot}\" >nul 2>nul\r\n";
            await File.WriteAllTextAsync(scriptPath, script, Encoding.ASCII, ct).ConfigureAwait(false);

            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c \"{scriptPath}\"",
                CreateNoWindow = true,
                UseShellExecute = false,
            });

            requestExit();
            return (true, "正在重启完成更新…");
        }
        catch (Exception ex)
        {
            return (false, $"更新失败：{ex.Message}");
        }
    }

    private static HttpClient CreateHttpClient(int timeoutSeconds = 12)
    {
        HttpClient http = new() { Timeout = TimeSpan.FromSeconds(timeoutSeconds) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"KeyTrace-Desktop/{GetCurrentVersion()}");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return http;
    }
}

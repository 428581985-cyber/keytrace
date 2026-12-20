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
        "v0.2.4\r\n" +
        "- 套件模式支持双端一键联动自更新：在 KeyTrace Suite 中点击「下载并更新」将自动同步升级桌面端、本地网页与启动脚本，全程保留全部本地打字数据。\r\n\r\n" +
        "v0.2.3\r\n" +
        "- 默认开启开机自动启动与每天自动检查更新（启动 1 分钟后检查一次，此后每 24 小时检查一次）。\r\n" +
        "- 设置页内「立即检查更新」原地展示状态与富文本更新日志，无更新不弹窗；有更新弹窗新增「下载并更新」与「不再提示此版本」。\r\n" +
        "- 主窗口新增「开始练习」按钮，悬浮条与任务栏右键菜单新增「打开练习页面」，支持自动拉起套件本地服务。\r\n" +
        "- 优化任务栏状态条紧凑留白与对齐。\r\n\r\n" +
        "v0.2.2\r\n" +
        "- 新增「嵌入任务栏」极简单行状态模式，红/黄/绿点直连错键与录制状态，全屏自动隐身。\r\n" +
        "- 升级为 4 板块设置页（常规与启动 / 状态显示 / 录制与隐私 / 版本与更新），新增开机自动启动、自定义排除应用、打开数据目录、重置显示位置与「立即重启」。\r\n" +
        "- 更换为透明镂空翠绿渐变 K 图标，统一桌面端、网页端与官网视觉。\r\n" +
        "- 更新日志弹窗支持 Markdown 富文本排版渲染，并移除冗余的旧版离线统计看板。\r\n\r\n" +
        "v0.2.1\r\n" +
        "- 启动即自动弹出主窗口，并默认开启桌面迷你悬浮条（开机自启仍保持静默）。\r\n" +
        "- 新增独立暗色「设置」页面，统一收纳悬浮条开关、识别详情、隐私明文、文本采集与启动自动检查更新。\r\n" +
        "- 重绘悬浮条右键菜单为纯暗色无白边模板，精简为快捷操作。\r\n\r\n" +
        "v0.2.0\r\n" +
        "- 发布单文件免解压 KeyTrace-win-x64.exe 与手动「检查更新」/ 一键自更新。\r\n\r\n" +
        "v0.1.0\r\n" +
        "- 100% 本地离线全局按键统计、中英文/双拼错词归因与迷你悬浮状态条。";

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
                    // Fall back to desktop assembly version
                }
            }
        }

        return GetDesktopVersion();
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
        IProgress<string>? progress,
        Action requestExit,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(release.ZipDownloadUrl) || string.IsNullOrWhiteSpace(release.ZipAssetName))
        {
            return (false, "该版本未附带 Windows 压缩包，请打开发布页手动下载。");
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
            using HttpClient http = CreateHttpClient(timeoutSeconds: 120);
            progress?.Report($"正在下载 {release.ZipAssetName}…");
            byte[] zipBytes = await http.GetByteArrayAsync(release.ZipDownloadUrl, ct).ConfigureAwait(false);
            await File.WriteAllBytesAsync(zipPath, zipBytes, ct).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(release.ChecksumsUrl))
            {
                progress?.Report("正在校验 SHA256…");
                string sumsText = await http.GetStringAsync(release.ChecksumsUrl, ct).ConfigureAwait(false);
                string? expected = ParseSha256ForAsset(sumsText, release.ZipAssetName);
                if (!string.IsNullOrWhiteSpace(expected))
                {
                    string actual = Convert.ToHexString(SHA256.HashData(zipBytes)).ToLowerInvariant();
                    if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                    {
                        return (false, "SHA256 校验失败，已中止更新以保障安全。");
                    }
                }
            }

            if (release.IsSuiteInstaller)
            {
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
                    $"  start \"\" /min \"{suiteRoot}\\Start-KeyTrace-Suite.bat\"\r\n" +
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

            progress?.Report("正在解压并准备重启…");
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

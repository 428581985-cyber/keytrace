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
    bool IsInstaller = false);

internal sealed record UpdateCheckResult(
    string CurrentVersion,
    ReleaseInfo? Latest,
    bool HasUpdate,
    string? ErrorMessage);

internal sealed record UpdateProgress(
    string Message,
    double? Percent = null);

/// <summary>
/// GitHub Releases 检查更新与一键自更新服务（支持手动触发与可开关的后台定时检查）。
/// 更新过程仅替换程序目录文件，绝不触碰 ~/.keytrace/ 中的历史记录与配置。
/// </summary>
internal static class UpdateService
{
    internal const string RepoReleasesPageUrl = "https://github.com/428581985-cyber/keytrace/releases";
    private const string LatestReleaseApiUrl = "https://api.github.com/repos/428581985-cyber/keytrace/releases/latest";
    internal static string ActiveReleasesPageUrl => RepoReleasesPageUrl;

    internal static readonly TimeSpan InitialAutoCheckDelay = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan ResumeRecheckDelay = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan AutoCheckPollInterval = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan AutoCheckSuccessInterval = TimeSpan.FromHours(6);
    internal static readonly TimeSpan AutoCheckRetryInterval = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan DownloadReadIdleTimeout = TimeSpan.FromSeconds(45);

    internal const string BuiltInChangelog =
        "v0.7.1\r\n" +
        "- 修复浏览器全屏看视频（如 B 站 / YouTube / F11）或全屏游戏时，任务栏状态条仍覆盖在画面右下角的问题：改用基于屏幕物理区、工作区与窗口样式的可靠全屏判定，不再因 Win11 任务栏 Topmost Z 序导致漏判。\r\n" +
        "- 任务栏状态条进入全屏隐身或任务栏自动隐藏缩回时，同步开启鼠标穿透（WS_EX_TRANSPARENT），彻底避免遮挡或拦截视频右下角清晰度、字幕与音量按钮，并将全屏切换响应缩短至 250ms。\r\n" +
        "- 将更新检查、进度条、新版日志与一键安装完整整合进主窗口「版本与更新」设置页，彻底移除独立更新弹窗。\r\n\r\n" +
        "v0.7.0\r\n" +
        "- 全新 Windows 11 设置风格（Fluent 2）统一界面：引入原生导航与页面过渡，将「键位热力图、按键榜单、频率直方图」与 4 大设置板块融合进同一窗口，采用单层扁平深色炭灰表面，支持侧边栏折叠悬停提示。\r\n" +
        "- 全新连续地形键位热力图：基于 2D 高斯平滑场与 2x 高清极简美式键帽图层，支持击键数 / 错误率 / 速度（WPM）三维视图、今日 / 近 7 天 / 近 30 天 / 全部时间跨度与 2x PNG 导出；悬停键帽可在下方概览卡片平滑查看单键详情并支持点击固定。\r\n" +
        "- 修饰键与快捷键频次统计：Ctrl / Alt / Shift / Win 等修饰键及组合快捷键计入击键数热力图与榜单，同时严格隔离出错误率、速度与弱键练习；自动排除小键盘键位，并新增流式按天缓存实现毫秒级切换。\r\n" +
        "- 全新按键榜单与 A–Z 频率直方图：按键榜单提供击键数 / 错误率 / 速度三维紧凑 Top 10（速度榜默认升序找弱键，右上角支持一键翻转升降序）；三段 A–Z 直方图各自对齐字母轴，悬停柱体直接浮动展示单柱数值。\r\n" +
        "- 修复任务栏状态条偶发消失问题：过滤 DWM 隐形系统窗口对全屏检测的误判并校验真实 Z 轴层级，改用两步置顶恢复，支持 Explorer 重启、锁屏解锁、睡眠唤醒与后台看门狗自动找回。\r\n\r\n" +
        "v0.6.3\r\n" +
        "- 修复后台自动检查与自动更新偶发失效的问题：改用真实墙钟周期（每 6 小时）+ 电脑休眠/新型待机唤醒后自动补检，避免睡眠期间停表；网络未就绪或请求超时时 30 分钟后自动重试。\r\n" +
        "- 修复大体积安装包下载易被总超时掐断的问题：改为 45 秒空闲读超时，稳步下载不再中途失败；且当后台静默下载失败时改为正常弹出更新提示窗，不再静默跳过。\r\n\r\n" +
        "v0.6.2\r\n" +
        "- 新增本机网页端自动硬盘备份接口（/v1/web-backup），配合 app.keytrace.me 每次练习后自动将记录与设置镜像保存至 ~/.keytrace/web-backup.json，清理浏览器数据或换浏览器后可一键恢复（零云端）。\r\n\r\n" +
        "v0.6.1\r\n" +
        "- 修复任务栏状态条偶尔消失的问题：排除桌面/开始菜单等系统窗口的全屏误判，挂载窗口层级保护防止被任务栏盖住，并支持 Win+D 自动恢复。\r\n" +
        "- 新增 5 类非打字场景隔离：自动过滤长按连发、中文候选词翻页与选词键（-/=、1-9、组字期 ,/./[/]）、密码输入框、全屏独占应用（如游戏/全屏视频）以及方向键/Esc/CapsLock/Enter 等非打字控制键，让实时 WPM 与弱键速度更准确。\r\n\r\n" +
        "v0.6.0\r\n" +
        "- 全面升级「零明文隐私架构」：内存实时完成错键与中英文识别后即刻丢弃原文，硬盘 ~/.keytrace 绝不落盘任何打字明文。\r\n" +
        "- 本机桥接彻底下线原始日志读取接口，改为仅在桌面端本地聚合后向 app.keytrace.me 输出脱敏键位统计（/v1/summary 与 /v1/sync），浏览器 F12 抓包也看不到任何一句打字原文。\r\n\r\n" +
        "v0.5.5\r\n" +
        "- 大幅优化日常打字流畅度与内存占用：消除 UIA 采样单轮重复读取全文的冗余跨进程调用，改为按键活跃驱动 + 空闲自动休眠退避，并收缩无障碍子树扫描深度与节点上限，彻底解决打字时目标应用光标慢一拍的问题。\r\n\r\n" +
        "v0.5.4\r\n" +
        "- 新增后台自动静默下载更新（默认开启，可在设置页「版本与更新」随时开关）：检测到新版本后后台静默下载并校验安装包，完成后弹窗提示一键「立即安装」，无需等待下载。\r\n" +
        "- 优化 Windows 安装向导：跳过多余的开始菜单文件夹选择页，并补全全部简体中文文案。\r\n\r\n" +
        "v0.5.3\r\n" +
        "- 修复后台已运行时再次点击桌面或开始菜单快捷方式无反应的问题：现在会立刻唤醒并置顶 KeyTrace 主窗口。\r\n" +
        "- 修复任务栏状态条与悬浮条右键菜单弹出后闪退消失的问题，同时完整支持点击外部区域或按 Esc 自动关闭。\r\n" +
        "- 修复设置页与定时自动检查更新弹窗重复请求一次 GitHub API 的问题，发现新版本后直接复用结果秒开弹窗。\r\n\r\n" +
        "v0.5.2\r\n" +
        "- 系统托盘右键菜单全面重写为深色圆角现代风格，去除默认白底与左侧灰条，文案更精简清爽。\r\n" +
        "- 修复任务栏状态条与桌面悬浮条右键菜单点击外部区域不自动关闭的问题。\r\n" +
        "- 设置页「不监控的应用」大幅升级：自动列出当前正在运行的桌面应用（展示中文友好名称，点击一键添加/取消），并支持直接浏览桌面快捷方式或程序文件，无需再手动猜进程名。\r\n\r\n" +
        "v0.5.1\r\n" +
        "- Windows 安装向导与卸载界面全面汉化为简体中文（含默认勾选创建桌面快捷方式与安装完成后立即启动）。\r\n" +
        "- 优化非文本输入框与快捷键场景：按键仍会实时累加「今日击键」与「分时段击键」，保持响应感，同时严格不进入打字速度、错键与弱键分析。\r\n\r\n" +
        "v0.5.0\r\n" +
        "- 内置本机只读数据桥接，直连 app.keytrace.me，彻底告别本地 Node 网页服务与端口冲突。\r\n" +
        "- 提供轻量桌面安装包，支持桌面端独立自更新。\r\n" +
        "- 点击「开始练习」直达在线/离线一体化练习页。\r\n\r\n" +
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

    public static string GetCurrentVersion() => GetDesktopVersion();

    public static string GetDisplayVersionLabel() => $"KeyTrace {GetDesktopVersion()}";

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

    internal static ReleaseInfo? ParseReleaseJson(string json)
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

        string defaultPage = RepoReleasesPageUrl;
        string htmlUrl = root.TryGetProperty("html_url", out JsonElement urlEl) && urlEl.ValueKind == JsonValueKind.String
            ? urlEl.GetString() ?? defaultPage
            : defaultPage;
        string body = root.TryGetProperty("body", out JsonElement bodyEl) && bodyEl.ValueKind == JsonValueKind.String
            ? bodyEl.GetString() ?? ""
            : "";

        string? assetName = null;
        string? assetUrl = null;
        bool isInstaller = false;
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
                else if (name.StartsWith("KeyTrace-Setup-", StringComparison.OrdinalIgnoreCase) &&
                         name.EndsWith("-win-x64.exe", StringComparison.OrdinalIgnoreCase))
                {
                    assetName = name;
                    assetUrl = dl;
                    isInstaller = true;
                }
                else if (!isInstaller && name.StartsWith("KeyTrace-", StringComparison.OrdinalIgnoreCase) &&
                         name.EndsWith("-win-x64.zip", StringComparison.OrdinalIgnoreCase))
                {
                    assetName = name;
                    assetUrl = dl;
                }
            }
        }

        return new ReleaseInfo(tagName, htmlUrl, body, assetName, assetUrl, sumsUrl, isInstaller);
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

    internal static bool IsAutoCheckDue(DateTimeOffset nowUtc, DateTimeOffset? nextDueUtc)
        => nextDueUtc is null || nowUtc >= nextDueUtc.Value;

    internal static DateTimeOffset ComputeNextAutoCheckUtc(DateTimeOffset nowUtc, bool checkSucceeded)
        => nowUtc + (checkSucceeded ? AutoCheckSuccessInterval : AutoCheckRetryInterval);

    internal static DateTimeOffset? ComputeResumeDueUtc(
        DateTimeOffset nowUtc,
        DateTimeOffset? lastSuccessUtc,
        DateTimeOffset? currentDueUtc)
    {
        bool needsRecheck = lastSuccessUtc is null || (nowUtc - lastSuccessUtc.Value) >= AutoCheckSuccessInterval;
        if (!needsRecheck)
        {
            return currentDueUtc;
        }

        DateTimeOffset resumeDue = nowUtc + ResumeRecheckDelay;
        return currentDueUtc is null || resumeDue < currentDueUtc.Value ? resumeDue : currentDueUtc;
    }

    internal static bool ShouldPromptUpdate(
        UpdateCheckResult check,
        string? ignoredVersion,
        string? promptedTag)
    {
        if (!check.HasUpdate || check.Latest is null)
        {
            return false;
        }

        if (string.Equals(ignoredVersion, check.Latest.TagName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.Equals(promptedTag, check.Latest.TagName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    public static async Task<UpdateCheckResult> CheckLatestAsync(CancellationToken ct = default)
    {
        string current = GetCurrentVersion();
        try
        {
            using HttpClient http = CreateHttpClient(timeoutSeconds: 20);
            using HttpResponseMessage resp = await http.GetAsync(LatestReleaseApiUrl, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(current, null, false, $"GitHub API 返回 {(int)resp.StatusCode}，可稍后重试或打开发布页手动查看。");
            }

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            ReleaseInfo? release = ParseReleaseJson(json);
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

    internal static string GetCachedPackagePath(ReleaseInfo release)
    {
        string safeTag = SanitizePathSegment(release.TagName);
        string ext = release.IsInstaller ? "setup.exe" : "update.zip";
        return Path.Combine(Path.GetTempPath(), "keytrace-update-cache", safeTag, ext);
    }

    internal static string? TryGetExistingCachedPackage(ReleaseInfo release)
    {
        string path = GetCachedPackagePath(release);
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length > 0)
            {
                return path;
            }
        }
        catch
        {
            // Ignore IO errors
        }

        return null;
    }

    private static string SanitizePathSegment(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "unknown";
        }

        char[] invalid = Path.GetInvalidFileNameChars();
        StringBuilder sb = new(raw.Length);
        foreach (char c in raw.Trim())
        {
            sb.Append(Array.IndexOf(invalid, c) >= 0 || c is '.' or ' ' ? '_' : c);
        }

        string result = sb.ToString().Trim('_');
        return string.IsNullOrWhiteSpace(result) ? "unknown" : result;
    }

    public static async Task<(bool Ok, string? PackagePath, string Message)> DownloadAndVerifyInstallerAsync(
        ReleaseInfo release,
        IProgress<UpdateProgress>? progress,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(release.ZipDownloadUrl) || string.IsNullOrWhiteSpace(release.ZipAssetName))
        {
            return (false, null, "该版本未附带 Windows 安装包，请打开发布页手动下载。");
        }

        string cachePath = GetCachedPackagePath(release);
        string cacheDir = Path.GetDirectoryName(cachePath) ?? Path.GetTempPath();
        Directory.CreateDirectory(cacheDir);
        string partPath = cachePath + "." + Guid.NewGuid().ToString("N")[..8] + ".part";

        try
        {
            using HttpClient http = CreateStreamingHttpClient();

            string? expectedSha256 = null;
            if (!string.IsNullOrWhiteSpace(release.ChecksumsUrl))
            {
                using CancellationTokenSource sumsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                sumsCts.CancelAfter(TimeSpan.FromSeconds(25));
                string sumsText = await http.GetStringAsync(release.ChecksumsUrl, sumsCts.Token).ConfigureAwait(false);
                expectedSha256 = ParseSha256ForAsset(sumsText, release.ZipAssetName);
            }

            if (release.IsInstaller && string.IsNullOrWhiteSpace(expectedSha256))
            {
                return (false, null, "缺少安装包 SHA256 校验信息，已中止更新。");
            }

            // 如果缓存中已有同版本且校验通过的安装包，直接复用
            if (File.Exists(cachePath))
            {
                if (!string.IsNullOrWhiteSpace(expectedSha256))
                {
                    if (await VerifyFileSha256Async(cachePath, expectedSha256, ct).ConfigureAwait(false))
                    {
                        progress?.Report(new UpdateProgress("安装包已就绪，准备安装…", 100));
                        return (true, cachePath, "安装包已在后台下载并校验完成。");
                    }

                    TryDeleteFile(cachePath);
                }
                else if (new FileInfo(cachePath).Length > 0)
                {
                    progress?.Report(new UpdateProgress("安装包已就绪，准备安装…", 100));
                    return (true, cachePath, "安装包已在后台下载完成。");
                }
            }

            progress?.Report(new UpdateProgress($"正在连接下载 {release.ZipAssetName}…", 0));

            using (CancellationTokenSource headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                headerCts.CancelAfter(TimeSpan.FromSeconds(30));
                using HttpResponseMessage dlResp = await http
                    .GetAsync(release.ZipDownloadUrl, HttpCompletionOption.ResponseHeadersRead, headerCts.Token)
                    .ConfigureAwait(false);
                dlResp.EnsureSuccessStatusCode();
                long? totalBytes = dlResp.Content.Headers.ContentLength;
                await using Stream netStream = await dlResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using FileStream fileStream = new(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

                byte[] buffer = new byte[81920];
                long received = 0;
                long lastReportTick = 0;
                while (true)
                {
                    int read = await ReadWithIdleTimeoutAsync(netStream, buffer, DownloadReadIdleTimeout, ct).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }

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

            if (!string.IsNullOrWhiteSpace(expectedSha256))
            {
                progress?.Report(new UpdateProgress("正在校验 SHA256…", 100));
                if (!await VerifyFileSha256Async(partPath, expectedSha256, ct).ConfigureAwait(false))
                {
                    TryDeleteFile(partPath);
                    return (false, null, "SHA256 校验失败，已中止更新以保障安全。");
                }
            }

            File.Move(partPath, cachePath, overwrite: true);
            return (true, cachePath, "安装包已下载并校验完成。");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            TryDeleteFile(partPath);
            return (false, null, "已取消下载更新。");
        }
        catch (TimeoutException ex)
        {
            TryDeleteFile(partPath);
            return (false, null, $"下载连接超时：{ex.Message}");
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(partPath);
            return (false, null, "下载连接超时，请重试或打开发布页手动下载。");
        }
        catch (Exception ex)
        {
            TryDeleteFile(partPath);
            return (false, null, $"下载更新失败：{ex.Message}");
        }
    }

    public static async Task<(bool Ok, string Message)> ApplyDownloadedUpdateAsync(
        ReleaseInfo release,
        string downloadedPackagePath,
        IProgress<UpdateProgress>? progress,
        Action requestExit,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(downloadedPackagePath) || !File.Exists(downloadedPackagePath))
        {
            return (false, "未找到已下载的安装包，请重新下载更新。");
        }

        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            return (false, "无法定位当前程序路径，请打开发布页手动更新。");
        }

        string appDir = Path.GetDirectoryName(exePath) ?? "";
        string stageRoot = Path.Combine(Path.GetTempPath(), "keytrace-update-" + Guid.NewGuid().ToString("N")[..8]);
        string packagePath = Path.Combine(stageRoot, release.IsInstaller ? "setup.exe" : "update.zip");
        string extractDir = Path.Combine(stageRoot, "extract");
        Directory.CreateDirectory(stageRoot);

        try
        {
            File.Copy(downloadedPackagePath, packagePath, overwrite: true);

            string apply;
            if (release.IsInstaller)
            {
                progress?.Report(new UpdateProgress("校验通过，正在启动静默升级…", 100));
                apply = "\"%KT_PACKAGE%\" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP- /DIR=\"%KT_APP%\"";
            }
            else
            {
                progress?.Report(new UpdateProgress("正在解压并准备重启…", 100));
                ZipFile.ExtractToDirectory(packagePath, extractDir, overwriteFiles: true);
                string[] foundExes = Directory.GetFiles(extractDir, "keytrace.exe", SearchOption.AllDirectories);
                if (foundExes.Length == 0)
                {
                    return (false, "压缩包中未找到 keytrace.exe，请打开发布页手动更新。");
                }

                packagePath = Path.GetDirectoryName(foundExes[0]) ?? extractDir;
                apply = "xcopy /E /Y /Q \"%KT_PACKAGE%\\*\" \"%KT_APP%\\\" >nul";
            }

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
                apply + "\r\n" +
                "start \"\" \"%KT_EXE%\" run\r\n" +
                "rmdir /S /Q \"%KT_STAGE%\" >nul 2>nul\r\n";
            await File.WriteAllTextAsync(scriptPath, script, Encoding.ASCII, ct).ConfigureAwait(false);

            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/d /v:off /c \"\"%KT_STAGE%\\apply-update.cmd\"\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                Environment =
                {
                    ["KT_STAGE"] = stageRoot,
                    ["KT_PACKAGE"] = packagePath,
                    ["KT_APP"] = appDir,
                    ["KT_EXE"] = release.IsInstaller ? Path.Combine(appDir, "keytrace.exe") : exePath,
                },
            });

            requestExit();
            return (true, "正在重启完成更新…");
        }
        catch (Exception ex)
        {
            return (false, $"更新失败：{ex.Message}");
        }
    }

    public static async Task<(bool Ok, string Message)> DownloadAndApplyUpdateAsync(
        ReleaseInfo release,
        IProgress<UpdateProgress>? progress,
        Action requestExit,
        CancellationToken ct = default)
    {
        (bool ok, string? pkgPath, string dlMsg) = await DownloadAndVerifyInstallerAsync(release, progress, ct).ConfigureAwait(false);
        if (!ok || string.IsNullOrWhiteSpace(pkgPath))
        {
            return (false, dlMsg);
        }

        return await ApplyDownloadedUpdateAsync(release, pkgPath, progress, requestExit, ct).ConfigureAwait(false);
    }

    private static async Task<bool> VerifyFileSha256Async(string filePath, string expectedSha256, CancellationToken ct)
    {
        await using FileStream verifyStream = File.OpenRead(filePath);
        byte[] hashBytes = await SHA256.HashDataAsync(verifyStream, ct).ConfigureAwait(false);
        string actual = Convert.ToHexString(hashBytes).ToLowerInvariant();
        return actual.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore cleanup failure
        }
    }

    internal static async Task<int> ReadWithIdleTimeoutAsync(
        Stream stream,
        byte[] buffer,
        TimeSpan idleTimeout,
        CancellationToken ct)
    {
        using CancellationTokenSource readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        readCts.CancelAfter(idleTimeout);
        try
        {
            return await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), readCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"超过 {(int)Math.Ceiling(idleTimeout.TotalSeconds)} 秒未收到新数据，请重试或打开发布页手动下载。");
        }
    }

    private static HttpClient CreateHttpClient(int timeoutSeconds = 20)
    {
        HttpClient http = new() { Timeout = TimeSpan.FromSeconds(timeoutSeconds) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"KeyTrace-Desktop/{GetCurrentVersion()}");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return http;
    }

    private static HttpClient CreateStreamingHttpClient()
    {
        HttpClient http = new() { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"KeyTrace-Desktop/{GetCurrentVersion()}");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return http;
    }
}

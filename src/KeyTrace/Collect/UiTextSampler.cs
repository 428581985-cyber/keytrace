using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows.Automation;

namespace KeyTrace.Collect;

/// <summary>
/// 上屏文字采集：定时读焦点控件的文本，和上一帧比对，把新增的部分作为 commit 事件。
///
/// 不用 IME 消息（WM_IME_COMPOSITION）：浏览器、Electron 走 TSF，不发这个消息。
/// 实测记事本的 ValuePattern 能读到组字中间态，Word 的 TextPattern 能读全文。
///
/// 关键细节：组字过程中文本一直在变（全拼字母加分隔符，例如 he'l），那不叫上屏。
/// 所以差分出的片段要静置 StableMs 没再变化才算 commit，否则会把拼音字母当成汉字记下来。
/// </summary>
internal sealed class UiTextSampler : IDisposable
{
    private const int ActiveIntervalMs = 260;
    private const int IdleIntervalMs = 1200;
    private const long ActiveWindowMs = 2500;
    private const int StableMs = 300;
    private const int MaxTextLength = 4000;
    private const int MaxCommitLength = 200;

    /// <summary>纯 ASCII 增量挂起多久后仍无汉字出现，才认定为真上屏。</summary>
    private const int AsciiHoldMs = 1800;


    private static readonly ConcurrentDictionary<int, string> NameCache = new();
    private static readonly HashSet<string> AlwaysTypingExes = new(StringComparer.OrdinalIgnoreCase)
    {
        "windowsterminal.exe", "wt.exe", "cmd.exe", "powershell.exe", "pwsh.exe", "conhost.exe",
        "alacritty.exe", "wezterm-gui.exe", "mintty.exe",
        "code.exe", "cursor.exe", "windsurf.exe", "antigravity.exe", "devenv.exe",
        "idea64.exe", "pycharm64.exe", "webstorm64.exe", "rider64.exe", "goland64.exe", "clion64.exe",
        "sublime_text.exe", "notepad.exe", "notepad++.exe", "winword.exe", "wps.exe",
    };

    private static bool TraceEnabled;
    private static string TracePath = Path.Combine(Path.GetTempPath(), "keytrace-uia.log");

    private readonly Action<string, string, int, string> _onCommit;
    private readonly Func<bool> _isPaused;
    private readonly Func<bool> _isTextCapturePaused;
    private readonly ExclusionList _exclusions;
    private readonly Thread _thread;
    private volatile bool _stop;
    private volatile bool _isEditableFocus;
    private volatile bool _isPasswordFocus;
    private volatile int _editableFocusPid = -1;
    private long _lastKeyActivityTick;
    private IntPtr _lastForegroundHwnd;

    private int _lastPid = -1;
    private int[]? _lastRuntimeId;
    private string _seenText = string.Empty;
    private string _confirmedText = string.Empty;
    private string _pendingText = string.Empty;
    private DateTime _seenAt = DateTime.MinValue;
    private DateTime _pendingSince = DateTime.MinValue;
    private AutomationElement? _cachedElement;
    private int _cachedPid = -1;

    /// <summary>连续搜索失败次数，用于退避。读不到文字的程序不该被每 150ms 全树扫一遍。</summary>
    private int _missCount;
    private DateTime _retryAfter = DateTime.MinValue;

    public UiTextSampler(
        Action<string, string, int, string> onCommit,
        Func<bool> isPaused,
        ExclusionList exclusions,
        bool traceText,
        string? tracePath = null,
        Func<bool>? isTextCapturePaused = null)
    {
        _onCommit = onCommit;
        _isPaused = isPaused;
        _isTextCapturePaused = isTextCapturePaused ?? isPaused;
        _exclusions = exclusions;
        TraceEnabled = traceText;

        if (tracePath is not null)
        {
            TracePath = tracePath;
        }

        _thread = new Thread(Loop)
        {
            IsBackground = true,
            Name = "keytrace-uia",
        };
    }

    /// <summary>零阻塞读取最近一次 UIA 焦点采样结果，判断当前前台是否聚焦在密码输入框中。</summary>
    public bool IsPasswordFocusedFor(int pid) =>
        _editableFocusPid == pid && _isPasswordFocus;

    /// <summary>零阻塞读取最近一次 UIA 焦点采样结果，判断当前前台是否处于文本输入场景。</summary>
    public bool IsEditableTextFocusedFor(int pid, string exe)
    {
        if (_editableFocusPid == pid && _isPasswordFocus)
        {
            return false;
        }

        if (AlwaysTypingExes.Contains(exe))
        {
            return true;
        }

        if (_editableFocusPid == pid)
        {
            return _isEditableFocus;
        }

        return !IsBrowserExe(exe);
    }

    internal static bool IsBrowserExe(string exe) =>
        exe.Equals("msedge.exe", StringComparison.OrdinalIgnoreCase) ||
        exe.Equals("chrome.exe", StringComparison.OrdinalIgnoreCase) ||
        exe.Equals("firefox.exe", StringComparison.OrdinalIgnoreCase) ||
        exe.Equals("brave.exe", StringComparison.OrdinalIgnoreCase) ||
        exe.Equals("arc.exe", StringComparison.OrdinalIgnoreCase) ||
        exe.Equals("vivaldi.exe", StringComparison.OrdinalIgnoreCase) ||
        exe.Equals("opera.exe", StringComparison.OrdinalIgnoreCase);

    private static bool IsEditableFocusElement(AutomationElement focused, string exe)
    {
        if (AlwaysTypingExes.Contains(exe))
        {
            return true;
        }

        try
        {
            if (focused.Current.IsPassword)
            {
                return false;
            }

            ControlType ct = focused.Current.ControlType;
            if (ct == ControlType.Edit || ct == ControlType.ComboBox)
            {
                return true;
            }

            if (ct == ControlType.Document)
            {
                if (focused.TryGetCurrentPattern(ValuePattern.Pattern, out object? vpObj) &&
                    vpObj is ValuePattern vp)
                {
                    return !vp.Current.IsReadOnly;
                }

                return !IsBrowserExe(exe);
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>由 RawInputCollector 在真实按键时调用（零锁），通知采样器当前处于打字活跃期。</summary>
    public void NotifyKeyActivity()
    {
        Volatile.Write(ref _lastKeyActivityTick, Environment.TickCount64);
    }

    public void Start()
    {
        Trace("sampler start");
        _thread.Start();
    }

    private void Loop()
    {
        Trace("thread alive");

        while (!_stop)
        {
            long lastKeyTick = Volatile.Read(ref _lastKeyActivityTick);
            long nowTick = Environment.TickCount64;
            bool isTypingActive = lastKeyTick > 0 && (nowTick - lastKeyTick) < ActiveWindowMs;
            bool hasPending = _pendingText.Length > 0 || !string.Equals(_seenText, _confirmedText, StringComparison.Ordinal);

            Thread.Sleep(isTypingActive || hasPending ? ActiveIntervalMs : IdleIntervalMs);

            if (_isPaused())
            {
                Reset();
                continue;
            }

            // 空闲且无待确认文本时，仅在前台窗口切换时刷新一次焦点状态，不再反复跨进程读全文
            IntPtr fgHwnd = KeyTrace.Interop.NativeMethods.GetForegroundWindow();
            bool fgChanged = fgHwnd != _lastForegroundHwnd;
            _lastForegroundHwnd = fgHwnd;
            if (!isTypingActive && !hasPending && !fgChanged)
            {
                continue;
            }

            try
            {
                Probe();
            }
            catch (ElementNotAvailableException)
            {
                Reset();
            }
            catch (Exception ex)
            {
                // UIA 在目标程序卡死时可能抛任何东西，一次失败不该终止采集
                Trace("EX " + ex.GetType().Name + ": " + ex.Message);
                Reset();
            }
        }
    }

    private void Probe()
    {
        AutomationElement? focused = AutomationElement.FocusedElement;
        if (focused is null)
        {
            _isEditableFocus = false;
            _editableFocusPid = -1;
            Reset();
            return;
        }

        int pid = focused.Current.ProcessId;
        string exe = NameOf(pid);

        if (_exclusions.IsExcluded(exe))
        {
            _isPasswordFocus = false;
            _isEditableFocus = false;
            _editableFocusPid = pid;
            Reset();
            return;
        }

        bool isPassword = false;
        try
        {
            isPassword = focused.Current.IsPassword;
        }
        catch
        {
            isPassword = false;
        }

        _isPasswordFocus = isPassword;
        if (isPassword)
        {
            _isEditableFocus = false;
            _editableFocusPid = pid;
            Reset();
            return;
        }

        bool editable = IsEditableFocusElement(focused, exe);
        _isEditableFocus = editable;
        _editableFocusPid = pid;

        if (!editable || _isTextCapturePaused())
        {
            Reset();
            return;
        }

        AutomationElement? target = ResolveTextElement(focused, pid, out string? text);
        if (target is null || text is null)
        {
            Trace($"no text element in {exe}");
            Reset();
            return;
        }

        if (text.Length > MaxTextLength)
        {
            text = text.Substring(0, MaxTextLength);
        }

        int[]? runtimeId = TryGetRuntimeId(target);
        bool pidChanged = pid != _lastPid;
        bool elementSwitched =
            runtimeId is not null &&
            _lastRuntimeId is not null &&
            !RuntimeIdEquals(_lastRuntimeId, runtimeId);

        if (pidChanged || elementSwitched)
        {
            if (pidChanged)
            {
                _cachedElement = null;
                _cachedPid = -1;
                _missCount = 0;
                _retryAfter = DateTime.MinValue;
            }
            // 换控件/换应用/同进程切输入框：直接立基线，不把旧输入框与新输入框的差分当成一次输入
            Trace($"baseline {exe} pid={pid} len={text.Length}");
            _lastPid = pid;
            _lastRuntimeId = runtimeId;
            _seenText = text;
            _confirmedText = text;
            _pendingText = string.Empty;
            _seenAt = DateTime.UtcNow;
            _pendingSince = DateTime.MinValue;
            return;
        }

        if (_lastRuntimeId is null && runtimeId is not null)
        {
            _lastRuntimeId = runtimeId;
        }

        if (text != _seenText)
        {
            // 还在变，说明组字或输入没结束，先记时间戳
            _seenText = text;
            _seenAt = DateTime.UtcNow;
            return;
        }

        if ((DateTime.UtcNow - _seenAt).TotalMilliseconds < StableMs || text == _confirmedText)
        {
            return;
        }

        string added = StripPrivateUse(Diff(_confirmedText, text));

        if (added.Length == 0)
        {
            // 纯删除或整篇替换：只推进基线，不算输入
            _confirmedText = text;
            _pendingSince = DateTime.MinValue;
            return;
        }

        if (ContainsNonAscii(added))
        {
            // 出现汉字（或中文标点）：之前挂着的那段是拼音，被替换掉了。
            // 但它不能直接丢——韵母键按错这类拼音层错误只能从这里看出来，
            // 归因层要用。记成 comp 保留下来，commit 仍然是干净的。
            if (_pendingSince != DateTime.MinValue && _pendingText.Length > 0)
            {
                _onCommit(_pendingText, exe, pid, "comp");
            }

            _confirmedText = text;
            _pendingSince = DateTime.MinValue;
            _pendingText = string.Empty;
            Trace($"commit [{added}] from {exe}");
            _onCommit(added, exe, pid, "commit");
            return;
        }

        // 纯 ASCII：可能是组字中的拼音，也可能是真的在打英文。
        // 挂起来，等它被汉字替换（丢弃）或者超时（认定为上屏）。
        if (_pendingSince == DateTime.MinValue || !string.Equals(_pendingText, added, StringComparison.Ordinal))
        {
            _pendingSince = DateTime.UtcNow;
            _pendingText = added;
            Trace($"hold [{added}]");
            return;
        }

        if ((DateTime.UtcNow - _pendingSince).TotalMilliseconds < AsciiHoldMs)
        {
            return;
        }

        _confirmedText = text;
        _pendingSince = DateTime.MinValue;
        Trace($"commit(held timeout) [{added}] from {exe}");
        _onCommit(added, exe, pid, "commit");
        _pendingText = string.Empty;
    }

    /// <summary>
    /// 焦点元素本身常常不是输入控件（微信的焦点停在 Window 层，浏览器的焦点在 Document 上）。
    /// 这时从顶层窗口往下找三层，捞一个有文本的 Edit / Document。
    ///
    /// Chromium 的可访问性树是惰性构建的，第一次请求可能什么都拿不到，所以找到后缓存，
    /// 没找到就下一轮再试。
    /// </summary>
    private AutomationElement? ResolveTextElement(AutomationElement focused, int pid, out string? text)
    {
        text = ReadText(focused);
        if (text is not null)
        {
            return focused;
        }

        if (_cachedElement is not null && _cachedPid == pid)
        {
            try
            {
                text = ReadText(_cachedElement);
                if (text is not null)
                {
                    return _cachedElement;
                }
            }
            catch (ElementNotAvailableException)
            {
                _cachedElement = null;
            }
        }

        // 上一个进程里搜不到，就别每轮都全树遍历了。
        // WorkBuddy、微信这类不暴露文字的程序，遍历过多 UIA 节点会阻塞对方 UI 线程并膨胀内存。
        if (DateTime.UtcNow < _retryAfter)
        {
            return null;
        }

        AutomationElement? found = SearchForTextElement(focused, out text);
        if (found is not null)
        {
            Trace($"found text element in {NameOf(pid)}");
            _cachedElement = found;
            _cachedPid = pid;
            _missCount = 0;
            _retryAfter = DateTime.MinValue;
        }
        else if (TraceEnabled)
        {
            // 找不到时说清楚卡在哪：焦点控件是什么、它有几个子节点。
            // 没有这几行只能猜是"对方不暴露"还是"我们搜错地方"。
            string ct;
            int children;
            try
            {
                ct = focused.Current.ControlType?.ProgrammaticName ?? "?";
                AutomationElement? first = TreeWalker.ControlViewWalker.GetFirstChild(focused);
                children = first is null ? -1 : 1;
            }
            catch (Exception ex)
            {
                ct = "throw:" + ex.GetType().Name;
                children = -1;
            }

            Trace($"search miss: ctype={ct} childPresent={children} exe={NameOf(pid)}");
        }

        if (found is null)
        {
            // 退避：1s 起，每次翻倍，上限 15s。
            _missCount++;
            int delayMs = Math.Min(1000 << Math.Min(_missCount - 1, 4), 15_000);
            _retryAfter = DateTime.UtcNow.AddMilliseconds(delayMs);
        }

        return found;
    }

    /// <summary>广度优先往下找，严格控制节点数和层数，避免阻塞目标应用 UI 线程。</summary>
    private static AutomationElement? SearchForTextElement(AutomationElement start, out string? foundText)
    {
        const int maxDepth = 3;
        const int maxNodes = 48;

        foundText = null;
        Queue<(AutomationElement Element, int Depth)> queue = new();
        queue.Enqueue((start, 0));
        int visited = 0;

        while (queue.Count > 0 && visited < maxNodes)
        {
            (AutomationElement element, int depth) = queue.Dequeue();
            visited++;

            if (depth > 0)
            {
                string? t = ReadText(element);
                if (t is not null)
                {
                    foundText = t;
                    return element;
                }
            }

            if (depth >= maxDepth)
            {
                continue;
            }

            AutomationElement? child;
            try
            {
                child = TreeWalker.ControlViewWalker.GetFirstChild(element);
            }
            catch (Exception)
            {
                continue;
            }

            while (child is not null && visited + queue.Count < maxNodes)
            {
                queue.Enqueue((child, depth + 1));
                try
                {
                    child = TreeWalker.ControlViewWalker.GetNextSibling(child);
                }
                catch (Exception)
                {
                    break;
                }
            }
        }

        return null;
    }

    private static string? ReadText(AutomationElement element)
    {
        try
        {
            if (element.TryGetCurrentPattern(ValuePattern.Pattern, out object valuePattern))
            {
                string value = ((ValuePattern)valuePattern).Current.Value;

                // Electron 和浏览器的 Document 会把页面 URL 当成 Value 返回，
                // 那不是用户输入的内容。不排掉的话会误以为"读到了文本"，
                // 于是永远不去下层找真正的输入框。
                if (!LooksLikeUrl(value))
                {
                    return value;
                }
            }
        }
        catch (Exception)
        {
            // 有的控件声明支持 ValuePattern 但读取会抛
        }

        try
        {
            if (element.TryGetCurrentPattern(TextPattern.Pattern, out object textPattern))
            {
                return ((TextPattern)textPattern).DocumentRange.GetText(MaxTextLength);
            }
        }
        catch (Exception)
        {
        }

        return null;
    }

    /// <summary>
    /// 取"新增"的那一段：公共前缀之后、公共后缀之前。
    /// 纯删除返回空（删除不是输入）；整篇被替换也返回空，避免把一次重排当成打了一大段。
    /// </summary>
    internal static string Diff(string oldText, string newText)
    {
        int prefix = 0;
        int min = Math.Min(oldText.Length, newText.Length);
        while (prefix < min && oldText[prefix] == newText[prefix])
        {
            prefix++;
        }

        int endOld = oldText.Length - 1;
        int endNew = newText.Length - 1;
        while (endOld >= prefix && endNew >= prefix && oldText[endOld] == newText[endNew])
        {
            endOld--;
            endNew--;
        }

        int length = endNew - prefix + 1;
        if (length <= 0 || length > MaxCommitLength)
        {
            return string.Empty;
        }

        return newText.Substring(prefix, length);
    }

    internal static bool LooksLikeUrl(string text) =>
        text.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
        || text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
        || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 去掉 Unicode 私有区字符（U+E000–U+F8FF）。VS Code 之类的编辑器会把图标字体画成
    /// 这些码位，它们出现在文本里会被误当成用户输入。
    /// </summary>
    internal static string StripPrivateUse(string text)
    {
        bool hasPrivateUse = false;
        foreach (char c in text)
        {
            if (c >= '\uE000' && c <= '\uF8FF')
            {
                hasPrivateUse = true;
                break;
            }
        }

        if (!hasPrivateUse)
        {
            return text;
        }

        System.Text.StringBuilder builder = new(text.Length);
        foreach (char c in text)
        {
            if (c < '\uE000' || c > '\uF8FF')
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }

    internal static bool RuntimeIdEquals(int[]? a, int[]? b)
    {
        if (a is null || b is null)
        {
            return a is null && b is null;
        }

        if (a.Length != b.Length)
        {
            return false;
        }

        for (int i = 0; i < a.Length; i++)
        {
            if (a[i] != b[i])
            {
                return false;
            }
        }

        return true;
    }

    private static int[]? TryGetRuntimeId(AutomationElement element)
    {
        try
        {
            int[] id = element.GetRuntimeId();
            return id.Length > 0 ? id : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal static bool ContainsNonAscii(string text)
    {
        foreach (char c in text)
        {
            if (c > 0x7F)
            {
                return true;
            }
        }

        return false;
    }

    private static string NameOf(int pid)
    {
        if (NameCache.TryGetValue(pid, out string? cached))
        {
            return cached;
        }

        string name;
        try
        {
            name = Process.GetProcessById(pid).ProcessName + ".exe";
        }
        catch (Exception)
        {
            name = "unknown";
        }

        NameCache[pid] = name;
        return name;
    }

    private static void Trace(string message)
    {
        if (!TraceEnabled)
        {
            return;
        }

        try
        {
            File.AppendAllText(TracePath, $"{DateTime.Now:HH:mm:ss.fff} {message}\n");
        }
        catch (Exception)
        {
        }
    }

    private void Reset()
    {
        _lastPid = -1;
        _lastRuntimeId = null;
        _seenText = string.Empty;
        _confirmedText = string.Empty;
        _pendingText = string.Empty;
        _seenAt = DateTime.MinValue;
        _pendingSince = DateTime.MinValue;
    }

    public void Dispose()
    {
        _stop = true;
        _thread.Join(500);
    }
}

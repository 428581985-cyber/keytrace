using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using KeyTrace.Analysis;
using KeyTrace.Control;
using KeyTrace.Interop;

namespace KeyTrace.Collect;

/// <summary>
/// 全局物理击键采集。
///
/// 机制选择：Raw Input（RIDEV_INPUTSINK），不用 WH_KEYBOARD_LL。
/// 低级钩子的回调一旦超时，Windows 会**静默卸载**你的钩子——程序还在跑，却再也收不到键；
/// Raw Input 的输入进的是消息队列，处理慢了只是排队，不会被系统踢掉。
///
/// 窗口必须是隐藏的**顶层**窗口，不能是 message-only 窗口：
/// message-only 窗口收不到 RIDEV_INPUTSINK 的 WM_INPUT。
///
/// <para>
/// 两种运行方式共用同一套窗口与采集逻辑：
/// <list type="bullet">
/// <item><c>Run()</c>——自带消息循环，给 <c>keytrace collect</c> 调试用，Ctrl+C 退出</item>
/// <item><c>Start()</c>——只建窗口不循环，消息由 WinForms 的 Application.Run 泵，给常驻用</item>
/// </list>
/// </para>
/// </summary>
internal sealed class RawInputCollector : IDisposable
{
    private const string WindowClass = "KeyTraceRawInputSink";
    private const int RawBufferSize = 128;

    /// <summary>落盘与信号检查的间隔。见 WndProc 里 WM_TIMER 的注释。</summary>
    private const uint TickIntervalMs = 1_000;
    private const uint TickTimerId = 1;
    private const uint ShowCheckIntervalMs = 300;
    private const uint ShowCheckTimerId = 2;

    private readonly EventWriter _writer;
    private readonly string _baseDirectory;
    private readonly SessionTracker _sessions = new();
    private readonly object _sessionGate = new();
    private readonly ForegroundTracker _foreground = new();
    private readonly ExclusionList _exclusions;
    private readonly UiTextSampler _sampler;
    private volatile bool _captureText;
    private volatile bool _onlyRecordTextInputs;
    private readonly bool _enableGlobalHotkey;
    private volatile string? _imeOverride;
    private bool _samplerStarted;
    private readonly EventWaitHandle? _stopSignal;
    private readonly EventWaitHandle? _pauseSignal;
    private readonly EventWaitHandle? _showSignal;

    /// <summary>单调时钟，只用来算间隔；墙钟由 ts 字段承担。</summary>
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    /// <summary>必须作为字段持有：委托被 GC 回收后，原生回调会指向已释放的存根而崩溃。</summary>
    private readonly NativeMethods.WndProcDelegate _wndProc;

    private readonly IntPtr _rawBuffer = Marshal.AllocHGlobal(RawBufferSize);

    private IntPtr _hwnd;

    /// <summary>上一次上屏之后按了多少下键。用来识别"没有击键的文本变化"（粘贴、拖拽）。</summary>
    private int _keysSinceCommit;

    /// <summary>计数所属的会话。换会话要把计数清零，否则会串到别的应用上。</summary>
    private string _keysSid = string.Empty;

    /// <summary>上一次写 meta 的日期。跨天要补一条，否则新文件不知道自己是什么输入法方案。</summary>
    private readonly HashSet<int> _pressedVks = [];
    private DateOnly _metaDay;
    private bool _hotkeyRegistered;
    private bool _running;
    private bool _disposed;

    public RawInputCollector(
        EventWriter writer,
        EventWaitHandle? stopSignal = null,
        EventWaitHandle? pauseSignal = null,
        ExclusionList? exclusions = null,
        bool captureText = true,
        bool traceText = false,
        EventWaitHandle? showSignal = null,
        string? imeOverride = null,
        string? baseDirectory = null,
        bool enableGlobalHotkey = true,
        bool onlyRecordTextInputs = true)
    {
        _writer = writer;
        _baseDirectory = baseDirectory ?? UserConfig.BaseDirectoryFromEvents(writer.OutputDirectory);
        _stopSignal = stopSignal;
        _pauseSignal = pauseSignal;
        _showSignal = showSignal;
        _exclusions = exclusions ?? new ExclusionList();
        _captureText = captureText;
        _onlyRecordTextInputs = onlyRecordTextInputs;
        _enableGlobalHotkey = enableGlobalHotkey;
        _imeOverride = NormalizeImeOverride(imeOverride);
        _wndProc = OnWndProc;
        _sampler = new UiTextSampler(
            OnCommitText,
            () => IsPaused,
            _exclusions,
            traceText,
            traceText ? Path.Combine(writer.OutputDirectory, "uia-debug.log") : null,
            isTextCapturePaused: () => IsPaused || !_captureText);
    }

    /// <summary>暂停时切换回调，参数为"是否已暂停"。</summary>
    public event Action<bool>? PauseChanged;

    /// <summary>收到停止请求时触发。</summary>
    public event Action? Stopped;

    /// <summary>每次落盘事件后触发，供实时 UI 遥测订阅。</summary>
    public event Action<KeyEvent>? EventRecorded;

    /// <summary>外部实例通过命名事件请求呼出主窗口时触发。</summary>
    public event Action? ShowRequested;

    public long EventCount { get; private set; }

    public string DataDirectory => _writer.OutputDirectory;

    public ExclusionList Exclusions => _exclusions;

    public bool CaptureText => _captureText;

    public bool OnlyRecordTextInputs
    {
        get => _onlyRecordTextInputs;
        set => _onlyRecordTextInputs = value;
    }

    public string EffectiveIme => _imeOverride ?? ImeConfig.Describe();

    /// <summary>热键被别的程序占用时为 false，此时只能靠托盘菜单暂停。</summary>
    public bool HotkeyRegistered => _hotkeyRegistered;

    public bool IsPaused => _pauseSignal?.WaitOne(0) ?? false;

    /// <summary>建窗口、注册设备、装热键。不进入消息循环。</summary>
    public void Start()
    {
        CreateWindowHost();
        RegisterKeyboard();
        NativeMethods.SetTimer(_hwnd, new UIntPtr(TickTimerId), TickIntervalMs, IntPtr.Zero);
        NativeMethods.SetTimer(_hwnd, new UIntPtr(ShowCheckTimerId), ShowCheckIntervalMs, IntPtr.Zero);

        _hotkeyRegistered = _enableGlobalHotkey && GlobalHotkey.Register(_hwnd);
        _running = true;

        WriteSessionMeta();

        if ((_captureText || _onlyRecordTextInputs) && !_samplerStarted)
        {
            _samplerStarted = true;
            _sampler.Start();
        }
    }

    public void SetCaptureText(bool enabled)
    {
        _captureText = enabled;
        if (enabled && _running && !_samplerStarted)
        {
            _samplerStarted = true;
            _sampler.Start();
        }
    }

    public void SetImeOverride(string? imeOverride)
    {
        string? normalized = NormalizeImeOverride(imeOverride);
        if (string.Equals(_imeOverride, normalized, StringComparison.Ordinal))
        {
            return;
        }

        _imeOverride = normalized;
        if (_running)
        {
            WriteSessionMeta();
        }
    }

    /// <summary>调试模式的阻塞循环，Ctrl+C 与 stop 信号都能让它退出。</summary>
    public void Run()
    {
        Start();
        while (_running && NativeMethods.GetMessage(out NativeMethods.MSG msg, IntPtr.Zero, 0, 0) > 0)
        {
            NativeMethods.TranslateMessage(ref msg);
            NativeMethods.DispatchMessage(ref msg);
        }

        _writer.Flush();
    }

    public void RequestStop()
    {
        if (!_running)
        {
            return;
        }

        _running = false;
        _writer.Flush();
        Stopped?.Invoke();

        // 调试模式下有人在泵自己的循环，发个 WM_CLOSE 让它自然收尾
        if (_hwnd != IntPtr.Zero)
        {
            NativeMethods.PostMessage(_hwnd, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        }
    }

    public void TogglePause()
    {
        if (_pauseSignal is null)
        {
            return;
        }

        bool nowPaused = !IsPaused;
        if (nowPaused)
        {
            _pauseSignal.Set();
            lock (_sessionGate)
            {
                _pressedVks.Clear();
            }
        }
        else
        {
            _pauseSignal.Reset();
        }

        _writer.Flush();
        PauseChanged?.Invoke(nowPaused);
    }

    private void CreateWindowHost()
    {
        IntPtr instance = NativeMethods.GetModuleHandle(null);

        NativeMethods.WNDCLASSEX wc = new()
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEX>(),
            lpfnWndProc = _wndProc,
            hInstance = instance,
            lpszClassName = WindowClass,
        };

        if (NativeMethods.RegisterClassEx(ref wc) == 0)
        {
            throw new InvalidOperationException(
                $"RegisterClassEx 失败，错误码 {Marshal.GetLastWin32Error()}");
        }

        _hwnd = NativeMethods.CreateWindowEx(
            0, WindowClass, "keytrace", NativeMethods.WS_POPUP,
            0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);

        if (_hwnd == IntPtr.Zero)
        {
            throw new InvalidOperationException(
                $"CreateWindowEx 失败，错误码 {Marshal.GetLastWin32Error()}");
        }
    }

    private void RegisterKeyboard()
    {
        NativeMethods.RAWINPUTDEVICE[] devices =
        [
            new()
            {
                UsagePage = NativeMethods.HID_USAGE_PAGE_GENERIC,
                Usage = NativeMethods.HID_USAGE_GENERIC_KEYBOARD,
                Flags = NativeMethods.RIDEV_INPUTSINK,
                Target = _hwnd,
            },
        ];

        if (!NativeMethods.RegisterRawInputDevices(
                devices, 1, (uint)Marshal.SizeOf<NativeMethods.RAWINPUTDEVICE>()))
        {
            throw new InvalidOperationException(
                $"RegisterRawInputDevices 失败，错误码 {Marshal.GetLastWin32Error()}");
        }
    }

    private IntPtr OnWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case NativeMethods.WM_INPUT:
                HandleRawInput(lParam);
                return IntPtr.Zero;

            // 定时器干两件事：落盘 + 检查停止信号。
            // 为什么不能"下一条按键到来时顺便 flush"：打完最后一个字就去开会、或者进程被杀，
            // 那批数据永远等不到下一次按键，会整批丢掉。
            // 停止信号用轮询而不是 WaitOne 阻塞，是因为不能被阻塞在采集线程上。
            case NativeMethods.WM_TIMER:
                if (wParam.ToInt64() == ShowCheckTimerId)
                {
                    bool signaled = false;
                    if (_showSignal?.WaitOne(0) == true)
                    {
                        _showSignal.Reset();
                        signaled = true;
                    }

                    if (ControlSignals.ConsumeShowTrigger(_baseDirectory))
                    {
                        signaled = true;
                    }

                    if (signaled)
                    {
                        ShowRequested?.Invoke();
                    }

                    return IntPtr.Zero;
                }

                _writer.Flush();

                if (DateOnly.FromDateTime(DateTime.Now) != _metaDay)
                {
                    WriteSessionMeta();
                }

                if (_stopSignal?.WaitOne(0) == true)
                {
                    RequestStop();
                }

                return IntPtr.Zero;

            case NativeMethods.WM_HOTKEY:
                if (wParam.ToInt32() == GlobalHotkey.Id)
                {
                    TogglePause();
                }

                return IntPtr.Zero;

            case NativeMethods.WM_CLOSE:
                NativeMethods.DestroyWindow(hwnd);
                return IntPtr.Zero;

            case NativeMethods.WM_DESTROY:
                // 调试模式靠这条退出；常驻模式下没有自己的循环，PostQuitMessage 是空操作
                NativeMethods.PostQuitMessage(0);
                return IntPtr.Zero;

            default:
                return NativeMethods.DefWindowProc(hwnd, msg, wParam, lParam);
        }
    }

    private long _lastFullscreenCheckMono = -1000;
    private bool _cachedFullscreen;

    private bool IsFullscreenForegroundCached(long mono)
    {
        if (mono - _lastFullscreenCheckMono >= 250)
        {
            _lastFullscreenCheckMono = mono;
            _cachedFullscreen = FullscreenDetector.IsFullscreenForeground(_hwnd);
        }

        return _cachedFullscreen;
    }

    private void HandleRawInput(IntPtr lParam)
    {
        uint headerSize = (uint)Marshal.SizeOf<NativeMethods.RAWINPUTHEADER>();
        uint size = 0;

        // 第一次调用只问"要多大"，不写数据
        if (NativeMethods.GetRawInputData(
                lParam, NativeMethods.RID_INPUT, IntPtr.Zero, ref size, headerSize) != 0)
        {
            return;
        }

        if (size == 0 || size > RawBufferSize)
        {
            return;
        }

        if (NativeMethods.GetRawInputData(
                lParam, NativeMethods.RID_INPUT, _rawBuffer, ref size, headerSize) != size)
        {
            return;
        }

        NativeMethods.RAWINPUT raw = Marshal.PtrToStructure<NativeMethods.RAWINPUT>(_rawBuffer);
        if (raw.Header.Type != NativeMethods.RIM_TYPEKEYBOARD)
        {
            return;
        }

        Record(raw.Keyboard);
    }

    /// <summary>
    /// 每次启动写一条 meta 事件，记录当时的输入法方案。
    /// 全拼和双拼的键位负担完全不同，没有这一条，历史数据没法和后来的对上。
    /// </summary>
    private void WriteSessionMeta()
    {
        DateTime now = DateTime.Now;
        DateOnly today = DateOnly.FromDateTime(now);
        long mono = _clock.ElapsedMilliseconds;
        string? overridden = _imeOverride;
        string sid = ObserveSession("keytrace", mono, today, countKey: false, resetKeysOnNewSession: false);

        KeyEvent ev = new()
        {
            Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Mono = mono,
            Ev = "meta",
            Text = "ime=" + (overridden ?? ImeConfig.Describe()),
            Src = overridden is not null ? "config" : "registry",
            Exe = "keytrace",
            Sid = sid,
        };

        _writer.Write(ev.ToJsonLine(), today);
        _metaDay = today;
        EventRecorded?.Invoke(ev);
    }

    /// <summary>
    /// UIA 采样线程的回调：把新增文本写成 commit 事件。
    /// 注意这个方法跑在采样线程上，和消息循环线程并发写同一个文件，
    /// 所以 EventWriter 内部有锁。
    /// </summary>
    private void OnCommitText(string text, string exe, int pid, string eventName)
    {
        if (!_running || IsPaused || !_captureText)
        {
            return;
        }

        long mono = _clock.ElapsedMilliseconds;
        DateTime now = DateTime.Now;
        DateOnly today = DateOnly.FromDateTime(now);
        string sid;
        int keys;
        lock (_sessionGate)
        {
            sid = _sessions.Observe(exe, mono, today);
            if (sid != _keysSid)
            {
                _keysSid = sid;
                _keysSinceCommit = 0;
                _pressedVks.Clear();
            }

            keys = _keysSinceCommit;
            if (eventName == "commit")
            {
                if (keys <= 0)
                {
                    return;
                }

                _keysSinceCommit = 0;
            }
        }

        long nowTs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        KeyEvent inMemoryEvent = new()
        {
            Ts = nowTs,
            Mono = mono,
            Ev = eventName,
            Text = text,
            Src = "uia",
            Keys = keys,
            Pid = pid,
            Exe = exe,
            Sid = sid,
        };

        // 零明文落盘：comp 仅用于内存实时 HUD 归因，不落盘；commit 只落盘纯数字字数统计，绝不保存任何明文
        if (eventName == "commit")
        {
            (int zhChars, int enChars, int symChars) = CountCommitChars(text);
            KeyEvent diskEvent = new()
            {
                Ts = nowTs,
                Mono = mono,
                Ev = "commit",
                Text = null,
                Src = "stat",
                Keys = keys,
                ZhChars = zhChars,
                EnChars = enChars,
                SymChars = symChars,
                Pid = pid,
                Exe = exe,
                Sid = sid,
            };
            _writer.Write(diskEvent.ToJsonLine(), today);
            EventCount++;
        }

        EventRecorded?.Invoke(inMemoryEvent);
    }

    internal static (int ZhChars, int EnChars, int SymChars) CountCommitChars(string text)
    {
        int zh = 0;
        int en = 0;
        int sym = 0;
        foreach (char ch in text)
        {
            if (ch is >= '\u3400' and <= '\u9FFF')
            {
                zh++;
            }
            else if ((ch is >= 'a' and <= 'z') || (ch is >= 'A' and <= 'Z') || (ch is >= '0' and <= '9'))
            {
                en++;
            }
            else if (ch is >= '!' and <= '~')
            {
                sym++;
            }
        }

        return (zh, en, sym);
    }

    private void Record(NativeMethods.RAWKEYBOARD kb)
    {
        // 暂停期间一个事件都不记——连键码都不记，这是"暂停"该有的样子
        if (!_running || IsPaused)
        {
            return;
        }

        // 255 是输入法用来查询 Shift 状态的伪按键，不是真实击键
        if (kb.VKey is 0 or 0xFF)
        {
            return;
        }

        bool isUp = (kb.Flags & NativeMethods.RI_KEY_BREAK) != 0;
        long mono = _clock.ElapsedMilliseconds;
        DateTime now = DateTime.Now;
        DateOnly today = DateOnly.FromDateTime(now);

        (uint pid, string exe) = _foreground.Current();

        // 排除名单里的程序（密码管理器、网银等）与密码输入框连键码都不记
        if (_exclusions.IsExcluded(exe) || _sampler.IsPasswordFocusedFor((int)pid))
        {
            return;
        }

        int exactVk = ResolveExactVk(kb.VKey, kb.MakeCode, kb.Flags);
        int mods = ReadModifiers();
        bool isRepeat;
        lock (_sessionGate)
        {
            if (isUp)
            {
                _pressedVks.Remove(exactVk);
                isRepeat = false;
            }
            else
            {
                isRepeat = !_pressedVks.Add(exactVk);
            }
        }

        // 长按自动连发（如长按 Backspace / 空格 / 方向键）：不记录为真实敲击，防止 30ms 连发拉爆 WPM 与污染单键速度
        if (!isUp && isRepeat)
        {
            return;
        }

        if (!isUp)
        {
            _sampler.NotifyKeyActivity();
        }

        // 第一层：彻底过滤所有 Ctrl/Alt/Win 组合快捷键、纯修饰键及功能键/媒体键
        // 第二层：仅在非全屏独占的文本输入场景（Edit / 可编辑文档 / 编辑器与终端）做完整录制分析
        // 被过滤的非修饰真实按下按键记为轻量 "kc"（带 vk/sc，供今日计数与频次热力图），
        // 纯修饰键记为轻量 "km"（仅用于频次热力图，绝不进入打字归因、失误率、WPM 或今日总击键）。
        bool filteredByShortcut = !ShouldRecordKeyEvent(kb.VKey, mods);
        bool filteredByFullscreen = !filteredByShortcut && IsFullscreenForegroundCached(mono);
        bool filteredByScene = !filteredByShortcut && !filteredByFullscreen && _onlyRecordTextInputs && !_sampler.IsEditableTextFocusedFor((int)pid, exe);
        if (filteredByShortcut || filteredByFullscreen || filteredByScene)
        {
            if (!isUp && !isRepeat)
            {
                bool isMod = KeyCatalog.IsModifier(exactVk);
                KeyEvent freqOnly = new()
                {
                    Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    Mono = mono,
                    Ev = isMod ? "km" : "kc",
                    Vk = exactVk,
                    Sc = kb.MakeCode,
                };
                _writer.Write(freqOnly.ToJsonLine(), today);
                EventCount++;
                EventRecorded?.Invoke(freqOnly);
            }

            return;
        }

        string sid = ObserveSession(
            exe,
            mono,
            today,
            countKey: ShouldCountTypingKey(kb.VKey, mods, isUp, isRepeat),
            resetKeysOnNewSession: true);

        KeyEvent ev = new()
        {
            Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Mono = mono,
            Ev = isUp ? "ku" : "kd",
            Vk = kb.VKey,
            Sc = kb.MakeCode,
            Mods = mods,
            Pid = (int)pid,
            Exe = exe,
            Sid = sid,
        };

        _writer.Write(ev.ToJsonLine(), today);
        EventCount++;
        EventRecorded?.Invoke(ev);
    }

    /// <summary>结合扫描码与 E0 扩展标志，区分左/右 Shift、Ctrl、Alt。</summary>
    internal static int ResolveExactVk(ushort vKey, ushort makeCode, ushort flags)
    {
        bool isE0 = (flags & NativeMethods.RI_KEY_E0) != 0;
        return vKey switch
        {
            16 => makeCode == 0x36 ? 161 : 160,
            17 => isE0 ? 163 : 162,
            18 => isE0 ? 165 : 164,
            _ => vKey,
        };
    }

    /// <summary>第一层过滤：丢弃 Ctrl/Alt/Win 组合快捷键、纯修饰键、F1–F24 与多媒体键，保留正常打字与 Shift 符号。</summary>
    internal static bool ShouldRecordKeyEvent(int vk, int mods)
    {
        if ((mods & 0b1110) != 0)
        {
            return false;
        }

        if (KeyCatalog.IsModifier(vk))
        {
            return false;
        }

        if ((vk >= 0x70 && vk <= 0x87) || (vk >= 0xA6 && vk <= 0xB7))
        {
            return false;
        }

        return true;
    }

    internal static bool ShouldCountTypingKey(int vk, int mods, bool isUp, bool isRepeat)
    {
        if (isUp)
        {
            return false;
        }

        if ((mods & 0b1110) != 0)
        {
            return false;
        }

        if (KeyCatalog.IsModifier(vk))
        {
            return false;
        }

        if (isRepeat && vk != 8)
        {
            return false;
        }

        return true;
    }

    private string ObserveSession(string exe, long mono, DateOnly today, bool countKey, bool resetKeysOnNewSession)
    {
        lock (_sessionGate)
        {
            string sid = _sessions.Observe(exe, mono, today);
            if (resetKeysOnNewSession && sid != _keysSid)
            {
                _keysSid = sid;
                _keysSinceCommit = 0;
                _pressedVks.Clear();
            }

            if (countKey)
            {
                _keysSinceCommit++;
            }

            return sid;
        }
    }

    private static string? NormalizeImeOverride(string? imeOverride)
    {
        if (string.IsNullOrWhiteSpace(imeOverride) || string.Equals(imeOverride, "auto", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return imeOverride.Trim();
    }

    /// <summary>从当前按键状态反推修饰键，对应事件格式里的 mods 位图。</summary>
    private static int ReadModifiers()
    {
        const int VK_SHIFT = 0x10;
        const int VK_CONTROL = 0x11;
        const int VK_MENU = 0x12;
        const int VK_LWIN = 0x5B;

        int mods = 0;
        if (IsDown(VK_SHIFT)) mods |= 1;
        if (IsDown(VK_CONTROL)) mods |= 2;
        if (IsDown(VK_MENU)) mods |= 4;
        if (IsDown(VK_LWIN)) mods |= 8;
        return mods;
    }

    private static bool IsDown(int virtualKey) => (NativeMethods.GetAsyncKeyState(virtualKey) & 0x8000) != 0;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _sampler.Dispose();
        _writer.Flush();

        if (_hwnd != IntPtr.Zero)
        {
            if (_hotkeyRegistered)
            {
                GlobalHotkey.Unregister(_hwnd);
            }

            NativeMethods.KillTimer(_hwnd, new UIntPtr(TickTimerId));
            NativeMethods.KillTimer(_hwnd, new UIntPtr(ShowCheckTimerId));
            NativeMethods.DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }

        Marshal.FreeHGlobal(_rawBuffer);
    }
}

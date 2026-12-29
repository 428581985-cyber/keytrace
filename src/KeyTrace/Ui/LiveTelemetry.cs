using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using KeyTrace.Analysis;
using KeyTrace.Collect;

namespace KeyTrace.Ui;

internal sealed record LiveFeedItem(
    long Ts,
    string Exe,
    string Kind,
    string? Text,
    int Keys,
    string? WrongKey,
    string? RightKey);

internal enum HudVerdictKind
{
    None,
    CommitClean,
    KeyTypo,
    SelectionError,
    Rewording,
}

internal sealed record LiveHudInsight(
    long Ts,
    HudVerdictKind Kind,
    string? RecognizedText,
    string? ErrorTarget,
    string VerdictBadge,
    string DetailText,
    bool IsComposing,
    string? RedactedDetailText);

internal sealed record LiveTelemetrySnapshot(
    long TodayKeystrokes,
    long SessionKeystrokes,
    int LiveWpm,
    string CurrentExe,
    long? LastEventTs,
    string? LastCorrectionText,
    string? LastCorrectionCompact,
    long? LastCorrectionTs,
    string? CurrentIme,
    IReadOnlyList<LiveFeedItem> Feed,
    IReadOnlyList<int> LiveHourlyDelta,
    LiveHudInsight? HudInsight = null);

/// <summary>
/// 线程安全的实时打字遥测状态。
/// 采集钩子只往这里推轻量事件，UI 线程用 DispatcherTimer 定期拉取快照，
/// 绝不在击键热路径上做跨线程封送或文件读取。
/// </summary>
internal sealed class LiveTelemetry
{
    private const long ActiveWindowMs = 30_000;
    private const long IdleZeroWpmMs = 2_000;
    private const long MaxStepGapMs = 2_000;
    private const long CorrectionWindowMs = 3_000;
    private const long CorrectionHighlightMs = 8_000;
    private const long HudInsightFreshMs = 10_000;
    private const long LongPauseThresholdMs = 2_000;
    private const int MaxTypoBackspaces = 3;
    private const long SelectionWindowMs = 3_500;
    private const long PendingCorrectionCommitWindowMs = 4_500;
    private const long ComposingProtectWindowMs = 1_500;
    private const int MaxWordBufferChars = 32;
    private const int MaxFeedItems = 80;
    private const int VkBackspace = 8;
    private const int VkOemPlus = 187;
    private const int VkOemComma = 188;
    private const int VkOemMinus = 189;
    private const int VkOemPeriod = 190;
    private const int VkOemOpenBrackets = 219;
    private const int VkOemCloseBrackets = 221;
    private const long ImePagingWindowMs = 3_500;

    private static readonly Lazy<Dictionary<char, List<(string Syllable, string Code)>>> HanziByChar =
        new(BuildHanziLookup);

    private readonly object _gate = new();
    private readonly List<long> _windowTimestamps = [];
    private readonly List<long> _liveKeyTimestamps = [];
    private readonly List<(long Ts, int Vk, bool IsMiss)> _liveKeyDeltas = [];
    private readonly LinkedList<LiveFeedItem> _feed = new();
    private readonly StringBuilder _wordChars = new(MaxWordBufferChars);
    private readonly Dictionary<int, (char DeletedChar, string DeletedDisplay, long BsTs, int RunLen)> _deletedByPos = [];

    private DateOnly _currentDay = DateOnly.FromDateTime(DateTime.Now);
    private long _seededTodayBase;
    private long _sessionKeystrokes;
    private string _currentExe = "";
    private long? _lastEventTs;
    private string? _currentIme;

    private string _wordSid = "";
    private long? _lastTypingKeyTs;
    private int _bsRunCount;
    private long _bsLastTs;
    private bool _pendingBsLongPause;
    private bool _wordHadTypoInCurrentRun;
    private bool _closedWordPendingCommit;

    private (char KeyChar, string Display, long Ts, string Sid)? _lastTypableKey;
    private (char DeletedChar, string DeletedDisplay, long BsTs, string Sid, int BsCount)? _pendingCorrection;
    private (char DeletedChar, string DeletedDisplay, char RightChar, string RightDisplay, bool IsAdjacent, long Ts, string Sid, int KeyIndexInWord, int WordLenAtFix)? _recentKeyCorrection;
    private (string Text, bool IsChinese, long Ts, string Sid)? _lastCommit;
    private (string OriginalText, string DeletedFragment, int DeletedCount, long Ts, string Sid)? _pendingCharReplace;
    private string? _lastCompText;
    private long? _lastCompTs;
    private string? _lastCompSid;
    private LiveHudInsight? _hudInsight;

    private string? _lastCorrectionText;
    private string? _lastCorrectionCompact;
    private long? _lastCorrectionTs;

    private string _hmPrevSid = "";
    private long _hmPrevTs;
    private int _hmPrevVk;
    private bool _hmPrevTypable;
    private int _hmBsRun;
    private int _hmDeletedVk;
    private long _hmBsTs;
    private int? _lastPressedVk;
    private long _lastPressedTs;

    private string? _tailedFilePath;
    private long _tailOffset;
    private bool _tailInitialized;

    public void SeedFromTodayCount(long keystrokes, long? upToTs = null)
    {
        lock (_gate)
        {
            RollDayIfNeeded(DateOnly.FromDateTime(DateTime.Now));
            _seededTodayBase = Math.Max(0, keystrokes);
            if (upToTs is long cutoff)
            {
                _liveKeyTimestamps.RemoveAll(t => t <= cutoff);
                _liveKeyDeltas.RemoveAll(x => x.Ts <= cutoff);
            }
            else
            {
                _liveKeyTimestamps.Clear();
                _liveKeyDeltas.Clear();
            }
        }
    }

    public void SeedRecentFeed(IEnumerable<LiveFeedItem> items)
    {
        lock (_gate)
        {
            if (_feed.Count >= MaxFeedItems)
            {
                return;
            }

            List<LiveFeedItem> merged = [.. _feed];
            HashSet<(long Ts, string Kind, string Exe)> seen = [.. merged.Select(x => (x.Ts, x.Kind, x.Exe))];

            foreach (LiveFeedItem item in items)
            {
                if (seen.Add((item.Ts, item.Kind, item.Exe)))
                {
                    merged.Add(item);
                }
            }

            merged.Sort((a, b) => b.Ts.CompareTo(a.Ts));
            _feed.Clear();
            foreach (LiveFeedItem item in merged.Take(MaxFeedItems))
            {
                _feed.AddLast(item);
            }
        }
    }

    public void Observe(KeyEvent ev) =>
        ObserveCore(ev.Ts, ev.Ev, ev.Vk, ev.Mods, ev.Exe, ev.Sid, ev.Text, ev.Keys);

    public void ObserveRecord(EventRecord ev) =>
        ObserveCore(ev.Ts, ev.Ev, ev.Vk, ev.Mods, ev.Exe, ev.Sid, ev.Text, ev.Keys);

    /// <summary>
    /// 独立只读视图模式用：按文件偏移增量追踪当日 .jsonl，保持计数、实时 WPM 与心跳跳动。
    /// 初始化首次调用直接定位到当前文件末尾（配合 SeedRecentFeed），避免重复计数历史击键。
    /// </summary>
    public void PollTodayFile(string eventsDirectory)
    {
        DateOnly today = DateOnly.FromDateTime(DateTime.Now);
        string path = Path.Combine(eventsDirectory, $"{today.ToString("yyyy-MM-dd")}.jsonl");
        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (!string.Equals(_tailedFilePath, path, StringComparison.OrdinalIgnoreCase))
            {
                _tailedFilePath = path;
                _tailOffset = stream.Length;
                _tailInitialized = true;
                return;
            }

            if (!_tailInitialized)
            {
                _tailOffset = stream.Length;
                _tailInitialized = true;
                return;
            }

            if (stream.Length < _tailOffset)
            {
                _tailOffset = 0;
            }

            if (stream.Length == _tailOffset)
            {
                return;
            }

            stream.Seek(_tailOffset, SeekOrigin.Begin);
            using MemoryStream chunk = new();
            stream.CopyTo(chunk);
            byte[] bytes = chunk.ToArray();
            int lastNewline = Array.LastIndexOf(bytes, (byte)'\n');
            if (lastNewline < 0)
            {
                return;
            }

            int consumed = lastNewline + 1;
            _tailOffset += consumed;

            string text = Encoding.UTF8.GetString(bytes, 0, consumed);
            using StringReader reader = new(text);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                if (EventRecord.TryParse(line, out EventRecord rec))
                {
                    ObserveRecord(rec);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 文件轮转或被系统短暂占用时跳过本轮
        }
    }

    public (Dictionary<int, int> HitsDelta, Dictionary<int, int> MissesDelta, int? ActiveVk) SnapshotKeyDeltas(
        long afterTs,
        long? nowTs = null)
    {
        long now = nowTs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (_gate)
        {
            RollDayIfNeeded(DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(now).ToLocalTime().Date));
            Dictionary<int, int> hits = [];
            Dictionary<int, int> misses = [];
            foreach ((long ts, int vk, bool isMiss) in _liveKeyDeltas)
            {
                if (ts <= afterTs)
                {
                    continue;
                }

                hits[vk] = hits.GetValueOrDefault(vk) + 1;
                if (isMiss)
                {
                    misses[vk] = misses.GetValueOrDefault(vk) + 1;
                }
            }

            int? activeVk = _lastPressedVk is int pvk && now - _lastPressedTs <= 380 ? pvk : null;
            return (hits, misses, activeVk);
        }
    }

    public LiveTelemetrySnapshot Snapshot(long? nowTs = null)
    {
        long now = nowTs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (_gate)
        {
            RollDayIfNeeded(DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(now).ToLocalTime().Date));
            PruneWindow(now);

            int liveWpm = ComputeLiveWpm(now);
            bool correctionFresh = _lastCorrectionTs is long cts && now - cts <= CorrectionHighlightMs;
            LiveHudInsight? hudInsight = _hudInsight is { } hi && now - hi.Ts <= HudInsightFreshMs
                ? hi
                : null;
            int[] hourlyDelta = new int[24];
            foreach (long keyTs in _liveKeyTimestamps)
            {
                DateTime localTime = DateTimeOffset.FromUnixTimeMilliseconds(keyTs).ToLocalTime().DateTime;
                if (DateOnly.FromDateTime(localTime) == _currentDay)
                {
                    hourlyDelta[localTime.Hour]++;
                }
            }

            return new LiveTelemetrySnapshot(
                TodayKeystrokes: _seededTodayBase + _liveKeyTimestamps.Count,
                SessionKeystrokes: _sessionKeystrokes,
                LiveWpm: liveWpm,
                CurrentExe: _currentExe,
                LastEventTs: _lastEventTs,
                LastCorrectionText: correctionFresh ? _lastCorrectionText : null,
                LastCorrectionCompact: correctionFresh ? _lastCorrectionCompact : null,
                LastCorrectionTs: correctionFresh ? _lastCorrectionTs : null,
                CurrentIme: _currentIme,
                Feed: [.. _feed],
                LiveHourlyDelta: hourlyDelta,
                HudInsight: hudInsight);
        }
    }

    private void ObserveCore(long ts, string ev, int vk, int mods, string exe, string sid, string? text, int? keys)
    {
        lock (_gate)
        {
            long effectiveTs = ts > 0 ? ts : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            DateOnly evDay = DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(effectiveTs).ToLocalTime().Date);
            RollDayIfNeeded(evDay);

            if (ev == "meta")
            {
                if (text is not null && text.StartsWith("ime=", StringComparison.Ordinal))
                {
                    _currentIme = text[4..].Trim();
                }

                return;
            }

            if (ev == "kc")
            {
                _lastEventTs = Math.Max(_lastEventTs ?? 0, effectiveTs);
                _liveKeyTimestamps.Add(effectiveTs);
                _sessionKeystrokes++;
                if (vk > 0)
                {
                    RecordHeatmapFrequencyOnlyKey(effectiveTs, vk);
                }

                return;
            }

            if (ev == "km")
            {
                if (vk > 0)
                {
                    RecordHeatmapFrequencyOnlyKey(effectiveTs, vk);
                }

                return;
            }

            if (ev == "kd")
            {
                bool hasCommandMod = (mods & 0b1110) != 0;
                if (KeyCatalog.IsModifier(vk) || hasCommandMod)
                {
                    return;
                }

                SwitchActiveExeIfNeeded(exe);

                _lastEventTs = Math.Max(_lastEventTs ?? 0, effectiveTs);
                _liveKeyTimestamps.Add(effectiveTs);
                _sessionKeystrokes++;
                RecordHeatmapLiveKey(effectiveTs, vk, sid);

                bool isImePaging = IsImeCandidatePagingKey(vk, mods, effectiveTs, sid);
                if (!isImePaging && IsSpeedKey(vk))
                {
                    _windowTimestamps.Add(effectiveTs);
                }

                PruneWindow(effectiveTs);

                if (!isImePaging)
                {
                    TrackCorrection(effectiveTs, vk, mods, exe, sid);
                }

                return;
            }

            if (ev == "comp")
            {
                if (string.IsNullOrEmpty(text))
                {
                    return;
                }

                string cleanComp = UiTextSampler.StripPrivateUse(text).Replace("\uFFFC", string.Empty, StringComparison.Ordinal).Trim();
                if (cleanComp.Length == 0 || UiTextSampler.LooksLikeUrl(cleanComp))
                {
                    return;
                }

                SwitchActiveExeIfNeeded(exe);

                _lastEventTs = Math.Max(_lastEventTs ?? 0, effectiveTs);
                _lastCompText = cleanComp;
                _lastCompTs = effectiveTs;
                _lastCompSid = sid;

                bool recentErrorActive = _hudInsight is { Kind: HudVerdictKind.KeyTypo or HudVerdictKind.SelectionError } hi
                    && (effectiveTs - hi.Ts <= ComposingProtectWindowMs
                        || (_recentKeyCorrection is { } rc && rc.Sid == sid && effectiveTs - rc.Ts <= PendingCorrectionCommitWindowMs));

                if (!recentErrorActive)
                {
                    _hudInsight = new LiveHudInsight(
                        Ts: effectiveTs,
                        Kind: HudVerdictKind.None,
                        RecognizedText: $"组字 {TruncatePreview(cleanComp, 14)}",
                        ErrorTarget: null,
                        VerdictBadge: "输入中",
                        DetailText: "拼音组字中...",
                        IsComposing: true,
                        RedactedDetailText: "正在输入...");
                }

                return;
            }

            if (ev == "commit")
            {
                if ((keys ?? 0) <= 0 || string.IsNullOrEmpty(text))
                {
                    return;
                }

                string clean = UiTextSampler.StripPrivateUse(text).Replace("\uFFFC", string.Empty, StringComparison.Ordinal).Trim();
                if (clean.Length == 0 || UiTextSampler.LooksLikeUrl(clean))
                {
                    return;
                }

                SwitchActiveExeIfNeeded(exe);

                _lastEventTs = Math.Max(_lastEventTs ?? 0, effectiveTs);
                PushFeed(new LiveFeedItem(
                    Ts: effectiveTs,
                    Exe: exe,
                    Kind: "commit",
                    Text: clean,
                    Keys: keys!.Value,
                    WrongKey: null,
                    RightKey: null));

                UpdateHudInsightOnCommit(clean, keys.Value, effectiveTs, sid);
            }
        }
    }

    private void SwitchActiveExeIfNeeded(string exe)
    {
        if (string.IsNullOrEmpty(exe)
            || string.Equals(exe, "unknown", StringComparison.OrdinalIgnoreCase)
            || string.Equals(exe, "keytrace", StringComparison.OrdinalIgnoreCase)
            || string.Equals(exe, "keytrace.exe", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!string.IsNullOrEmpty(_currentExe)
            && !string.Equals(_currentExe, exe, StringComparison.OrdinalIgnoreCase))
        {
            // 跨应用切换时清空上一应用的文本上下文与诊断，防止旧应用字词泄露到不暴露文本的程序（如微信）
            _wordChars.Clear();
            _deletedByPos.Clear();
            _bsRunCount = 0;
            _pendingBsLongPause = false;
            _wordHadTypoInCurrentRun = false;
            _closedWordPendingCommit = false;
            _pendingCorrection = null;
            _lastTypableKey = null;
            _recentKeyCorrection = null;
            _pendingCharReplace = null;
            _lastCommit = null;
            _lastCompText = null;
            _lastCompTs = null;
            _lastCompSid = null;
            _hudInsight = null;
            _lastCorrectionText = null;
            _lastCorrectionCompact = null;
            _lastCorrectionTs = null;
        }

        _currentExe = exe;
    }

    private void TrackCorrection(long ts, int vk, int mods, string exe, string sid)
    {
        if (!string.Equals(_wordSid, sid, StringComparison.Ordinal))
        {
            _wordChars.Clear();
            _deletedByPos.Clear();
            _wordSid = sid;
            _bsRunCount = 0;
            _pendingBsLongPause = false;
            _wordHadTypoInCurrentRun = false;
            _closedWordPendingCommit = false;
            _pendingCorrection = null;
            _lastTypableKey = null;
            _pendingCharReplace = null;
        }

        if (vk == VkBackspace)
        {
            _closedWordPendingCommit = false;
            long? iki = _lastTypingKeyTs is long prevTypingTs && ts > prevTypingTs
                ? ts - prevTypingTs
                : null;

            if (_bsRunCount > 0 && ts - _bsLastTs <= CorrectionWindowMs)
            {
                _bsRunCount++;
            }
            else
            {
                _bsRunCount = 1;
                _pendingBsLongPause = iki is > LongPauseThresholdMs;
            }

            _bsLastTs = ts;

            if (_wordChars.Length > 0)
            {
                int poppedIndex = _wordChars.Length - 1;
                char poppedChar = _wordChars[poppedIndex];
                _wordChars.Remove(poppedIndex, 1);

                if (_lastTypableKey is { } prev && prev.Sid == sid && ts - prev.Ts <= CorrectionWindowMs)
                {
                    _pendingCorrection = (prev.KeyChar, prev.Display, ts, sid, 1);
                    _lastTypableKey = null;
                }
                else if (_pendingCorrection is { } pending && pending.Sid == sid && ts - pending.BsTs <= CorrectionWindowMs)
                {
                    _pendingCorrection = (pending.DeletedChar, pending.DeletedDisplay, ts, sid, pending.BsCount + 1);
                }
                else
                {
                    _pendingCorrection = null;
                }

                if (_bsRunCount <= MaxTypoBackspaces && !_pendingBsLongPause)
                {
                    _deletedByPos[poppedIndex] = (poppedChar, FormatCharDisplay(poppedChar), ts, _bsRunCount);
                }
                else if (_pendingBsLongPause)
                {
                    _deletedByPos.Clear();
                }

                if (_bsRunCount > MaxTypoBackspaces)
                {
                    _deletedByPos.Clear();
                    _pendingCorrection = null;
                    _recentKeyCorrection = null;
                    _wordHadTypoInCurrentRun = false;
                    _hudInsight = new LiveHudInsight(
                        Ts: ts,
                        Kind: HudVerdictKind.Rewording,
                        RecognizedText: BuildRecognizedPreview(ts, sid),
                        ErrorTarget: null,
                        VerdictBadge: "已过滤",
                        DetailText: $"连删 {_bsRunCount} 次 · 改措辞",
                        IsComposing: false,
                        RedactedDetailText: $"连删 {_bsRunCount} 次 · 改措辞（已过滤）");
                }
                else if (_bsRunCount == 1 && _pendingBsLongPause && iki is long pauseMs)
                {
                    _deletedByPos.Clear();
                    _wordHadTypoInCurrentRun = false;
                    _hudInsight = new LiveHudInsight(
                        Ts: ts,
                        Kind: HudVerdictKind.Rewording,
                        RecognizedText: BuildRecognizedPreview(ts, sid),
                        ErrorTarget: null,
                        VerdictBadge: "已过滤",
                        DetailText: $"停顿 {pauseMs / 1000.0:0.1}s · 改措辞",
                        IsComposing: false,
                        RedactedDetailText: $"停顿 {pauseMs / 1000.0:0.1}s 后退格 · 已过滤");
                }
            }
            else if (_lastCommit is { IsChinese: true } lc
                && lc.Sid == sid
                && ts - lc.Ts <= SelectionWindowMs
                && lc.Text.Length > 0
                && _bsRunCount <= lc.Text.Length)
            {
                _deletedByPos.Clear();
                _pendingCorrection = null;
                _lastTypableKey = null;
                _recentKeyCorrection = null;
                _wordHadTypoInCurrentRun = false;
                int delCount = Math.Min(_bsRunCount, lc.Text.Length);
                string deletedFrag = lc.Text[^delCount..];
                _pendingCharReplace = (lc.Text, deletedFrag, delCount, ts, sid);
                _hudInsight = new LiveHudInsight(
                    Ts: ts,
                    Kind: HudVerdictKind.SelectionError,
                    RecognizedText: $"「{TruncatePreview(lc.Text, 12)}」",
                    ErrorTarget: deletedFrag,
                    VerdictBadge: "选字重打",
                    DetailText: $"删改「{deletedFrag}」· 选字重打",
                    IsComposing: false,
                    RedactedDetailText: $"上屏后退格 {delCount} 字 · 选字重打");
            }
            else
            {
                _deletedByPos.Clear();
                _pendingCorrection = null;
                _lastTypableKey = null;
                _pendingCharReplace = null;
                _wordHadTypoInCurrentRun = false;
                _hudInsight = new LiveHudInsight(
                    Ts: ts,
                    Kind: HudVerdictKind.Rewording,
                    RecognizedText: BuildRecognizedPreview(ts, sid),
                    ErrorTarget: null,
                    VerdictBadge: "已过滤",
                    DetailText: _bsRunCount > 1
                        ? $"连删 {_bsRunCount} 字 · 改前文"
                        : "删改前文 · 已过滤",
                    IsComposing: false,
                    RedactedDetailText: _bsRunCount > 1
                        ? $"连删 {_bsRunCount} 字 · 改前文"
                        : "删改前文 · 已过滤");
            }

            return;
        }

        if (TryTypableChar(vk, mods, out char typedChar, out string displayKey))
        {
            if (_closedWordPendingCommit)
            {
                // 用户在空格之后敲了新词的首键，上一词已彻底结束
                _recentKeyCorrection = null;
                _closedWordPendingCommit = false;
                _wordHadTypoInCurrentRun = false;
                _deletedByPos.Clear();
            }

            int bsRunLenBeforeKey = _bsRunCount;
            _bsRunCount = 0;
            int keyIdx = _wordChars.Length;

            if (_deletedByPos.Remove(keyIdx, out var deletedSlot)
                && ts - deletedSlot.BsTs <= CorrectionWindowMs
                && !_pendingBsLongPause)
            {
                if (!string.Equals(deletedSlot.DeletedDisplay, displayKey, StringComparison.Ordinal))
                {
                    _lastCorrectionText = $"误 {deletedSlot.DeletedDisplay} → {displayKey}";
                    _lastCorrectionCompact = $"误 {deletedSlot.DeletedDisplay}→{displayKey}";
                    _lastCorrectionTs = ts;
                    PushFeed(new LiveFeedItem(
                        Ts: ts,
                        Exe: exe,
                        Kind: "correction",
                        Text: null,
                        Keys: 1,
                        WrongKey: deletedSlot.DeletedDisplay,
                        RightKey: displayKey));

                    AppendWordChar(typedChar);
                    bool adjacent = KeyCatalog.AreAdjacent(deletedSlot.DeletedChar, typedChar);
                    string badge = bsRunLenBeforeKey > 1 || deletedSlot.RunLen > 1
                        ? "回删纠错"
                        : (adjacent ? "相邻手滑" : "错键纠错");
                    _recentKeyCorrection = (
                        deletedSlot.DeletedChar,
                        deletedSlot.DeletedDisplay,
                        typedChar,
                        displayKey,
                        adjacent,
                        ts,
                        sid,
                        keyIdx,
                        _wordChars.Length);
                    _wordHadTypoInCurrentRun = true;

                    _hudInsight = new LiveHudInsight(
                        Ts: ts,
                        Kind: HudVerdictKind.KeyTypo,
                        RecognizedText: TruncatePreview(_wordChars.ToString(), 14),
                        ErrorTarget: $"{deletedSlot.DeletedDisplay}→{displayKey}",
                        VerdictBadge: badge,
                        DetailText: $"误按 {deletedSlot.DeletedDisplay}→{displayKey} · 弱键",
                        IsComposing: false,
                        RedactedDetailText: $"误按 {deletedSlot.DeletedDisplay}→{displayKey} · {badge}");
                }
                else
                {
                    AppendWordChar(typedChar);
                    if (_wordHadTypoInCurrentRun
                        && _recentKeyCorrection is { } rc
                        && rc.Sid == sid)
                    {
                        string liveWord = _wordChars.ToString();
                        _recentKeyCorrection = rc with { WordLenAtFix = liveWord.Length };
                        string badge = _hudInsight?.VerdictBadge ?? (rc.IsAdjacent ? "相邻手滑" : "错键纠错");
                        _hudInsight = new LiveHudInsight(
                            Ts: ts,
                            Kind: HudVerdictKind.KeyTypo,
                            RecognizedText: TruncatePreview(liveWord, 14),
                            ErrorTarget: $"{rc.DeletedDisplay}→{rc.RightDisplay}",
                            VerdictBadge: badge,
                            DetailText: $"错词「{TruncatePreview(CleanTypoWordToken(liveWord, rc.RightChar), 10)}」{rc.DeletedDisplay}→{rc.RightDisplay}",
                            IsComposing: false,
                            RedactedDetailText: $"误按 {rc.DeletedDisplay}→{rc.RightDisplay} · {badge}");
                    }
                    else if (_deletedByPos.Count == 0)
                    {
                        _hudInsight = new LiveHudInsight(
                            Ts: ts,
                            Kind: HudVerdictKind.Rewording,
                            RecognizedText: TruncatePreview(_wordChars.ToString(), 14),
                            ErrorTarget: null,
                            VerdictBadge: "已过滤",
                            DetailText: $"重按 {displayKey} · 非错键",
                            IsComposing: false,
                            RedactedDetailText: $"重按 {displayKey} · 已过滤");
                    }
                }
            }
            else
            {
                AppendWordChar(typedChar);
                if (_wordHadTypoInCurrentRun
                    && _recentKeyCorrection is { } rc
                    && rc.Sid == sid
                    && ts - rc.Ts <= PendingCorrectionCommitWindowMs)
                {
                    string liveWord = _wordChars.ToString();
                    _recentKeyCorrection = rc with { WordLenAtFix = liveWord.Length };
                    string badge = _hudInsight?.VerdictBadge ?? (rc.IsAdjacent ? "相邻手滑" : "错键纠错");
                    _hudInsight = new LiveHudInsight(
                        Ts: ts,
                        Kind: HudVerdictKind.KeyTypo,
                        RecognizedText: TruncatePreview(liveWord, 14),
                        ErrorTarget: $"{rc.DeletedDisplay}→{rc.RightDisplay}",
                        VerdictBadge: badge,
                        DetailText: $"错词「{TruncatePreview(CleanTypoWordToken(liveWord, rc.RightChar), 10)}」{rc.DeletedDisplay}→{rc.RightDisplay}",
                        IsComposing: false,
                        RedactedDetailText: $"误按 {rc.DeletedDisplay}→{rc.RightDisplay} · {badge}");
                }
            }

            _pendingCorrection = null;
            _pendingBsLongPause = false;
            _lastTypableKey = (typedChar, displayKey, ts, sid);
            _lastTypingKeyTs = ts;
            return;
        }

        // 空格 / 回车 / 导航等功能键结束当前输入词
        if ((vk == 32 || vk == 13) && _wordChars.Length > 0)
        {
            if (_recentKeyCorrection is { } rc && rc.Sid == sid && ts - rc.Ts <= PendingCorrectionCommitWindowMs)
            {
                string closedWord = _wordChars.ToString();
                _recentKeyCorrection = rc with { WordLenAtFix = closedWord.Length };
                _closedWordPendingCommit = true;
                string badge = _hudInsight?.VerdictBadge ?? (rc.IsAdjacent ? "相邻手滑" : "错键纠错");
                _hudInsight = new LiveHudInsight(
                    Ts: ts,
                    Kind: HudVerdictKind.KeyTypo,
                    RecognizedText: TruncatePreview(closedWord, 14),
                    ErrorTarget: $"{rc.DeletedDisplay}→{rc.RightDisplay}",
                    VerdictBadge: badge,
                    DetailText: $"错词「{TruncatePreview(CleanTypoWordToken(closedWord, rc.RightChar), 10)}」{rc.DeletedDisplay}→{rc.RightDisplay}",
                    IsComposing: false,
                    RedactedDetailText: $"误按 {rc.DeletedDisplay}→{rc.RightDisplay} · {badge}");
            }
        }
        else if (KeyCatalog.Role(vk) == KeyRole.Navigate)
        {
            _pendingCharReplace = null;
            _recentKeyCorrection = null;
            _closedWordPendingCommit = false;
        }

        _wordChars.Clear();
        _deletedByPos.Clear();
        _wordHadTypoInCurrentRun = false;
        _lastTypableKey = null;
        _pendingCorrection = null;
        _bsRunCount = 0;
        _pendingBsLongPause = false;
    }

    private void UpdateHudInsightOnCommit(string clean, int keys, long ts, string sid)
    {
        bool isChinese = Attributor.IsChinese(clean);
        string stitchedClean = clean;
        bool wasStitched = false;
        if (!isChinese
            && _lastCommit is { IsChinese: false } prevCommit
            && string.Equals(prevCommit.Sid, sid, StringComparison.Ordinal)
            && ts - prevCommit.Ts <= HudInsightFreshMs
            && prevCommit.Text.Length > 0
            && !char.IsWhiteSpace(prevCommit.Text[^1])
            && clean.Length > 0
            && !char.IsWhiteSpace(clean[0]))
        {
            stitchedClean = prevCommit.Text + clean;
            wasStitched = true;
        }

        string previewSource = wasStitched
            ? (stitchedClean.Length > 14 ? ExtractLastToken(stitchedClean, stitchedClean) : stitchedClean)
            : clean;
        string preview = TruncatePreview(previewSource, 14);
        string displayRec = isChinese ? $"「{preview}」" : preview;

        if (_pendingCharReplace is { } rep
            && rep.Sid == sid
            && ts - rep.Ts <= PendingCorrectionCommitWindowMs
            && isChinese)
        {
            string replacementPreview = TruncatePreview(clean, 6);
            _hudInsight = new LiveHudInsight(
                Ts: ts,
                Kind: HudVerdictKind.SelectionError,
                RecognizedText: displayRec,
                ErrorTarget: $"{rep.DeletedFragment}→{replacementPreview}",
                VerdictBadge: "选字错",
                DetailText: $"改字「{rep.DeletedFragment}」→「{replacementPreview}」",
                IsComposing: false,
                RedactedDetailText: "选字替换 · 不计错键");
            _pendingCharReplace = null;
            _recentKeyCorrection = null;
            _closedWordPendingCommit = false;
        }
        else if (_recentKeyCorrection is { } rc
            && rc.Sid == sid
            && ts - rc.Ts <= PendingCorrectionCommitWindowMs)
        {
            if (isChinese)
            {
                char? wrongHanzi = TryLocateMistypedHanzi(clean, rc.RightChar, rc.KeyIndexInWord, rc.WordLenAtFix);
                string badge = rc.IsAdjacent ? "相邻手滑" : "拼音错键";
                string detail = wrongHanzi is char hz
                    ? $"错字「{hz}」{rc.DeletedDisplay}→{rc.RightDisplay}"
                    : $"误按 {rc.DeletedDisplay}→{rc.RightDisplay}（{TruncatePreview(preview, 6)}）";
                string target = wrongHanzi is char h ? h.ToString() : preview;

                _hudInsight = new LiveHudInsight(
                    Ts: ts,
                    Kind: HudVerdictKind.KeyTypo,
                    RecognizedText: displayRec,
                    ErrorTarget: target,
                    VerdictBadge: badge,
                    DetailText: detail,
                    IsComposing: false,
                    RedactedDetailText: $"误按 {rc.DeletedDisplay}→{rc.RightDisplay} · {badge}");
                _recentKeyCorrection = null;
                _closedWordPendingCommit = false;
            }
            else
            {
                string wordToken = _wordChars.Length > 0
                    ? _wordChars.ToString()
                    : ExtractLastToken(stitchedClean, preview);
                string typoWord = CleanTypoWordToken(wordToken, rc.RightChar);
                string badge = _hudInsight?.VerdictBadge ?? (rc.IsAdjacent ? "相邻手滑" : "手滑误触");
                _hudInsight = new LiveHudInsight(
                    Ts: ts,
                    Kind: HudVerdictKind.KeyTypo,
                    RecognizedText: TruncatePreview(wordToken, 14),
                    ErrorTarget: typoWord,
                    VerdictBadge: badge,
                    DetailText: $"错词「{TruncatePreview(typoWord, 10)}」{rc.DeletedDisplay}→{rc.RightDisplay}",
                    IsComposing: false,
                    RedactedDetailText: $"误按 {rc.DeletedDisplay}→{rc.RightDisplay} · {badge}");

                // 词还没打完（尚未按空格/换行）时不提前消掉错词关联，后面继续补字母可拼全整词
                if (_wordChars.Length == 0 || _closedWordPendingCommit)
                {
                    _recentKeyCorrection = null;
                    _closedWordPendingCommit = false;
                }
            }
        }
        else if (!isChinese
            && _wordHadTypoInCurrentRun
            && _hudInsight is { Kind: HudVerdictKind.KeyTypo } activeTypo
            && ts - activeTypo.Ts <= PendingCorrectionCommitWindowMs)
        {
            // 中段 ASCII 上屏不降级成"流畅上屏"，保留当前错词诊断
        }
        else
        {
            _hudInsight = new LiveHudInsight(
                Ts: ts,
                Kind: HudVerdictKind.CommitClean,
                RecognizedText: displayRec,
                ErrorTarget: null,
                VerdictBadge: "流畅上屏",
                DetailText: $"流畅上屏 · {keys} 键",
                IsComposing: false,
                RedactedDetailText: $"流畅上屏 · {keys} 键");
        }

        _lastCommit = (stitchedClean, isChinese, ts, sid);
        if (isChinese)
        {
            _wordChars.Clear();
            _deletedByPos.Clear();
            _wordHadTypoInCurrentRun = false;
            _closedWordPendingCommit = false;
        }

        _pendingCharReplace = null;
    }

    private string? BuildRecognizedPreview(long nowTs, string sid)
    {
        if (_wordChars.Length > 0 && string.Equals(_wordSid, sid, StringComparison.Ordinal))
        {
            return TruncatePreview(_wordChars.ToString(), 14);
        }

        if (_lastCompText is { Length: > 0 } comp
            && string.Equals(_lastCompSid, sid, StringComparison.Ordinal)
            && _lastCompTs is long cts
            && nowTs - cts <= PendingCorrectionCommitWindowMs)
        {
            return TruncatePreview(comp, 14);
        }

        if (_lastCommit is { } lc
            && string.Equals(lc.Sid, sid, StringComparison.Ordinal)
            && nowTs - lc.Ts <= HudInsightFreshMs)
        {
            string preview = TruncatePreview(lc.Text, 12);
            return lc.IsChinese ? $"「{preview}」" : preview;
        }

        return null;
    }

    private void AppendWordChar(char c)
    {
        if (_wordChars.Length >= MaxWordBufferChars)
        {
            _wordChars.Remove(0, 1);
        }

        _wordChars.Append(c);
    }

    private static bool TryTypableChar(int vk, int mods, out char typedChar, out string display)
    {
        bool shift = (mods & 1) != 0;
        KeyRole role = KeyCatalog.Role(vk);
        if (role is KeyRole.Letter or KeyRole.Digit or KeyRole.Symbol
            && KeyCatalog.Char(vk, shift) is char ch)
        {
            typedChar = ch;
            display = FormatCharDisplay(ch);
            return true;
        }

        typedChar = default;
        display = string.Empty;
        return false;
    }

    private static string FormatCharDisplay(char ch) =>
        ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z'
            ? char.ToUpperInvariant(ch).ToString()
            : ch.ToString();

    private static string CleanTypoWordToken(string token, char? preserveRightChar = null)
    {
        if (string.IsNullOrEmpty(token))
        {
            return token;
        }

        int end = token.Length;
        while (end > 0)
        {
            char c = token[end - 1];
            if (c == preserveRightChar || (!char.IsPunctuation(c) && !char.IsSymbol(c)))
            {
                break;
            }

            end--;
        }

        return end > 0 ? token[..end] : token;
    }

    private static string ExtractLastToken(string text, string fallback)
    {
        string[] parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 0 ? parts[^1] : fallback;
    }

    private static string TruncatePreview(string text, int maxLen)
    {
        string singleLine = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (singleLine.Length <= maxLen)
        {
            return singleLine;
        }

        return singleLine[..maxLen] + "…";
    }

    internal static char? TryLocateMistypedHanzi(
        string committedText,
        char rightChar,
        int keyIndexInWord,
        int wordLenAtFix)
    {
        if (string.IsNullOrEmpty(committedText))
        {
            return null;
        }

        List<char> hanzi = [];
        foreach (char c in committedText)
        {
            if (Attributor.IsChineseChar(c) && !IsChinesePunctuation(c))
            {
                hanzi.Add(c);
            }
        }

        if (hanzi.Count == 0)
        {
            return null;
        }

        if (hanzi.Count == 1)
        {
            return hanzi[0];
        }

        char target = char.ToLowerInvariant(rightChar);
        Dictionary<char, List<(string Syllable, string Code)>> lookup = HanziByChar.Value;
        List<int> matchedIndices = [];

        for (int i = 0; i < hanzi.Count; i++)
        {
            if (!lookup.TryGetValue(hanzi[i], out List<(string Syllable, string Code)>? entries))
            {
                continue;
            }

            if (entries.Any(e => e.Code.Contains(target) || e.Syllable.Contains(target)))
            {
                matchedIndices.Add(i);
            }
        }

        if (matchedIndices.Count == 0)
        {
            return null;
        }

        if (matchedIndices.Count == 1)
        {
            return hanzi[matchedIndices[0]];
        }

        double keyRatio = wordLenAtFix > 1
            ? Math.Clamp((double)keyIndexInWord / (wordLenAtFix - 1), 0.0, 1.0)
            : 1.0;

        int bestIdx = matchedIndices[0];
        double bestDist = double.MaxValue;
        foreach (int charIdx in matchedIndices)
        {
            double charRatio = (double)charIdx / (hanzi.Count - 1);
            double dist = Math.Abs(charRatio - keyRatio);
            if (dist < bestDist)
            {
                bestDist = dist;
                bestIdx = charIdx;
            }
        }

        return hanzi[bestIdx];
    }

    private static bool IsChinesePunctuation(char c) =>
        c is >= '\u3000' and <= '\u303f' or >= '\uff00' and <= '\uffef';

    private static Dictionary<char, List<(string Syllable, string Code)>> BuildHanziLookup()
    {
        Dictionary<char, List<(string Syllable, string Code)>> map = [];
        foreach (HanziEntry entry in HanziTable.All)
        {
            if (!map.TryGetValue(entry.Char, out List<(string Syllable, string Code)>? list))
            {
                list = [];
                map[entry.Char] = list;
            }

            list.Add((entry.Syllable, entry.Code));
        }

        return map;
    }

    private void PushFeed(LiveFeedItem item)
    {
        _feed.AddFirst(item);
        while (_feed.Count > MaxFeedItems)
        {
            _feed.RemoveLast();
        }
    }

    private bool IsImeCandidatePagingKey(int vk, int mods, long effectiveTs, string sid)
    {
        // Shift 组合键（如 _ + < > { } ! @ #）不是候选词操作键
        if ((mods & 0b0001) != 0)
        {
            return false;
        }

        bool isPagingOrDigit = vk is VkOemMinus or VkOemPlus or (>= 49 and <= 57);
        bool isCompOnlyPaging = vk is VkOemComma or VkOemPeriod or VkOemOpenBrackets or VkOemCloseBrackets;
        if (!isPagingOrDigit && !isCompOnlyPaging)
        {
            return false;
        }

        // 1) 正在中文组字窗口内（有近期 comp）：-/= 翻页、1-9 选词、,/. 翻页、[/] 以词定字均不计入打字速度
        if (_lastCompTs is long compTs && _lastCompSid == sid && effectiveTs - compTs <= ImePagingWindowMs)
        {
            return true;
        }

        // ,/. 和 [/] 仅在明确 comp 组字窗口内排除，避免误伤正常中文标点与括号输入
        if (isCompOnlyPaging)
        {
            return false;
        }

        // 2) 当前处于中文输入上下文（刚输入完拼音字母或刚上屏中文，在选词/翻页）
        bool hasChineseContext = IsChineseIme(_currentIme)
            || (_lastCommit is { IsChinese: true } lc && lc.Sid == sid && effectiveTs - lc.Ts <= 15_000);
        if (hasChineseContext &&
            _wordSid == sid &&
            _wordChars.Length > 0 &&
            _lastTypingKeyTs is long lastTypingTs &&
            effectiveTs - lastTypingTs <= ImePagingWindowMs)
        {
            return true;
        }

        return false;
    }

    private static bool IsChineseIme(string? ime)
    {
        if (string.IsNullOrWhiteSpace(ime))
        {
            return false;
        }

        return ime.Contains("zh", StringComparison.OrdinalIgnoreCase)
            || ime.Contains("chinese", StringComparison.OrdinalIgnoreCase)
            || ime.Contains("pinyin", StringComparison.OrdinalIgnoreCase)
            || ime.Contains("sogou", StringComparison.OrdinalIgnoreCase)
            || ime.Contains("rime", StringComparison.OrdinalIgnoreCase)
            || ime.Contains("wubi", StringComparison.OrdinalIgnoreCase)
            || ime.Contains("微软拼音", StringComparison.OrdinalIgnoreCase)
            || ime.Contains("中文", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSpeedKey(int vk) =>
        KeyCatalog.Role(vk) is KeyRole.Letter or KeyRole.Digit or KeyRole.Symbol or KeyRole.Space;

    private void PruneWindow(long now)
    {
        long cutoff = now - ActiveWindowMs;
        while (_windowTimestamps.Count > 0 && _windowTimestamps[0] < cutoff)
        {
            _windowTimestamps.RemoveAt(0);
        }
    }

    private int ComputeLiveWpm(long now)
    {
        if (_windowTimestamps.Count < 2)
        {
            return 0;
        }

        long lastTs = _windowTimestamps[^1];
        if (now - lastTs > IdleZeroWpmMs)
        {
            return 0;
        }

        long activeMs = 0;
        int intervals = 0;
        for (int i = 1; i < _windowTimestamps.Count; i++)
        {
            long dt = _windowTimestamps[i] - _windowTimestamps[i - 1];
            if (dt > 0 && dt <= MaxStepGapMs)
            {
                activeMs += dt;
                intervals++;
            }
        }

        if (intervals < 2 || activeMs <= 0)
        {
            return 0;
        }

        double raw = intervals * 12000.0 / activeMs;
        return (int)Math.Clamp(Math.Round(raw), 0, 300);
    }

    private void RollDayIfNeeded(DateOnly day)
    {
        if (day == _currentDay)
        {
            return;
        }

        _currentDay = day;
        _seededTodayBase = 0;
        _liveKeyTimestamps.Clear();
        _liveKeyDeltas.Clear();
    }

    private void RecordHeatmapFrequencyOnlyKey(long ts, int vk)
    {
        if (KeyHeatmapService.IsNumpadVk(vk))
        {
            return;
        }

        int normVk = KeyHeatmapService.NormalizeVk(vk);
        _lastPressedVk = normVk;
        _lastPressedTs = ts;
        _hmBsRun = 0;
        _hmDeletedVk = 0;
        _hmPrevTypable = false;
        _liveKeyDeltas.Add((ts, normVk, false));
    }

    private void RecordHeatmapLiveKey(long ts, int vk, string sid)
    {
        if (KeyHeatmapService.IsNumpadVk(vk))
        {
            return;
        }

        int normVk = KeyHeatmapService.NormalizeVk(vk);
        _lastPressedVk = normVk;
        _lastPressedTs = ts;

        bool sameSession = sid.Length > 0 && sid == _hmPrevSid && _hmPrevTs > 0;
        long deltaMs = sameSession ? ts - _hmPrevTs : -1;
        if (!sameSession)
        {
            _hmBsRun = 0;
            _hmDeletedVk = 0;
            _hmPrevTypable = false;
        }

        if (normVk == VkBackspace)
        {
            if (sameSession && _hmPrevTypable && deltaMs is > 0 and <= 4_000)
            {
                _hmBsRun++;
                if (_hmBsRun == 1)
                {
                    _hmDeletedVk = _hmPrevVk;
                    _hmBsTs = ts;
                }
            }
            else
            {
                _hmBsRun = 0;
                _hmDeletedVk = 0;
            }

            _liveKeyDeltas.Add((ts, normVk, false));
            _hmPrevSid = sid;
            _hmPrevTs = ts;
            _hmPrevVk = normVk;
            _hmPrevTypable = false;
            return;
        }

        KeyRole role = KeyCatalog.Role(normVk);
        bool isTypable = role is KeyRole.Letter or KeyRole.Digit or KeyRole.Symbol;
        bool isMiss = isTypable
            && _hmBsRun == 1
            && _hmDeletedVk != 0
            && _hmDeletedVk != normVk
            && (ts - _hmBsTs) is > 0 and <= 4_000;

        _liveKeyDeltas.Add((ts, normVk, isMiss));

        _hmBsRun = 0;
        _hmDeletedVk = 0;
        _hmPrevSid = sid;
        _hmPrevTs = ts;
        _hmPrevVk = normVk;
        _hmPrevTypable = isTypable;
    }
}

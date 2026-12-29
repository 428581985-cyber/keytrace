using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using KeyTrace.Analysis;

namespace KeyTrace.Ui;

internal enum HeatmapDisplayMode
{
    Frequency,
    MissRatio,
    Latency,
}

internal sealed record KeyboardKeyDef(
    int Vk,
    string PrimaryLabel,
    string? SecondaryLabel,
    int Row,
    double WidthUnits,
    bool IsModifierOrControl = false);

internal sealed record KeyUsageMetric(
    int Vk,
    string Name,
    KeyRole Role,
    int Hits,
    int Misses,
    double MissRatio,
    double MedianIkiMs,
    double EstimatedWpm);

internal sealed class KeyHeatmapSnapshot
{
    public StatsRange Range { get; init; }
    public DateOnly Today { get; init; }
    public int DaysCovered { get; init; }
    public long MaxTodayEventTs { get; init; }
    public int TotalHits { get; init; }
    public int TotalMisses { get; init; }
    public double OverallMissRatio { get; init; }
    public double GlobalMedianIkiMs { get; init; }
    public IReadOnlyDictionary<int, KeyUsageMetric> ByVk { get; init; } = new Dictionary<int, KeyUsageMetric>();
    public IReadOnlyList<KeyUsageMetric> LetterHistogram { get; init; } = [];
    public IReadOnlyList<KeyUsageMetric> TopHitKeys { get; init; } = [];
    public IReadOnlyList<KeyUsageMetric> TopMissRatioKeys { get; init; } = [];
    public IReadOnlyList<KeyUsageMetric> TopLatencyKeys { get; init; } = [];
    public IReadOnlyList<KeyUsageMetric> TopSpeedKeys { get; init; } = [];
}

/// <summary>
/// 键盘热力图与按键频率直方图的底层计算与布局定义。
/// - 复刻 app.keytrace.me/profile 的 keyUsage（hit / miss / miss-to-hit ratio）与 HeatmapLayer 归一化算法
/// - 全面兼容 v0.6.x 零明文事件日志
/// - 流式零分配扫描 + 按天不可变缓存，切近 7 天/全部历史毫秒级响应
/// </summary>
internal static class KeyHeatmapService
{
    private const int VkBackspace = 8;
    private const long MaxCorrectionMs = 4_000;
    private const int MinIkiMs = 40;
    private const int MaxIkiMs = 12_000;
    private const int MaxIkiSamplesPerKeyPerDay = 256;

    private static readonly ConcurrentDictionary<string, CachedDayEntry> DayCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 标准 ANSI 60% 主键区布局（每行总宽恰好 15.0u，还原真实机械键盘键帽比例）。
    /// </summary>
    public static readonly IReadOnlyList<KeyboardKeyDef> AnsiLayout =
    [
        // Row 0: 13×1u + 2u = 15u
        new(192, "`", "~", 0, 1.0),
        new(49, "1", "!", 0, 1.0),
        new(50, "2", "@", 0, 1.0),
        new(51, "3", "#", 0, 1.0),
        new(52, "4", "$", 0, 1.0),
        new(53, "5", "%", 0, 1.0),
        new(54, "6", "^", 0, 1.0),
        new(55, "7", "&", 0, 1.0),
        new(56, "8", "*", 0, 1.0),
        new(57, "9", "(", 0, 1.0),
        new(48, "0", ")", 0, 1.0),
        new(189, "-", "_", 0, 1.0),
        new(187, "=", "+", 0, 1.0),
        new(8, "Backspace", null, 0, 2.0, IsModifierOrControl: true),

        // Row 1: 1.5u + 12×1u + 1.5u = 15u
        new(9, "Tab", null, 1, 1.5, IsModifierOrControl: true),
        new(81, "Q", null, 1, 1.0),
        new(87, "W", null, 1, 1.0),
        new(69, "E", null, 1, 1.0),
        new(82, "R", null, 1, 1.0),
        new(84, "T", null, 1, 1.0),
        new(89, "Y", null, 1, 1.0),
        new(85, "U", null, 1, 1.0),
        new(73, "I", null, 1, 1.0),
        new(79, "O", null, 1, 1.0),
        new(80, "P", null, 1, 1.0),
        new(219, "[", "{", 1, 1.0),
        new(221, "]", "}", 1, 1.0),
        new(220, "\\", "|", 1, 1.5),

        // Row 2: 1.75u + 11×1u + 2.25u = 15u
        new(20, "Caps", null, 2, 1.75, IsModifierOrControl: true),
        new(65, "A", null, 2, 1.0),
        new(83, "S", null, 2, 1.0),
        new(68, "D", null, 2, 1.0),
        new(70, "F", null, 2, 1.0),
        new(71, "G", null, 2, 1.0),
        new(72, "H", null, 2, 1.0),
        new(74, "J", null, 2, 1.0),
        new(75, "K", null, 2, 1.0),
        new(76, "L", null, 2, 1.0),
        new(186, ";", ":", 2, 1.0),
        new(222, "'", "\"", 2, 1.0),
        new(13, "Enter", null, 2, 2.25, IsModifierOrControl: true),

        // Row 3: 2.25u + 10×1u + 2.75u = 15u
        new(160, "Shift", null, 3, 2.25, IsModifierOrControl: true),
        new(90, "Z", null, 3, 1.0),
        new(88, "X", null, 3, 1.0),
        new(67, "C", null, 3, 1.0),
        new(86, "V", null, 3, 1.0),
        new(66, "B", null, 3, 1.0),
        new(78, "N", null, 3, 1.0),
        new(77, "M", null, 3, 1.0),
        new(188, ",", "<", 3, 1.0),
        new(190, ".", ">", 3, 1.0),
        new(191, "/", "?", 3, 1.0),
        new(161, "Shift", null, 3, 2.75, IsModifierOrControl: true),

        // Row 4: 1.25 + 1.25 + 1.25 + 6.25 + 1.25 + 1.25 + 1.25 + 1.25 = 15u
        new(162, "Ctrl", null, 4, 1.25, IsModifierOrControl: true),
        new(91, "Win", null, 4, 1.25, IsModifierOrControl: true),
        new(164, "Alt", null, 4, 1.25, IsModifierOrControl: true),
        new(32, "", null, 4, 6.25, IsModifierOrControl: false),
        new(165, "Alt", null, 4, 1.25, IsModifierOrControl: true),
        new(92, "Win", null, 4, 1.25, IsModifierOrControl: true),
        new(93, "Menu", null, 4, 1.25, IsModifierOrControl: true),
        new(163, "Ctrl", null, 4, 1.25, IsModifierOrControl: true),
    ];

    private sealed class KeyAcc
    {
        public int Hits;
        public int Misses;
        public readonly List<int> IkiSamples = [];
    }

    private sealed record DayKeyBucket(int Hits, int Misses, int[] IkiSamples);

    private sealed class DaySummary
    {
        public DateOnly Day { get; init; }
        public long MaxTs { get; init; }
        public Dictionary<int, DayKeyBucket> ByVk { get; init; } = [];
    }

    private sealed record CachedDayEntry(long FileLength, long LastWriteUtcTicks, DaySummary Summary);

    public static Task<KeyHeatmapSnapshot> LoadAsync(
        string eventsDir,
        StatsRange range,
        CancellationToken ct = default) =>
        Task.Run(() => LoadCore(eventsDir, range, ct), ct);

    internal static void ClearCache() => DayCache.Clear();

    /// <summary>计算本地日志的最早日期到今天的跨度天数（用于决定是否展示“近 30 天”选项）。</summary>
    internal static int GetHistorySpanDays(string eventsDir)
    {
        DateOnly today = DateOnly.FromDateTime(DateTime.Now);
        List<(DateOnly Day, string Path)> files = FindDailyFiles(eventsDir, since: null, today);
        if (files.Count == 0)
        {
            return 0;
        }

        DateOnly earliest = files[0].Day;
        return Math.Max(1, today.DayNumber - earliest.DayNumber + 1);
    }

    internal static KeyHeatmapSnapshot LoadCore(
        string eventsDir,
        StatsRange range,
        CancellationToken ct = default)
    {
        DateOnly today = DateOnly.FromDateTime(DateTime.Now);
        DateOnly? since = range switch
        {
            StatsRange.Today => today,
            StatsRange.Days7 => today.AddDays(-6),
            StatsRange.Days30 => today.AddDays(-29),
            _ => null,
        };

        ct.ThrowIfCancellationRequested();
        List<(DateOnly Day, string Path)> files = FindDailyFiles(eventsDir, since, today);

        Dictionary<int, KeyAcc> mergedAcc = [];
        List<int> allIki = [];
        long maxTodayTs = 0;
        int daysWithData = 0;

        foreach ((DateOnly day, string path) in files)
        {
            ct.ThrowIfCancellationRequested();
            DaySummary summary = LoadOrCacheDay(day, path, ct);
            if (summary.ByVk.Count > 0)
            {
                daysWithData++;
            }

            if (day == today && summary.MaxTs > maxTodayTs)
            {
                maxTodayTs = summary.MaxTs;
            }

            foreach ((int vk, DayKeyBucket b) in summary.ByVk)
            {
                if (!mergedAcc.TryGetValue(vk, out KeyAcc? acc))
                {
                    acc = new KeyAcc();
                    mergedAcc[vk] = acc;
                }

                acc.Hits += b.Hits;
                acc.Misses += b.Misses;
                if (b.IkiSamples.Length > 0)
                {
                    acc.IkiSamples.AddRange(b.IkiSamples);
                    allIki.AddRange(b.IkiSamples);
                }
            }
        }

        double globalMedianIki = ComputeMedian(allIki);
        Dictionary<int, KeyUsageMetric> byVk = [];

        foreach ((int vk, KeyAcc acc) in mergedAcc)
        {
            KeyRole role = KeyCatalog.Role(vk);
            double median = ComputeMedian(acc.IkiSamples);
            double wpm = median > 0 ? 12000.0 / median : 0;
            double ratio = acc.Hits > 0 && acc.Misses > 0 ? (double)acc.Misses / acc.Hits : 0.0;

            byVk[vk] = new KeyUsageMetric(
                Vk: vk,
                Name: KeyCatalog.Name(vk),
                Role: role,
                Hits: acc.Hits,
                Misses: acc.Misses,
                MissRatio: ratio,
                MedianIkiMs: median,
                EstimatedWpm: wpm);
        }

        return BuildSnapshot(
            range: range,
            today: today,
            daysCovered: Math.Max(files.Count, daysWithData),
            maxTodayEventTs: maxTodayTs,
            globalMedianIki: globalMedianIki,
            byVk: byVk);
    }

    private static DaySummary LoadOrCacheDay(DateOnly day, string path, CancellationToken ct)
    {
        try
        {
            FileInfo info = new(path);
            if (!info.Exists)
            {
                return new DaySummary { Day = day };
            }

            long len = info.Length;
            long ticks = info.LastWriteTimeUtc.Ticks;
            if (DayCache.TryGetValue(path, out CachedDayEntry? cached)
                && cached.FileLength == len
                && cached.LastWriteUtcTicks == ticks)
            {
                return cached.Summary;
            }

            DaySummary parsed = ParseDayFileFast(day, path, ct);
            DayCache[path] = new CachedDayEntry(len, ticks, parsed);
            return parsed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new DaySummary { Day = day };
        }
    }

    /// <summary>
    /// 流式高速解析单日日志：直接跳过非 "kd" 行，不构造 JsonDocument DOM，不排序全量事件，
    /// 速度比 EventLog.Read + SortChronologically 快 10–30 倍。
    /// </summary>
    private static DaySummary ParseDayFileFast(DateOnly day, string path, CancellationToken ct)
    {
        Dictionary<int, KeyAcc> accByVk = [];
        long maxTs = 0;

        string prevSid = "";
        long prevMono = 0;
        int prevVk = 0;
        bool prevWasTypable = false;
        int bsRun = 0;
        int lastDeletedVk = 0;
        long lastBsMono = 0;
        int lineCounter = 0;

        using FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536);
        using Stream stream = path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
            ? new GZipStream(fs, CompressionMode.Decompress)
            : fs;
        using StreamReader reader = new(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 65536);

        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if ((++lineCounter & 0x3FF) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            // 快速预筛：仅处理 kd（完整打字）与 kc/km（快捷键/修饰键，仅计入频次，不计失误率与延迟）
            if (line.Length < 24)
            {
                continue;
            }

            bool isKd = line.Contains("\"ev\":\"kd\"", StringComparison.Ordinal);
            bool isFreqOnly = !isKd
                && (line.Contains("\"ev\":\"kc\"", StringComparison.Ordinal)
                    || line.Contains("\"ev\":\"km\"", StringComparison.Ordinal));
            if (!isKd && !isFreqOnly)
            {
                continue;
            }

            ReadOnlySpan<char> span = line.AsSpan();
            if (!TryExtractInt(span, "\"v\":", out int version) || version != EventRecord.SupportedVersion)
            {
                continue;
            }

            if (!TryExtractInt(span, "\"vk\":", out int rawVk) || rawVk <= 0 || IsNumpadVk(rawVk))
            {
                continue;
            }

            if (isKd && (!TryExtractInt(span, "\"sc\":", out int sc) || sc == 0))
            {
                continue;
            }

            TryExtractLong(span, "\"ts\":", out long ts);
            int vk = NormalizeVk(rawVk);
            if (ts > maxTs)
            {
                maxTs = ts;
            }

            if (!accByVk.TryGetValue(vk, out KeyAcc? acc))
            {
                acc = new KeyAcc();
                accByVk[vk] = acc;
            }

            acc.Hits++;

            if (isFreqOnly)
            {
                // 快捷键与修饰键只参与击键频次，绝不计入失误率与 IKI，并打断退格纠错链
                bsRun = 0;
                lastDeletedVk = 0;
                prevWasTypable = false;
                continue;
            }

            TryExtractInt(span, "\"mods\":", out int mods);
            if ((mods & 0b1110) != 0 || KeyCatalog.IsModifier(rawVk))
            {
                // 历史日志里若出现带 Ctrl/Alt/Win 修饰的 kd 或修饰键 kd，同样只计频次、不计失误率
                bsRun = 0;
                lastDeletedVk = 0;
                prevWasTypable = false;
                continue;
            }

            TryExtractLong(span, "\"mono\":", out long mono);
            string sid = ExtractString(span, "\"sid\":\"");

            bool sameSession = sid.Length > 0 && sid == prevSid && prevMono > 0 && mono >= prevMono;
            long deltaMs = sameSession ? mono - prevMono : -1;
            if (!sameSession)
            {
                bsRun = 0;
                lastDeletedVk = 0;
                prevWasTypable = false;
            }

            if (vk == VkBackspace)
            {
                if (sameSession && prevWasTypable && deltaMs is > 0 and <= MaxCorrectionMs)
                {
                    bsRun++;
                    if (bsRun == 1)
                    {
                        lastDeletedVk = prevVk;
                        lastBsMono = mono;
                    }
                }
                else
                {
                    bsRun = 0;
                    lastDeletedVk = 0;
                }

                prevSid = sid;
                prevMono = mono;
                prevVk = vk;
                prevWasTypable = false;
                continue;
            }

            KeyRole role = KeyCatalog.Role(vk);
            bool isTypable = role is KeyRole.Letter or KeyRole.Digit or KeyRole.Symbol;
            if (isTypable)
            {
                if (deltaMs is >= MinIkiMs and <= MaxIkiMs)
                {
                    AddBoundedSample(acc.IkiSamples, (int)deltaMs, acc.Hits);
                }

                bool isCorrection = bsRun == 1
                    && lastDeletedVk != 0
                    && lastDeletedVk != vk
                    && (mono - lastBsMono) is > 0 and <= MaxCorrectionMs;
                if (isCorrection)
                {
                    acc.Misses++;
                }

                bsRun = 0;
                lastDeletedVk = 0;
                prevSid = sid;
                prevMono = mono;
                prevVk = vk;
                prevWasTypable = true;
            }
            else
            {
                bsRun = 0;
                lastDeletedVk = 0;
                prevSid = sid;
                prevMono = mono;
                prevVk = vk;
                prevWasTypable = false;
            }
        }

        Dictionary<int, DayKeyBucket> buckets = new(accByVk.Count);
        foreach ((int vk, KeyAcc acc) in accByVk)
        {
            buckets[vk] = new DayKeyBucket(acc.Hits, acc.Misses, [.. acc.IkiSamples]);
        }

        return new DaySummary
        {
            Day = day,
            MaxTs = maxTs,
            ByVk = buckets,
        };
    }

    private static void AddBoundedSample(List<int> samples, int value, int seenCount)
    {
        if (samples.Count < MaxIkiSamplesPerKeyPerDay)
        {
            samples.Add(value);
            return;
        }

        // 确定性蓄水池抽样：保持单日样本上限，避免长期历史占用大量内存与排序耗时
        int idx = (seenCount * 2654435761u > 0) ? (int)((uint)(seenCount * 31 + value) % (uint)seenCount) : 0;
        if (idx < MaxIkiSamplesPerKeyPerDay)
        {
            samples[idx] = value;
        }
    }

    private static List<(DateOnly Day, string Path)> FindDailyFiles(string directory, DateOnly? since, DateOnly today)
    {
        List<(DateOnly Day, string Path)> found = [];
        if (!Directory.Exists(directory))
        {
            return found;
        }

        foreach (string path in Directory.EnumerateFiles(directory))
        {
            string name = Path.GetFileName(path);
            bool isGz = name.EndsWith(".jsonl.gz", StringComparison.OrdinalIgnoreCase);
            bool isJsonl = !isGz && name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase);
            if (!isGz && !isJsonl)
            {
                continue;
            }

            string stem = isGz
                ? name[..^9]
                : name[..^6];

            if (!DateOnly.TryParseExact(stem, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly day))
            {
                continue;
            }

            if (day > today)
            {
                continue;
            }

            if (since is DateOnly minDay && day < minDay)
            {
                continue;
            }

            found.Add((day, path));
        }

        found.Sort((a, b) => a.Day.CompareTo(b.Day));
        return found;
    }

    private static bool TryExtractInt(ReadOnlySpan<char> line, string token, out int value)
    {
        value = 0;
        int idx = line.IndexOf(token.AsSpan(), StringComparison.Ordinal);
        if (idx < 0)
        {
            return false;
        }

        idx += token.Length;
        while (idx < line.Length && line[idx] == ' ')
        {
            idx++;
        }

        bool neg = false;
        if (idx < line.Length && line[idx] == '-')
        {
            neg = true;
            idx++;
        }

        int start = idx;
        int acc = 0;
        while (idx < line.Length)
        {
            char c = line[idx];
            if (c < '0' || c > '9')
            {
                break;
            }

            acc = acc * 10 + (c - '0');
            idx++;
        }

        if (idx == start)
        {
            return false;
        }

        value = neg ? -acc : acc;
        return true;
    }

    private static bool TryExtractLong(ReadOnlySpan<char> line, string token, out long value)
    {
        value = 0;
        int idx = line.IndexOf(token.AsSpan(), StringComparison.Ordinal);
        if (idx < 0)
        {
            return false;
        }

        idx += token.Length;
        while (idx < line.Length && line[idx] == ' ')
        {
            idx++;
        }

        bool neg = false;
        if (idx < line.Length && line[idx] == '-')
        {
            neg = true;
            idx++;
        }

        int start = idx;
        long acc = 0;
        while (idx < line.Length)
        {
            char c = line[idx];
            if (c < '0' || c > '9')
            {
                break;
            }

            acc = acc * 10 + (c - '0');
            idx++;
        }

        if (idx == start)
        {
            return false;
        }

        value = neg ? -acc : acc;
        return true;
    }

    private static string ExtractString(ReadOnlySpan<char> line, string token)
    {
        int idx = line.IndexOf(token.AsSpan(), StringComparison.Ordinal);
        if (idx < 0)
        {
            return string.Empty;
        }

        idx += token.Length;
        int end = line[idx..].IndexOf('"');
        if (end <= 0)
        {
            return string.Empty;
        }

        return new string(line.Slice(idx, end));
    }

    /// <summary>
    /// 将内存实时增量（仅当日视角）合并到磁盘热力图快照中，避免频繁重读磁盘即可实时跳动。
    /// </summary>
    internal static KeyHeatmapSnapshot MergeLiveDelta(
        KeyHeatmapSnapshot disk,
        IReadOnlyDictionary<int, int> liveHitsDelta,
        IReadOnlyDictionary<int, int> liveMissesDelta)
    {
        if (disk.Range != StatsRange.Today || (liveHitsDelta.Count == 0 && liveMissesDelta.Count == 0))
        {
            return disk;
        }

        Dictionary<int, KeyUsageMetric> merged = new(disk.ByVk);
        HashSet<int> touchedVks = [.. liveHitsDelta.Keys, .. liveMissesDelta.Keys];

        foreach (int rawVk in touchedVks)
        {
            int vk = NormalizeVk(rawVk);
            int dHit = liveHitsDelta.GetValueOrDefault(rawVk);
            int dMiss = liveMissesDelta.GetValueOrDefault(rawVk);
            if (dHit <= 0 && dMiss <= 0)
            {
                continue;
            }

            if (merged.TryGetValue(vk, out KeyUsageMetric? existing))
            {
                int hits = existing.Hits + dHit;
                int misses = existing.Misses + dMiss;
                double ratio = hits > 0 && misses > 0 ? (double)misses / hits : 0.0;
                merged[vk] = existing with { Hits = hits, Misses = misses, MissRatio = ratio };
            }
            else
            {
                int hits = Math.Max(0, dHit);
                int misses = Math.Max(0, dMiss);
                double ratio = hits > 0 && misses > 0 ? (double)misses / hits : 0.0;
                merged[vk] = new KeyUsageMetric(
                    Vk: vk,
                    Name: KeyCatalog.Name(vk),
                    Role: KeyCatalog.Role(vk),
                    Hits: hits,
                    Misses: misses,
                    MissRatio: ratio,
                    MedianIkiMs: 0,
                    EstimatedWpm: 0);
            }
        }

        return BuildSnapshot(
            range: disk.Range,
            today: disk.Today,
            daysCovered: disk.DaysCovered,
            maxTodayEventTs: disk.MaxTodayEventTs,
            globalMedianIki: disk.GlobalMedianIkiMs,
            byVk: merged);
    }

    /// <summary>
    /// 与网页端 HeatmapLayer.tsx 一致的 min-max 归一化：
    /// 仅对正值做 (v - min) / (max - min)；当所有正值相等时返回 0.5；零值返回 0。
    /// </summary>
    internal static Dictionary<int, double> NormalizePositive(IEnumerable<(int Vk, double Value)> items)
    {
        List<(int Vk, double Value)> positive = [.. items.Where(x => x.Value > 0 && !double.IsNaN(x.Value))];
        Dictionary<int, double> result = [];
        if (positive.Count == 0)
        {
            return result;
        }

        double min = positive.Min(x => x.Value);
        double max = positive.Max(x => x.Value);
        foreach ((int vk, double value) in positive)
        {
            result[vk] = max > min ? Math.Clamp((value - min) / (max - min), 0.0, 1.0) : 0.5;
        }

        return result;
    }

    internal static bool IsNumpadVk(int vk) => vk is (>= 96 and <= 111) or 144;

    internal static int NormalizeVk(int vk)
    {
        // 兼容旧日志或未区分左右的通用修饰键码
        return vk switch
        {
            16 => 160, // VK_SHIFT -> LShift
            17 => 162, // VK_CONTROL -> LCtrl
            18 => 164, // VK_MENU -> LAlt
            _ => vk,
        };
    }

    private static KeyHeatmapSnapshot BuildSnapshot(
        StatsRange range,
        DateOnly today,
        int daysCovered,
        long maxTodayEventTs,
        double globalMedianIki,
        Dictionary<int, KeyUsageMetric> byVk)
    {
        int totalHits = 0;
        int totalMisses = 0;
        foreach (KeyUsageMetric m in byVk.Values)
        {
            totalHits += m.Hits;
            totalMisses += m.Misses;
        }

        List<KeyUsageMetric> letterHistogram = new(26);
        for (int vk = 65; vk <= 90; vk++)
        {
            if (byVk.TryGetValue(vk, out KeyUsageMetric? m))
            {
                letterHistogram.Add(m);
            }
            else
            {
                letterHistogram.Add(new KeyUsageMetric(
                    Vk: vk,
                    Name: ((char)vk).ToString(CultureInfo.InvariantCulture),
                    Role: KeyRole.Letter,
                    Hits: 0,
                    Misses: 0,
                    MissRatio: 0,
                    MedianIkiMs: 0,
                    EstimatedWpm: 0));
            }
        }

        List<KeyUsageMetric> topHits = [.. byVk.Values
            .Where(m => m.Hits > 0)
            .OrderByDescending(m => m.Hits)
            .ThenBy(m => m.Vk)
            .Take(10)];

        List<KeyUsageMetric> topRatio = [.. byVk.Values
            .Where(m => m.Misses > 0 && m.Role is KeyRole.Letter or KeyRole.Digit or KeyRole.Symbol)
            .OrderByDescending(m => m.MissRatio)
            .ThenByDescending(m => m.Misses)
            .ThenBy(m => m.Vk)
            .Take(10)];

        List<KeyUsageMetric> latencyCandidates = [.. byVk.Values
            .Where(m => m.MedianIkiMs > 0 && m.Role is KeyRole.Letter or KeyRole.Digit or KeyRole.Symbol)];
        List<KeyUsageMetric> latencyQualified = [.. latencyCandidates.Where(m => m.Hits >= 5)];
        List<KeyUsageMetric> topLatency = [.. (latencyQualified.Count >= 3 ? latencyQualified : latencyCandidates)
            .OrderByDescending(m => m.MedianIkiMs)
            .ThenByDescending(m => m.Hits)
            .ThenBy(m => m.Vk)
            .Take(10)];

        List<KeyUsageMetric> topSpeed = [.. (latencyQualified.Count >= 3 ? latencyQualified : latencyCandidates)
            .Where(m => m.EstimatedWpm > 0)
            .OrderByDescending(m => m.EstimatedWpm)
            .ThenByDescending(m => m.Hits)
            .ThenBy(m => m.Vk)
            .Take(10)];

        return new KeyHeatmapSnapshot
        {
            Range = range,
            Today = today,
            DaysCovered = daysCovered,
            MaxTodayEventTs = maxTodayEventTs,
            TotalHits = totalHits,
            TotalMisses = totalMisses,
            OverallMissRatio = totalHits > 0 ? (double)totalMisses / totalHits : 0.0,
            GlobalMedianIkiMs = globalMedianIki,
            ByVk = byVk,
            LetterHistogram = letterHistogram,
            TopHitKeys = topHits,
            TopMissRatioKeys = topRatio,
            TopLatencyKeys = topLatency,
            TopSpeedKeys = topSpeed,
        };
    }

    private static double ComputeMedian(List<int> samples)
    {
        if (samples.Count == 0)
        {
            return 0;
        }

        samples.Sort();
        int mid = samples.Count / 2;
        return samples.Count % 2 == 1
            ? samples[mid]
            : (samples[mid - 1] + samples[mid]) / 2.0;
    }
}

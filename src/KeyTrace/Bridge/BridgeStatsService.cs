using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using KeyTrace.Analysis;

namespace KeyTrace.Bridge;

/// <summary>
/// 零明文聚合统计服务：在桌面端本地内存中读取 ~/.keytrace/events/*.jsonl(.gz)
/// （同时兼容旧版历史日志与新版零明文日志），仅产出严格脱敏的聚合统计 JSON
/// 供 app.keytrace.me 通过 /v1/summary 与 /v1/sync 读取，绝不向浏览器暴露任何原文或原始击键序列。
/// </summary>
internal static class BridgeStatsService
{
    private const int SyncVersion = 7;
    private const long MaxBurstGapMs = 2000;
    private const long MaxCorrectionMs = 4000;
    private const int MinTimeToTypeMs = 40;
    private const int MaxTimeToTypeMs = 12000;
    private const int VkBackspace = 8;

    private static readonly Dictionary<int, int> ShiftDigitSymbolMap = new()
    {
        [49] = 0x21, // !
        [50] = 0x40, // @
        [51] = 0x23, // #
        [52] = 0x24, // $
        [53] = 0x25, // %
        [54] = 0x5E, // ^
        [55] = 0x26, // &
        [56] = 0x2A, // *
        [57] = 0x28, // (
        [48] = 0x29, // )
    };

    private static readonly Dictionary<int, (int Normal, int Shifted)> OemSymbolMap = new()
    {
        [189] = (0x2D, 0x5F), // - _
        [187] = (0x3D, 0x2B), // = +
        [219] = (0x5B, 0x7B), // [ {
        [221] = (0x5D, 0x7D), // ] }
        [220] = (0x5C, 0x7C), // \ |
        [186] = (0x3B, 0x3A), // ; :
        [222] = (0x27, 0x22), // ' "
        [188] = (0x2C, 0x3C), // , <
        [190] = (0x2E, 0x3E), // . >
        [191] = (0x2F, 0x3F), // / ?
        [192] = (0x60, 0x7E), // ` ~
    };

    private sealed class KeyAcc
    {
        public int Hits;
        public int Misses;
        public readonly List<int> IkiSamples = [];
    }

    private sealed class BucketAcc
    {
        public int ZhKeys;
        public int EnKeys;
        public int SymbolKeys;
        public int Hits;
        public int Errors;
        public int Corrections;
        public int PhysicalKeys;
        public long ActiveMs;
        public int Commits;
    }

    private sealed class DayAcc
    {
        public string Day = "";
        public int ZhKeys;
        public int EnKeys;
        public int TotalKeys;
        public int Errors;
        public long ActiveMs;
    }

    private sealed class AppAcc
    {
        public string Exe = "";
        public int TotalKeys;
        public int ZhKeys;
        public int EnKeys;
        public int Errors;
        public long ActiveMs;
        public long LastTs;
    }

    private sealed class SyncBucket
    {
        public string LayoutId = "en-us";
        public long LastTs;
        public int Length;
        public int Errors;
        public long ActiveMs;
        public readonly Dictionary<int, KeyAcc> Keys = [];
    }

    public static object BuildSummary(string eventsDir, int days, bool active, long? liveLastEventTs, long todayBytes, int daysAvailable)
    {
        days = Math.Clamp(days, 1, 90);
        DateOnly today = DateOnly.FromDateTime(DateTime.Now);
        string todayDate = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        DateOnly since = today.AddDays(-(days - 1));

        (List<string> files, IEnumerable<EventRecord> stream, _) = EventLog.Read(eventsDir, since, today);
        List<EventRecord> events = stream as List<EventRecord> ?? [.. stream];

        BucketAcc todayAcc = new();
        BucketAcc overallAcc = new();
        Dictionary<string, DayAcc> dailyMap = new(StringComparer.Ordinal);
        Dictionary<string, AppAcc> appMap = new(StringComparer.OrdinalIgnoreCase);

        Dictionary<string, Dictionary<int, KeyAcc>> layoutWeak = new(StringComparer.Ordinal)
        {
            ["zh-sp"] = [],
            ["zh-sp-zrm"] = [],
            ["zh-sp-ms"] = [],
            ["zh-sp-sg"] = [],
            ["zh-qp"] = [],
            ["en-us"] = [],
            ["symbols"] = [],
        };

        string? latestIme = null;
        string currentZhLayout = "zh-sp";
        long? maxEventTs = liveLastEventTs;

        // 会话内状态，用于无明文场景下的按键归因（退格邻近错键 + IKI）
        string prevSid = "";
        long prevMono = 0;
        int prevVk = 0;
        bool prevWasLetterOrSym = false;
        int bsRun = 0;
        int lastDeletedVk = 0;
        long lastBsMono = 0;
        bool lastCommitWasZh = true;

        foreach (EventRecord e in events)
        {
            if (e.Ts > 0 && (maxEventTs is null || e.Ts > maxEventTs.Value))
            {
                maxEventTs = e.Ts;
            }

            if (e.Ev == "meta" && e.Text is not null && e.Text.StartsWith("ime=", StringComparison.Ordinal))
            {
                string ime = e.Text[4..].Trim();
                if (ime.Length > 0)
                {
                    latestIme = ime;
                    currentZhLayout = ResolveZhLayout(ime);
                }

                continue;
            }

            DateTime localDt = DateTimeOffset.FromUnixTimeMilliseconds(e.Ts).ToLocalTime().DateTime;
            string dayStr = localDt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            bool isToday = dayStr == todayDate;

            if (e.Ev == "kc")
            {
                overallAcc.PhysicalKeys++;
                if (isToday) todayAcc.PhysicalKeys++;
                continue;
            }

            if (e.Ev == "commit")
            {
                (int zhC, int enC, int symC) = ResolveCommitCounts(e);
                if (zhC + enC + symC > 0)
                {
                    overallAcc.Commits++;
                    if (isToday) todayAcc.Commits++;
                    lastCommitWasZh = zhC >= enC && zhC > 0;
                }

                continue;
            }

            if (e.Ev != "kd" || e.Sc == 0 || e.HasCommandModifier || KeyCatalog.IsModifier(e.Vk))
            {
                continue;
            }

            bool sameSession = e.Sid == prevSid && prevMono > 0;
            long deltaMs = sameSession ? e.Mono - prevMono : -1;
            if (!sameSession)
            {
                bsRun = 0;
                lastDeletedVk = 0;
                prevWasLetterOrSym = false;
            }

            overallAcc.PhysicalKeys++;
            if (isToday) todayAcc.PhysicalKeys++;

            if (e.Vk == VkBackspace)
            {
                if (sameSession && prevWasLetterOrSym && deltaMs is > 0 and <= MaxCorrectionMs)
                {
                    bsRun++;
                    if (bsRun == 1)
                    {
                        lastDeletedVk = prevVk;
                        lastBsMono = e.Mono;
                    }
                }
                else
                {
                    bsRun = 0;
                    lastDeletedVk = 0;
                }

                prevSid = e.Sid;
                prevMono = e.Mono;
                prevVk = e.Vk;
                prevWasLetterOrSym = false;
                continue;
            }

            int? cp = ToCodePoint(e.Vk, e.HasShift, out bool isSymbol);
            if (cp is null)
            {
                prevSid = e.Sid;
                prevMono = e.Mono;
                prevVk = e.Vk;
                prevWasLetterOrSym = false;
                continue;
            }

            string targetLayout = isSymbol
                ? "symbols"
                : (lastCommitWasZh ? currentZhLayout : "en-us");
            bool isZhKey = !isSymbol && lastCommitWasZh;

            long activeDelta = deltaMs is > 0 and <= MaxBurstGapMs ? deltaMs : 0;
            int ikiSample = deltaMs is >= MinTimeToTypeMs and <= MaxTimeToTypeMs ? (int)deltaMs : 0;

            // 单次退格后迅速重敲不同键 -> 记为一次纠错（归因到新敲的目标键或被删错键）
            bool isCorrection = bsRun == 1 && lastDeletedVk != 0 && lastDeletedVk != e.Vk &&
                                (e.Mono - lastBsMono) is > 0 and <= MaxCorrectionMs;
            bsRun = 0;
            lastDeletedVk = 0;

            AddBucketKey(overallAcc, isZhKey, isSymbol, activeDelta, isCorrection);
            if (isToday)
            {
                AddBucketKey(todayAcc, isZhKey, isSymbol, activeDelta, isCorrection);
            }

            if (!dailyMap.TryGetValue(dayStr, out DayAcc? dAcc))
            {
                dAcc = new DayAcc { Day = dayStr };
                dailyMap[dayStr] = dAcc;
            }

            dAcc.TotalKeys++;
            if (isZhKey) dAcc.ZhKeys++; else dAcc.EnKeys++;
            dAcc.ActiveMs += activeDelta;
            if (isCorrection) dAcc.Errors++;

            string exeName = string.IsNullOrWhiteSpace(e.Exe) ? "unknown" : e.Exe;
            if (!appMap.TryGetValue(exeName, out AppAcc? aAcc))
            {
                aAcc = new AppAcc { Exe = exeName };
                appMap[exeName] = aAcc;
            }

            aAcc.TotalKeys++;
            if (isZhKey) aAcc.ZhKeys++; else aAcc.EnKeys++;
            aAcc.ActiveMs += activeDelta;
            if (isCorrection) aAcc.Errors++;
            if (e.Ts > aAcc.LastTs) aAcc.LastTs = e.Ts;

            // 数字 0–9 不纳入中英文弱键统计（中文选词与数字输入保持独立，不污染 26 字母弱键排序与全局中位数）
            bool includeInWeakKeys = isSymbol || (cp.Value is >= 97 and <= 122);
            if (includeInWeakKeys)
            {
                Dictionary<int, KeyAcc> keyMap = layoutWeak[targetLayout];
                if (!keyMap.TryGetValue(cp.Value, out KeyAcc? kAcc))
                {
                    kAcc = new KeyAcc();
                    keyMap[cp.Value] = kAcc;
                }

                kAcc.Hits++;
                if (isCorrection) kAcc.Misses++;
                if (ikiSample > 0) kAcc.IkiSamples.Add(ikiSample);
            }

            prevSid = e.Sid;
            prevMono = e.Mono;
            prevVk = e.Vk;
            prevWasLetterOrSym = true;
        }

        List<object> dailyList = [.. dailyMap.Values
            .OrderBy(d => d.Day, StringComparer.Ordinal)
            .Select(d => (object)new
            {
                day = d.Day,
                zhKeys = d.ZhKeys,
                enKeys = d.EnKeys,
                totalKeys = d.TotalKeys,
                errors = d.Errors,
                accuracy = d.TotalKeys > 0 ? Math.Max(0.0, (d.TotalKeys - d.Errors) / (double)d.TotalKeys) : 1.0,
                avgWpm = ComputeWpm(d.TotalKeys, d.ActiveMs),
                activeMs = d.ActiveMs,
            })];

        List<object> appsList = [.. appMap.Values
            .OrderByDescending(a => a.TotalKeys)
            .Take(20)
            .Select(a => (object)new
            {
                exe = a.Exe,
                totalKeys = a.TotalKeys,
                zhKeys = a.ZhKeys,
                enKeys = a.EnKeys,
                errors = a.Errors,
                accuracy = a.TotalKeys > 0 ? Math.Max(0.0, (a.TotalKeys - a.Errors) / (double)a.TotalKeys) : 1.0,
                avgWpm = ComputeWpm(a.TotalKeys, a.ActiveMs),
                lastTs = a.LastTs,
            })];

        var weakKeysObj = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["zh-sp"] = BuildWeakList(layoutWeak["zh-sp"]),
            ["zh-sp-zrm"] = BuildWeakList(layoutWeak["zh-sp-zrm"]),
            ["zh-sp-ms"] = BuildWeakList(layoutWeak["zh-sp-ms"]),
            ["zh-sp-sg"] = BuildWeakList(layoutWeak["zh-sp-sg"]),
            ["zh-qp"] = BuildWeakList(layoutWeak["zh-qp"]),
            ["en-us"] = BuildWeakList(layoutWeak["en-us"]),
            ["symbols"] = BuildWeakList(layoutWeak["symbols"]),
        };

        var weakRoleKeysObj = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["zh-sp"] = Array.Empty<object>(),
            ["zh-sp-zrm"] = Array.Empty<object>(),
            ["zh-sp-ms"] = Array.Empty<object>(),
            ["zh-sp-sg"] = Array.Empty<object>(),
        };

        return new
        {
            status = new
            {
                available = files.Count > 0 || daysAvailable > 0,
                active,
                lastEventTs = maxEventTs,
                todayDate,
                todayBytes,
                daysAvailable,
                imeName = latestIme,
            },
            today = FinalizeBucket(todayAcc),
            overall = FinalizeBucket(overallAcc),
            daily = dailyList,
            apps = appsList,
            weakKeys = weakKeysObj,
            weakRoleKeys = weakRoleKeysObj,
            // 零明文隐私架构：绝不向浏览器返回任何打字原文或上下文片段
            recentCorrections = Array.Empty<object>(),
            recentCommits = Array.Empty<object>(),
        };
    }

    public static object BuildSync(string eventsDir, long sinceTs, bool includeCommitKeys)
    {
        DateOnly today = DateOnly.FromDateTime(DateTime.Now);
        DateOnly? sinceDay = sinceTs > 0
            ? DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(sinceTs).ToLocalTime().Date)
            : today.AddDays(-29);

        (List<string> files, IEnumerable<EventRecord> stream, _) = EventLog.Read(eventsDir, sinceDay, today);
        List<EventRecord> events = stream as List<EventRecord> ?? [.. stream];
        if (files.Count == 0)
        {
            return new
            {
                available = false,
                syncVersion = SyncVersion,
                records = Array.Empty<object>(),
                latestTs = 0L,
                daysScanned = 0,
                commitKeys = includeCommitKeys ? Array.Empty<string>() : null,
            };
        }

        Dictionary<string, SyncBucket> buckets = new(StringComparer.Ordinal);
        string currentZhLayout = "zh-sp";
        long latestTs = 0;

        string prevSid = "";
        long prevMono = 0;
        int prevVk = 0;
        bool prevWasLetter = false;
        int bsRun = 0;
        int lastDeletedVk = 0;
        long lastBsMono = 0;
        bool lastCommitWasZh = true;

        foreach (EventRecord e in events)
        {
            if (e.Ev == "meta" && e.Text is not null && e.Text.StartsWith("ime=", StringComparison.Ordinal))
            {
                string ime = e.Text[4..].Trim();
                if (ime.Length > 0)
                {
                    currentZhLayout = ResolveZhLayout(ime);
                }

                continue;
            }

            if (e.Ts <= sinceTs)
            {
                continue;
            }

            if (e.Ts > latestTs)
            {
                latestTs = e.Ts;
            }

            if (e.Ev == "commit")
            {
                (int zhC, int enC, _) = ResolveCommitCounts(e);
                if (zhC + enC > 0)
                {
                    lastCommitWasZh = zhC >= enC && zhC > 0;
                }

                continue;
            }

            if (e.Ev != "kd" || e.Sc == 0 || e.HasCommandModifier || KeyCatalog.IsModifier(e.Vk))
            {
                continue;
            }

            bool sameSession = e.Sid == prevSid && prevMono > 0;
            long deltaMs = sameSession ? e.Mono - prevMono : -1;
            if (!sameSession)
            {
                bsRun = 0;
                lastDeletedVk = 0;
                prevWasLetter = false;
            }

            if (e.Vk == VkBackspace)
            {
                if (sameSession && prevWasLetter && deltaMs is > 0 and <= MaxCorrectionMs)
                {
                    bsRun++;
                    if (bsRun == 1)
                    {
                        lastDeletedVk = prevVk;
                        lastBsMono = e.Mono;
                    }
                }
                else
                {
                    bsRun = 0;
                    lastDeletedVk = 0;
                }

                prevSid = e.Sid;
                prevMono = e.Mono;
                prevVk = e.Vk;
                prevWasLetter = false;
                continue;
            }

            int? cp = ToCodePoint(e.Vk, e.HasShift, out bool isSymbol);
            if (cp is null || isSymbol || cp.Value is < 97 or > 122)
            {
                prevSid = e.Sid;
                prevMono = e.Mono;
                prevVk = e.Vk;
                prevWasLetter = false;
                continue;
            }

            string layoutId = lastCommitWasZh ? currentZhLayout : "en-us";
            string dayStr = DateTimeOffset.FromUnixTimeMilliseconds(e.Ts).ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            string key = dayStr + "|" + layoutId;
            if (!buckets.TryGetValue(key, out SyncBucket? b))
            {
                b = new SyncBucket { LayoutId = layoutId };
                buckets[key] = b;
            }

            long activeDelta = deltaMs is > 0 and <= MaxBurstGapMs ? deltaMs : 0;
            int ikiSample = deltaMs is >= MinTimeToTypeMs and <= MaxTimeToTypeMs ? (int)deltaMs : 0;
            bool isCorrection = bsRun == 1 && lastDeletedVk != 0 && lastDeletedVk != e.Vk &&
                                (e.Mono - lastBsMono) is > 0 and <= MaxCorrectionMs;
            bsRun = 0;
            lastDeletedVk = 0;

            b.LastTs = Math.Max(b.LastTs, e.Ts);
            b.Length++;
            b.ActiveMs += activeDelta;
            if (isCorrection) b.Errors++;

            if (!b.Keys.TryGetValue(cp.Value, out KeyAcc? kAcc))
            {
                kAcc = new KeyAcc();
                b.Keys[cp.Value] = kAcc;
            }

            kAcc.Hits++;
            if (isCorrection) kAcc.Misses++;
            if (ikiSample > 0) kAcc.IkiSamples.Add(ikiSample);

            prevSid = e.Sid;
            prevMono = e.Mono;
            prevVk = e.Vk;
            prevWasLetter = true;
        }

        List<object> records = [];
        foreach (SyncBucket b in buckets.Values.OrderBy(x => x.LastTs))
        {
            if (b.Length <= 0 || b.Keys.Count == 0)
            {
                continue;
            }

            List<object> histogram = [];
            foreach (KeyValuePair<int, KeyAcc> kv in b.Keys.OrderBy(x => x.Key))
            {
                if (kv.Value.Hits <= 0)
                {
                    continue;
                }

                int median = kv.Value.IkiSamples.Count > 0
                    ? MedianInt(kv.Value.IkiSamples)
                    : 220;
                histogram.Add(new
                {
                    codePoint = kv.Key,
                    hitCount = kv.Value.Hits,
                    missCount = kv.Value.Misses,
                    timeToType = Math.Clamp(median, MinTimeToTypeMs, MaxTimeToTypeMs),
                });
            }

            if (histogram.Count == 0)
            {
                continue;
            }

            long timeMs = Math.Max(b.ActiveMs, b.Length * 180L);
            records.Add(new
            {
                layout = b.LayoutId,
                textType = "keytrace",
                timeStamp = b.LastTs,
                length = b.Length,
                time = timeMs,
                errors = b.Errors,
                histogram,
            });
        }

        return new
        {
            available = true,
            syncVersion = SyncVersion,
            records,
            latestTs,
            daysScanned = files.Count,
            commitKeys = includeCommitKeys ? Array.Empty<string>() : null,
        };
    }

    private static void AddBucketKey(BucketAcc acc, bool isZh, bool isSymbol, long activeDelta, bool isCorrection)
    {
        if (isSymbol)
        {
            acc.SymbolKeys++;
            acc.EnKeys++;
        }
        else if (isZh)
        {
            acc.ZhKeys++;
        }
        else
        {
            acc.EnKeys++;
        }

        acc.Hits++;
        acc.ActiveMs += activeDelta;
        if (isCorrection)
        {
            acc.Errors++;
            acc.Corrections++;
        }
    }

    private static object FinalizeBucket(BucketAcc acc)
    {
        int totalKeys = acc.ZhKeys + acc.EnKeys;
        double accuracy = totalKeys > 0 ? Math.Max(0.0, (totalKeys - acc.Errors) / (double)totalKeys) : 1.0;
        double avgWpm = ComputeWpm(totalKeys, acc.ActiveMs);
        double rawWpm = ComputeWpm(acc.PhysicalKeys, acc.ActiveMs);
        double kspc = totalKeys > 0 ? Math.Round(acc.PhysicalKeys / (double)totalKeys, 2) : 0.0;
        return new
        {
            totalKeys,
            zhKeys = acc.ZhKeys,
            enKeys = acc.EnKeys,
            symbolKeys = acc.SymbolKeys,
            hits = acc.Hits,
            errors = acc.Errors,
            corrections = acc.Corrections,
            accuracy,
            avgWpm,
            rawWpm,
            kspc,
            physicalKeys = acc.PhysicalKeys,
            activeMs = acc.ActiveMs,
            commits = acc.Commits,
        };
    }

    private static List<object> BuildWeakList(Dictionary<int, KeyAcc> map)
    {
        if (map.Count == 0)
        {
            return [];
        }

        List<int> allMedians = [];
        List<(int CodePoint, KeyAcc Acc, int Median, double Avg)> rows = [];
        foreach (KeyValuePair<int, KeyAcc> kv in map)
        {
            if (kv.Value.Hits <= 0)
            {
                continue;
            }

            int median = kv.Value.IkiSamples.Count > 0 ? MedianInt(kv.Value.IkiSamples) : 220;
            double avg = kv.Value.IkiSamples.Count > 0 ? kv.Value.IkiSamples.Average() : median;
            allMedians.Add(median);
            rows.Add((kv.Key, kv.Value, median, avg));
        }

        int globalMedian = allMedians.Count > 0 ? Math.Max(60, MedianInt(allMedians)) : 220;
        List<object> result = [];
        foreach (var row in rows)
        {
            double errorRate = row.Acc.Hits > 0 ? row.Acc.Misses / (double)row.Acc.Hits : 0.0;
            double wpm = row.Median > 0 ? Math.Round(60000.0 / (row.Median * 5.0), 1) : 0.0;
            double slowness = row.Median / (double)globalMedian;
            double weight = Math.Round(errorRate * 3.0 + Math.Max(0.0, slowness - 1.0), 3);
            result.Add(new
            {
                letter = char.ConvertFromUtf32(row.CodePoint),
                codePoint = row.CodePoint,
                hits = row.Acc.Hits,
                misses = row.Acc.Misses,
                errorRate = Math.Round(errorRate, 4),
                medianIkiMs = row.Median,
                avgIkiMs = Math.Round(row.Avg, 1),
                wpm,
                samples = row.Acc.IkiSamples.Count,
                relativeSlowness = Math.Round(slowness, 2),
                trainingWeight = weight,
            });
        }

        return [.. result
            .OrderByDescending(x => (double)x.GetType().GetProperty("trainingWeight")!.GetValue(x)!)
            .ThenByDescending(x => (int)x.GetType().GetProperty("misses")!.GetValue(x)!)];
    }

    private static (int Zh, int En, int Sym) ResolveCommitCounts(EventRecord e)
    {
        if (e.ZhChars is not null || e.EnChars is not null || e.SymChars is not null)
        {
            return (e.ZhChars ?? 0, e.EnChars ?? 0, e.SymChars ?? 0);
        }

        if (!string.IsNullOrEmpty(e.Text))
        {
            return KeyTrace.Collect.RawInputCollector.CountCommitChars(e.Text);
        }

        return (0, 0, 0);
    }

    private static string ResolveZhLayout(string ime)
    {
        string norm = ime.Trim().ToLowerInvariant();
        if (norm == "full-pinyin" || norm.StartsWith("full-pinyin/", StringComparison.Ordinal) || norm.Contains("quanpin"))
        {
            return "zh-qp";
        }
        if (norm.Contains("ziranma") || norm.Contains("zrm") || norm == "shuangpin/scheme-3")
        {
            return "zh-sp-zrm";
        }
        if (norm.Contains("microsoft") || norm.Contains("mspy") || norm == "shuangpin/scheme-0")
        {
            return "zh-sp-ms";
        }
        if (norm.Contains("sogou"))
        {
            return "zh-sp-sg";
        }

        return "zh-sp";
    }

    private static int? ToCodePoint(int vk, bool shift, out bool isSymbol)
    {
        isSymbol = false;
        if (vk is >= 65 and <= 90)
        {
            return 97 + (vk - 65);
        }
        if (vk is >= 48 and <= 57)
        {
            if (shift && ShiftDigitSymbolMap.TryGetValue(vk, out int sym))
            {
                isSymbol = true;
                return sym;
            }
            return vk;
        }
        if (OemSymbolMap.TryGetValue(vk, out (int Normal, int Shifted) pair))
        {
            isSymbol = true;
            return shift ? pair.Shifted : pair.Normal;
        }

        return null;
    }

    private static double ComputeWpm(int keys, long activeMs)
    {
        if (keys <= 0 || activeMs <= 0)
        {
            return 0.0;
        }

        return Math.Round((keys / 5.0) / (activeMs / 60000.0), 1);
    }

    private static int MedianInt(List<int> list)
    {
        list.Sort();
        int n = list.Count;
        return n % 2 == 1 ? list[n / 2] : (list[n / 2 - 1] + list[n / 2]) / 2;
    }
}

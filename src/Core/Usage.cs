using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace AgentPet.Core
{
    /// <summary>One rate-limit window: how much of it is used and when it resets.</summary>
    public class UsageWindow
    {
        public string Key;            // five_hour / seven_day (Claude), primary / secondary (Codex)
        public double UsedPercent;    // 0–100
        public DateTime? ResetsUtc;
        public int WindowMinutes;     // 0 = unknown

        /// <summary>After the reset time the window starts over, whatever the last reading said.</summary>
        public double EffectivePercent(DateTime nowUtc) { return ResetsUtc.HasValue && ResetsUtc.Value <= nowUtc ? 0 : UsedPercent; }
    }

    /// <summary>One wallet: currency (CNY / USD / credits) and amount.</summary>
    public class UsageMoney
    {
        public string Currency;
        public decimal Amount;
        public UsageMoney() { }
        public UsageMoney(string c, decimal a) { Currency = c; Amount = a; }
    }

    /// <summary>
    /// What we know about one agent's quota. Only numbers: percentages, reset times, balances and token counts.
    /// Null lists mean "never read", not "empty".
    /// </summary>
    public class UsageSnapshot
    {
        public string Source;
        public DateTime UpdatedUtc;
        public List<UsageWindow> Windows;
        public List<UsageMoney> Balances;   // recharge wallets
        public List<UsageMoney> Bonus;      // granted / bonus wallets (DeepSeek), spent first
        public bool LimitReached;
        public string Plan;
        public long SessionTokens;          // tokens of the current/last session (Codex)
        public long LastTurnTokens;         // tokens of the last finished task (DeepSeek)
        public long TodayTokens;            // sum of LastTurnTokens today (local date)
        public string TodayDate;

        public bool HasLimits { get { return Windows != null && Windows.Count > 0; } }
        public bool HasBalance { get { return Balances != null; } }

        /// <summary>Main currency's total: recharge + bonus in the first currency seen (CNY preferred).</summary>
        public UsageMoney Available()
        {
            if (Balances == null) return null;
            var all = Balances.Concat(Bonus ?? new List<UsageMoney>()).ToList();
            if (all.Count == 0) return new UsageMoney("CNY", 0);
            var cur = all.Any(m => m.Currency == "CNY") ? "CNY" : all[0].Currency;
            return new UsageMoney(cur, all.Where(m => m.Currency == cur).Sum(m => m.Amount));
        }

        public Dictionary<string, object> ToDict()
        {
            var d = new Dictionary<string, object>();
            d["source"] = Source;
            d["updated"] = UpdatedUtc.ToString("o", CultureInfo.InvariantCulture);
            if (Windows != null) d["windows"] = Windows.Select(w => (object)new Dictionary<string, object>
            {
                { "key", w.Key }, { "used", w.UsedPercent }, { "minutes", w.WindowMinutes },
                { "resets", w.ResetsUtc.HasValue ? UsageParse.ToEpoch(w.ResetsUtc.Value) : 0L }
            }).ToList();
            if (Balances != null) d["balance"] = MoneyList(Balances);
            if (Bonus != null) d["bonus"] = MoneyList(Bonus);
            if (LimitReached) d["reached"] = true;
            if (Plan != null) d["plan"] = Plan;
            if (SessionTokens > 0) d["sessionTokens"] = SessionTokens;
            if (LastTurnTokens > 0) d["lastTurnTokens"] = LastTurnTokens;
            if (TodayTokens > 0) { d["todayTokens"] = TodayTokens; d["todayDate"] = TodayDate; }
            return d;
        }

        private static List<object> MoneyList(List<UsageMoney> l)
        {
            return l.Select(m => (object)new Dictionary<string, object> { { "currency", m.Currency }, { "amount", m.Amount.ToString(CultureInfo.InvariantCulture) } }).ToList();
        }

        public static UsageSnapshot FromDict(Dictionary<string, object> d)
        {
            if (d == null) return null;
            var s = new UsageSnapshot();
            s.Source = UsageParse.CleanId(Json.Str(d, "source", null));
            DateTime t;
            s.UpdatedUtc = DateTime.TryParse(Json.Str(d, "updated", ""), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out t) ? t.ToUniversalTime() : DateTime.MinValue;
            var ws = Json.Arr(d, "windows");
            if (ws != null)
            {
                s.Windows = new List<UsageWindow>();
                foreach (var o in ws.Cast<object>().Take(8))
                {
                    var w = o as Dictionary<string, object>;
                    if (w == null) continue;
                    s.Windows.Add(new UsageWindow
                    {
                        Key = UsageParse.CleanId(Json.Str(w, "key", "")),
                        UsedPercent = UsageParse.Clamp(Json.Num(w, "used", 0)),
                        WindowMinutes = (int)Json.Num(w, "minutes", 0),
                        ResetsUtc = UsageParse.FromEpoch(Json.Num(w, "resets", 0))
                    });
                }
            }
            s.Balances = UsageParse.Money(Json.Arr(d, "balance"), "amount");
            s.Bonus = UsageParse.Money(Json.Arr(d, "bonus"), "amount");
            s.LimitReached = Json.Bool(d, "reached", false);
            s.Plan = UsageParse.CleanId(Json.Str(d, "plan", null));
            s.SessionTokens = (long)Json.Num(d, "sessionTokens", 0);
            s.LastTurnTokens = (long)Json.Num(d, "lastTurnTokens", 0);
            s.TodayTokens = (long)Json.Num(d, "todayTokens", 0);
            s.TodayDate = Json.Str(d, "todayDate", null);
            return s;
        }
    }

    /// <summary>Small parsing helpers shared by the readers.</summary>
    public static class UsageParse
    {
        public static double Clamp(double p) { return double.IsNaN(p) ? 0 : Math.Max(0, Math.Min(100, p)); }

        /// <summary>Epoch seconds (or milliseconds when it is that large) → UTC. 0 / nonsense → null.</summary>
        public static DateTime? FromEpoch(double v)
        {
            if (double.IsNaN(v) || v <= 0) return null;
            if (v > 1e12) v /= 1000.0;
            if (v > 253402300799) return null;
            return new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(v);
        }

        public static long ToEpoch(DateTime utc) { return (long)(utc.ToUniversalTime() - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds; }

        /// <summary>A reset time given as epoch seconds/ms (number or numeric string) or as an ISO date.</summary>
        public static DateTime? Time(object v)
        {
            if (v == null) return null;
            if (v is string)
            {
                double n;
                if (double.TryParse((string)v, NumberStyles.Float, CultureInfo.InvariantCulture, out n)) return FromEpoch(n);
                DateTime t;
                if (DateTime.TryParse((string)v, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out t)) return DateTime.SpecifyKind(t, DateTimeKind.Utc);
                return null;
            }
            try { return FromEpoch(Convert.ToDouble(v, CultureInfo.InvariantCulture)); }
            catch (Exception) { return null; }
        }

        public static double? Number(Dictionary<string, object> d, string key)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null || v is bool) return null;
            double n;
            if (v is string) return double.TryParse((string)v, NumberStyles.Float, CultureInfo.InvariantCulture, out n) ? (double?)n : null;
            try { return Convert.ToDouble(v, CultureInfo.InvariantCulture); }
            catch (Exception) { return null; }
        }

        /// <summary>Wallet list [{currency, amount|balance}] → money; malformed rows are skipped. null list → null.</summary>
        public static List<UsageMoney> Money(IList list, string amountKey)
        {
            if (list == null) return null;
            var r = new List<UsageMoney>();
            foreach (var o in list.Cast<object>().Take(8))
            {
                var m = o as Dictionary<string, object>;
                if (m == null) continue;
                var cur = CleanId(Json.Str(m, "currency", null));
                object raw;
                if (!m.TryGetValue(amountKey, out raw) && !m.TryGetValue("balance", out raw) && !m.TryGetValue("amount", out raw)) continue;
                decimal a;
                if (cur == null || !TryDecimal(raw, out a)) continue;
                r.Add(new UsageMoney(cur, a));
            }
            return r;
        }

        /// <summary>DeepSeek sends amounts as strings such as "5.0000000000000000" or "0E-16".</summary>
        public static bool TryDecimal(object raw, out decimal a)
        {
            a = 0;
            if (raw == null || raw is bool) return false;
            var s = Convert.ToString(raw, CultureInfo.InvariantCulture);
            double d;
            if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d) || double.IsNaN(d) || double.IsInfinity(d) || Math.Abs(d) > 1e12) return false;
            a = Math.Round((decimal)d, 4);
            return true;
        }

        /// <summary>Ids from outside (currency, plan, window key): letters, digits, _ and - only, at most 32.</summary>
        public static string CleanId(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            var sb = new StringBuilder();
            foreach (var c in s.Take(32)) if (char.IsLetterOrDigit(c) && c < 128 || c == '_' || c == '-') sb.Append(c);
            return sb.Length == 0 ? null : sb.ToString();
        }
    }

    /// <summary>Codex writes rate limits into its session files (~/.codex/sessions/YYYY/MM/DD/rollout-*.jsonl, "token_count" events).</summary>
    public static class CodexUsage
    {
        /// <summary>One session line → snapshot, or null if it is not a token_count event with rate limits.</summary>
        public static UsageSnapshot ParseLine(string line)
        {
            if (string.IsNullOrEmpty(line) || line.IndexOf("\"token_count\"", StringComparison.Ordinal) < 0 || line.IndexOf("rate_limits", StringComparison.Ordinal) < 0) return null;
            Dictionary<string, object> d;
            try { d = Json.ParseObject(line); }
            catch (Exception) { return null; }
            var p = Json.Obj(d, "payload") ?? d;
            if (Json.Str(p, "type", "") != "token_count") return null;
            var rl = Json.Obj(p, "rate_limits");
            if (rl == null) return null;
            var s = new UsageSnapshot { Source = "codex", Windows = new List<UsageWindow>() };
            DateTime t;
            s.UpdatedUtc = DateTime.TryParse(Json.Str(d, "timestamp", ""), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out t) ? t.ToUniversalTime() : DateTime.UtcNow;
            foreach (var key in new[] { "primary", "secondary" })
            {
                var w = Json.Obj(rl, key);
                var used = UsageParse.Number(w, "used_percent");
                if (used == null) continue;
                s.Windows.Add(new UsageWindow
                {
                    Key = key, UsedPercent = UsageParse.Clamp(used.Value),
                    WindowMinutes = (int)(UsageParse.Number(w, "window_minutes") ?? 0),
                    ResetsUtc = UsageParse.Time(w.ContainsKey("resets_at") ? w["resets_at"] : null)
                });
            }
            s.LimitReached = Json.Str(rl, "rate_limit_reached_type", null) != null;
            s.Plan = UsageParse.CleanId(Json.Str(rl, "plan_type", null));
            var credits = Json.Obj(rl, "credits");
            if (credits != null && Json.Bool(credits, "has_credits", false) && !Json.Bool(credits, "unlimited", false))
            {
                decimal a;
                object raw;
                if (credits.TryGetValue("balance", out raw) && UsageParse.TryDecimal(raw, out a)) s.Balances = new List<UsageMoney> { new UsageMoney("credits", a) };
            }
            var total = Json.Obj(Json.Obj(p, "info"), "total_token_usage");
            s.SessionTokens = (long)(UsageParse.Number(total, "total_tokens") ?? 0);
            return s;
        }

        /// <summary>Last token_count snapshot among the lines (scans from the end).</summary>
        public static UsageSnapshot Latest(IList<string> lines)
        {
            for (int i = lines.Count - 1; i >= 0; i--)
            {
                var s = ParseLine(lines[i]);
                if (s != null) return s;
            }
            return null;
        }

        public static string SessionsRoot()
        {
            var home = Environment.GetEnvironmentVariable("CODEX_HOME");
            if (string.IsNullOrEmpty(home)) home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
            return Path.Combine(home, "sessions");
        }

        /// <summary>Most recently written rollout file of the last <paramref name="days"/> day folders, or null.</summary>
        public static FileInfo Newest(string root, DateTime nowLocal, int days = 8)
        {
            FileInfo best = null;
            for (int i = 0; i < days; i++)
            {
                var day = nowLocal.Date.AddDays(-i);
                foreach (var dir in new[] { day, day.AddDays(1) }.Select(x => Path.Combine(root, x.ToString("yyyy"), x.ToString("MM"), x.ToString("dd"))).Distinct())
                {
                    if (!Directory.Exists(dir)) continue;
                    try
                    {
                        foreach (var f in new DirectoryInfo(dir).GetFiles("rollout-*.jsonl"))
                            if (best == null || f.LastWriteTimeUtc > best.LastWriteTimeUtc) best = f;
                    }
                    catch (Exception) { }
                }
            }
            return best;
        }

        /// <summary>Reads the last <paramref name="maxBytes"/> of a file (shared with Codex, which may be writing it) as lines.</summary>
        public static List<string> Tail(string path, int maxBytes = 1 << 20)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                long start = Math.Max(0, fs.Length - maxBytes);
                fs.Seek(start, SeekOrigin.Begin);
                var buf = new byte[fs.Length - start];
                int n = 0, r;
                while (n < buf.Length && (r = fs.Read(buf, n, buf.Length - n)) > 0) n += r;
                var text = new UTF8Encoding(false).GetString(buf, 0, n);
                var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
                if (start > 0 && lines.Count > 0) lines.RemoveAt(0);   // partial first line
                return lines;
            }
        }
    }

    /// <summary>
    /// Claude Code passes rate limits to its status line command (code.claude.com/docs/en/statusline):
    /// rate_limits.five_hour / seven_day {used_percentage, resets_at}. Only those numbers are kept.
    /// </summary>
    public static class ClaudeUsage
    {
        public static readonly string[] WindowKeys = { "five_hour", "seven_day" };

        /// <summary>Status line JSON → snapshot, or null when it carries no rate limits (API key users, before the first reply).</summary>
        public static UsageSnapshot FromStatusLine(Dictionary<string, object> j, DateTime nowUtc)
        {
            var rl = Json.Obj(j, "rate_limits");
            if (rl == null) return null;
            var s = new UsageSnapshot { Source = "claude", UpdatedUtc = nowUtc, Windows = new List<UsageWindow>() };
            foreach (var key in WindowKeys)
            {
                var w = Json.Obj(rl, key);
                var used = UsageParse.Number(w, "used_percentage") ?? UsageParse.Number(w, "utilization");
                if (used == null) continue;
                object reset;
                s.Windows.Add(new UsageWindow
                {
                    Key = key, UsedPercent = UsageParse.Clamp(used.Value),
                    WindowMinutes = key == "five_hour" ? 300 : 10080,
                    ResetsUtc = w.TryGetValue("resets_at", out reset) ? UsageParse.Time(reset) : null
                });
            }
            if (s.Windows.Count == 0) return null;
            s.LimitReached = s.Windows.Any(w => w.UsedPercent >= 100);
            return s;
        }

        /// <summary>The short text our status line command prints, e.g. "5h 34% · 7d 12%".</summary>
        public static string StatusText(UsageSnapshot s, DateTime nowUtc)
        {
            if (s == null || !s.HasLimits) return "";
            return string.Join(" · ", s.Windows.Select(w => (w.Key == "five_hour" ? "5h " : "7d ") + Math.Round(w.EffectivePercent(nowUtc)) + "%").ToArray());
        }
    }

    /// <summary>Files: hooks write %APPDATA%\AgentDesktopPet\usage\claude.json; the pet keeps usage-state.json.</summary>
    public static class UsageFiles
    {
        public static string Dir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AgentDesktopPet", "usage"); } }
        public static string ClaudePath { get { return Path.Combine(Dir, "claude.json"); } }

        public static UsageSnapshot Read(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                var text = File.ReadAllText(path, Encoding.UTF8);
                if (text.Length > 65536) return null;
                return UsageSnapshot.FromDict(Json.ParseObject(text));
            }
            catch (Exception) { return null; }
        }

        public static void Write(string path, UsageSnapshot s)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var tmp = path + "." + System.Diagnostics.Process.GetCurrentProcess().Id + ".tmp";
            File.WriteAllText(tmp, Json.CreateSerializer().Serialize(s.ToDict()), new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(tmp, path, null);
            else File.Move(tmp, path);
        }

        /// <summary>Claude stopped on its rate limit (StopFailure error=rate_limit): mark it, keep the last windows.</summary>
        public static void MarkClaudeLimitReached(DateTime nowUtc)
        {
            var s = Read(ClaudePath) ?? new UsageSnapshot { Source = "claude" };
            s.LimitReached = true;
            s.UpdatedUtc = nowUtc;
            Write(ClaudePath, s);
        }
    }

    /// <summary>Latest snapshot per agent, merged from partial updates (DeepSeek sends balance and tokens separately).</summary>
    public class UsageBook
    {
        private readonly Dictionary<string, UsageSnapshot> _snap = new Dictionary<string, UsageSnapshot>();

        public UsageSnapshot Get(string source) { UsageSnapshot s; return _snap.TryGetValue(source ?? "", out s) ? s : null; }
        public IEnumerable<UsageSnapshot> All { get { return _snap.Values; } }

        /// <summary>Merges; returns the merged snapshot.</summary>
        public UsageSnapshot Apply(UsageSnapshot inc, DateTime nowLocal)
        {
            if (inc == null || string.IsNullOrEmpty(inc.Source)) return null;
            UsageSnapshot s;
            if (!_snap.TryGetValue(inc.Source, out s)) _snap[inc.Source] = s = new UsageSnapshot { Source = inc.Source };
            if (inc.Windows != null) { s.Windows = inc.Windows; s.LimitReached = inc.LimitReached; }
            else if (inc.LimitReached) s.LimitReached = true;
            if (inc.Plan != null) s.Plan = inc.Plan;
            if (inc.Balances != null) { s.Balances = inc.Balances; s.Bonus = inc.Bonus; }
            if (inc.SessionTokens > 0) s.SessionTokens = inc.SessionTokens;
            var today = nowLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (s.TodayDate != today) { s.TodayDate = today; s.TodayTokens = 0; }
            if (inc.LastTurnTokens > 0) { s.LastTurnTokens = inc.LastTurnTokens; s.TodayTokens += inc.LastTurnTokens; }
            if (inc.UpdatedUtc > s.UpdatedUtc) s.UpdatedUtc = inc.UpdatedUtc;
            return s;
        }

        public void Load(Dictionary<string, object> d)
        {
            var list = Json.Arr(d, "snapshots");
            if (list == null) return;
            foreach (var o in list.Cast<object>().Take(16))
            {
                var s = UsageSnapshot.FromDict(o as Dictionary<string, object>);
                if (s != null && s.Source != null) _snap[s.Source] = s;
            }
        }

        public void Save(Dictionary<string, object> d) { d["snapshots"] = _snap.Values.Select(s => (object)s.ToDict()).ToList(); }
    }

    /// <summary>Words for windows, money, tokens and times, as the characters say them.</summary>
    public static class UsageText
    {
        public static string WindowLabel(UsageWindow w)
        {
            var m = w.WindowMinutes;
            if (w.Key == "five_hour" || m == 300) return "5 小时";
            if (w.Key == "seven_day" || m == 10080) return "本周";
            if (m >= 40320 && m <= 44640) return "本月";
            if (m <= 0) return w.Key == "secondary" ? "长期" : "当前";
            if (m % 1440 == 0) return (m / 1440) + " 天";
            if (m % 60 == 0) return (m / 60) + " 小时";
            return m + " 分钟";
        }

        public static string Money(UsageMoney m)
        {
            if (m == null) return "?";
            var v = m.Amount.ToString("0.00", CultureInfo.InvariantCulture);
            switch (m.Currency)
            {
                case "CNY": return "¥" + v;
                case "USD": return "$" + v;
                case "credits": return m.Amount.ToString("0.##", CultureInfo.InvariantCulture) + " credits";
                default: return v + " " + m.Currency;
            }
        }

        public static string Tokens(long n)
        {
            if (n < 10000) return n.ToString(CultureInfo.InvariantCulture);
            if (n < 100000000) return (n / 10000.0).ToString(n < 100000 ? "0.0" : "0", CultureInfo.InvariantCulture) + " 万";
            return (n / 100000000.0).ToString("0.0", CultureInfo.InvariantCulture) + " 亿";
        }

        /// <summary>"今天 19:00" / "明天 08:00" / "12月27日".</summary>
        public static string When(DateTime? utc, DateTime nowLocal)
        {
            if (!utc.HasValue) return null;
            var t = utc.Value.ToLocalTime();
            if (t.Date == nowLocal.Date) return "今天 " + t.ToString("HH:mm");
            if (t.Date == nowLocal.Date.AddDays(1)) return "明天 " + t.ToString("HH:mm");
            return t.Month + "月" + t.Day + "日";
        }

        /// <summary>Menu / summary text, e.g. "5 小时 34%（今天 19:00 重置）· 本周 12%".</summary>
        public static string Summary(UsageSnapshot s, DateTime nowUtc)
        {
            if (s == null) return null;
            var nowLocal = nowUtc.ToLocalTime();
            var parts = new List<string>();
            if (s.HasLimits)
                foreach (var w in s.Windows)
                {
                    var when = w.ResetsUtc.HasValue && w.ResetsUtc.Value > nowUtc ? "（" + When(w.ResetsUtc, nowLocal) + " 重置）" : "";
                    parts.Add(WindowLabel(w) + "已用 " + Math.Round(w.EffectivePercent(nowUtc)) + "%" + when);
                }
            if (s.HasBalance) parts.Add("余额 " + Money(s.Available()));
            return parts.Count == 0 ? null : string.Join(" · ", parts.ToArray());
        }

        /// <summary>What she says when reporting on her own while working.</summary>
        public static string Report(UsageSnapshot s, DateTime nowUtc)
        {
            if (s == null) return null;
            var parts = new List<string>();
            if (s.HasLimits)
                parts.Add(string.Join("，", s.Windows.Select(w => WindowLabel(w) + "额度用了 " + Math.Round(w.EffectivePercent(nowUtc)) + "%").ToArray()));
            if (s.HasBalance) parts.Add("账户余额还有 " + Money(s.Available()));
            if (s.Source == "deepseek" && s.TodayTokens > 0) parts.Add("今天用了 " + Tokens(s.TodayTokens) + " token");
            else if (s.Source == "codex" && s.SessionTokens > 0) parts.Add("这次会话用了 " + Tokens(s.SessionTokens) + " token");
            if (parts.Count == 0) return null;
            return "汇报一下：" + string.Join("，", parts.ToArray()) + "～";
        }
    }

    public class UsageAlert
    {
        public string Source;
        public string Key;
        public int Level;      // 1 = getting close / low, 2 = nearly out, 3 = out
        public string Line;
    }

    /// <summary>
    /// Fires each warning once: per window and reset period (a new period can warn again), per balance level
    /// until the balance is topped up again. Jumping several levels at once fires only the highest.
    /// </summary>
    public class UsageAlerts
    {
        public double WarnPercent = 80;
        public double CriticalPercent = 95;
        public decimal LowBalance = 5m;
        public decimal CriticalBalance = 1m;
        public readonly Dictionary<string, DateTime> Fired = new Dictionary<string, DateTime>();

        public List<UsageAlert> Check(UsageSnapshot s, DateTime nowUtc)
        {
            var r = new List<UsageAlert>();
            if (s == null) return r;
            var nowLocal = nowUtc.ToLocalTime();
            if (s.HasLimits)
            {
                foreach (var w in s.Windows)
                {
                    var p = w.EffectivePercent(nowUtc);
                    int level = p >= 100 || (s.LimitReached && p >= CriticalPercent) ? 3 : p >= CriticalPercent ? 2 : p >= WarnPercent ? 1 : 0;
                    if (level == 0) continue;
                    var period = w.ResetsUtc.HasValue ? UsageParse.ToEpoch(w.ResetsUtc.Value).ToString(CultureInfo.InvariantCulture) : nowLocal.ToString("yyyyMMdd");
                    var baseKey = s.Source + ":" + w.Key + ":" + period + ":";
                    if (Fired.ContainsKey(baseKey + level)) continue;
                    if (Enumerable.Range(level + 1, 3 - level).Any(l => Fired.ContainsKey(baseKey + l))) continue;
                    for (int l = 1; l <= level; l++) Fired[baseKey + l] = nowUtc;
                    r.Add(new UsageAlert { Source = s.Source, Key = baseKey + level, Level = level, Line = WindowLine(w, p, level, nowLocal) });
                }
            }
            else if (s.LimitReached)
            {
                var key = s.Source + ":reached:" + nowLocal.ToString("yyyyMMddHH");
                if (!Fired.ContainsKey(key))
                {
                    Fired[key] = nowUtc;
                    r.Add(new UsageAlert { Source = s.Source, Key = key, Level = 3, Line = "额度用完了，被限流了……要等它恢复才能继续干活。" });
                }
            }
            var a = s.Available();
            if (a != null && a.Currency != "credits")
            {
                var bk = s.Source + ":balance:";
                if (a.Amount > LowBalance) { Fired.Remove(bk + 1); Fired.Remove(bk + 2); }   // topped up: can warn again later
                else
                {
                    int level = a.Amount <= CriticalBalance ? 2 : 1;
                    if (!Fired.ContainsKey(bk + level) && !(level == 1 && Fired.ContainsKey(bk + 2)))
                    {
                        for (int l = 1; l <= level; l++) Fired[bk + l] = nowUtc;
                        r.Add(new UsageAlert
                        {
                            Source = s.Source, Key = bk + level, Level = level,
                            Line = level == 2 ? "余额快用光了（只剩 " + UsageText.Money(a) + "），再不充值我就要停工啦！"
                                              : "账户余额只剩 " + UsageText.Money(a) + " 了，记得找时间充值哦。"
                        });
                    }
                }
            }
            return r;
        }

        private static string WindowLine(UsageWindow w, double p, int level, DateTime nowLocal)
        {
            var label = UsageText.WindowLabel(w);
            var when = UsageText.When(w.ResetsUtc, nowLocal);
            switch (level)
            {
                case 3: return label + "额度用完了……" + (when != null ? "要到" + when + "才恢复。" : "要等它恢复才能继续。");
                case 2: return label + "额度只剩 " + Math.Max(0, 100 - Math.Round(p)) + "% 了！" + (when != null ? "（" + when + "重置）" : "");
                default: return label + "额度已经用了 " + Math.Round(p) + "%，快到限额了" + (when != null ? "，" + when + "重置。" : "。");
            }
        }

        /// <summary>Forgets alerts older than 40 days (their periods are long over).</summary>
        public void Prune(DateTime nowUtc)
        {
            foreach (var k in Fired.Where(kv => nowUtc - kv.Value > TimeSpan.FromDays(40)).Select(kv => kv.Key).ToList()) Fired.Remove(k);
        }

        public void Load(Dictionary<string, object> d)
        {
            var f = Json.Obj(d, "fired");
            if (f == null) return;
            foreach (var kv in f.Take(500))
            {
                DateTime t;
                if (DateTime.TryParse(Convert.ToString(kv.Value, CultureInfo.InvariantCulture), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out t)) Fired[kv.Key] = t.ToUniversalTime();
            }
        }

        public void Save(Dictionary<string, object> d)
        {
            d["fired"] = Fired.ToDictionary(kv => kv.Key, kv => (object)kv.Value.ToString("o", CultureInfo.InvariantCulture));
        }
    }

    /// <summary>
    /// “偶尔汇报”: while her agent is working and we have a fresh reading, she reports at most once every
    /// <see cref="IntervalMinutes"/>, and the characters never report within <see cref="GapMinutes"/> of each other.
    /// </summary>
    public class UsageReporter
    {
        public int IntervalMinutes = 20;
        public int GapMinutes = 3;
        public int FreshMinutes = 60;
        private readonly Dictionary<string, DateTime> _last = new Dictionary<string, DateTime>();
        private DateTime _lastAny = DateTime.MinValue;
        private readonly DateTime _started;

        public UsageReporter(DateTime nowUtc) { _started = nowUtc; }

        public bool Due(string source, bool working, UsageSnapshot s, DateTime nowUtc)
        {
            if (IntervalMinutes <= 0 || !working || s == null) return false;
            if (nowUtc - s.UpdatedUtc > TimeSpan.FromMinutes(FreshMinutes)) return false;
            if (nowUtc - _lastAny < TimeSpan.FromMinutes(GapMinutes)) return false;
            DateTime last;
            // The first report comes half an interval after the pet starts, not the moment work begins.
            if (!_last.TryGetValue(source, out last)) last = _started - TimeSpan.FromMinutes(IntervalMinutes / 2.0);
            if (nowUtc - last < TimeSpan.FromMinutes(IntervalMinutes)) return false;
            _last[source] = nowUtc;
            _lastAny = nowUtc;
            return true;
        }

        /// <summary>An alert was just said: it counts as a report.</summary>
        public void Reported(string source, DateTime nowUtc) { _last[source] = nowUtc; _lastAny = nowUtc; }
    }
}

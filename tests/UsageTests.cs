using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AgentPet.Core;

namespace AgentPet.Tests
{
    public static class UsageTests
    {
        private static readonly DateTime Now = new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);

        // A real line shape from ~/.codex/sessions (plan "go": one 30-day window).
        private const string CodexLine = "{\"timestamp\":\"2026-12-16T19:49:07.421Z\",\"ordinal\":22,\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\",\"info\":{\"total_token_usage\":{\"input_tokens\":18846,\"cached_input_tokens\":0,\"output_tokens\":25,\"reasoning_output_tokens\":0,\"total_tokens\":18871},\"model_context_window\":258400},\"rate_limits\":{\"limit_id\":\"codex\",\"limit_name\":null,\"primary\":{\"used_percent\":12.0,\"window_minutes\":43200,\"resets_at\":1799937382},\"secondary\":null,\"credits\":{\"has_credits\":false,\"unlimited\":false,\"balance\":null},\"individual_limit\":null,\"spend_control_reached\":null,\"plan_type\":\"go\",\"rate_limit_reached_type\":null}}}";

        public static void TestCodexLineParses()
        {
            var s = CodexUsage.ParseLine(CodexLine);
            Assert.True(s != null, "parsed");
            Assert.Equal("codex", s.Source, "source");
            Assert.Equal(1, s.Windows.Count, "secondary null is skipped");
            Assert.Equal(12.0, s.Windows[0].UsedPercent, "percent");
            Assert.Equal(43200, s.Windows[0].WindowMinutes, "window");
            Assert.Equal(new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(1799937382), s.Windows[0].ResetsUtc.Value, "reset");
            Assert.Equal("go", s.Plan, "plan");
            Assert.Equal(18871L, s.SessionTokens, "session tokens");
            Assert.True(!s.LimitReached && s.Balances == null, "no credits, not reached");
            Assert.Equal("本月", UsageText.WindowLabel(s.Windows[0]), "30-day window label");
        }

        public static void TestCodexSkipsOtherLinesAndTakesLatest()
        {
            Assert.True(CodexUsage.ParseLine("{\"type\":\"response_item\",\"payload\":{\"type\":\"message\"}}") == null, "other line");
            Assert.True(CodexUsage.ParseLine("{\"payload\":{\"type\":\"token_count\",\"rate_limits\":null}}") == null, "no limits yet");
            Assert.True(CodexUsage.ParseLine("not json token_count rate_limits") == null, "garbage");
            var later = CodexLine.Replace("\"used_percent\":12.0", "\"used_percent\":55.5").Replace("19:49:07", "19:59:07");
            var s = CodexUsage.Latest(new List<string> { CodexLine, later, "{\"type\":\"other\"}", "" });
            Assert.Equal(55.5, s.Windows[0].UsedPercent, "last token_count wins");
            var reached = CodexLine.Replace("\"rate_limit_reached_type\":null", "\"rate_limit_reached_type\":\"primary\"");
            Assert.True(CodexUsage.ParseLine(reached).LimitReached, "reached flag");
        }

        public static void TestCodexNewestFileAndTail()
        {
            var root = Path.Combine(Path.GetTempPath(), "agentpet-codex-" + Guid.NewGuid().ToString("N"));
            try
            {
                var today = new DateTime(2026, 12, 16);
                var d1 = Path.Combine(root, "2026", "12", "16");
                var d0 = Path.Combine(root, "2026", "12", "14");
                Directory.CreateDirectory(d1); Directory.CreateDirectory(d0);
                var oldF = Path.Combine(d0, "rollout-old.jsonl");
                var newF = Path.Combine(d1, "rollout-new.jsonl");
                File.WriteAllText(oldF, CodexLine + "\n");
                File.WriteAllText(newF, new string('x', 300) + "\n" + CodexLine + "\n");
                File.SetLastWriteTimeUtc(oldF, Now.AddDays(-2));
                File.SetLastWriteTimeUtc(newF, Now);
                var f = CodexUsage.Newest(root, today);
                Assert.Equal("rollout-new.jsonl", f.Name, "newest");
                var lines = CodexUsage.Tail(newF, CodexLine.Length + 5);
                Assert.True(CodexUsage.Latest(lines) != null, "tail keeps the last whole line");
                Assert.True(!lines.Any(l => l.StartsWith("xxx")), "partial first line dropped");
                Assert.True(CodexUsage.Newest(Path.Combine(root, "nope"), today) == null, "missing folder");
            }
            finally { try { Directory.Delete(root, true); } catch (Exception) { } }
        }

        public static void TestClaudeStatusLine()
        {
            var j = Json.ParseObject("{\"session_id\":\"s\",\"model\":{\"id\":\"x\"},\"rate_limits\":{\"five_hour\":{\"used_percentage\":34.4,\"resets_at\":1797451200},\"seven_day\":{\"used_percentage\":12,\"resets_at\":\"1797900000\"}}}");
            var s = ClaudeUsage.FromStatusLine(j, Now);
            Assert.Equal(2, s.Windows.Count, "two windows");
            Assert.Equal("five_hour", s.Windows[0].Key, "key");
            Assert.Equal(300, s.Windows[0].WindowMinutes, "5h");
            Assert.True(s.Windows[1].ResetsUtc.HasValue, "string epoch accepted");
            Assert.Equal("5h 34% · 7d 12%", ClaudeUsage.StatusText(s, Now), "status text");
            Assert.True(ClaudeUsage.FromStatusLine(Json.ParseObject("{\"model\":{}}"), Now) == null, "API-key users: no rate_limits");
            Assert.True(ClaudeUsage.FromStatusLine(Json.ParseObject("{\"rate_limits\":{\"seven_day\":{}}}"), Now) == null, "window without numbers");
            var iso = ClaudeUsage.FromStatusLine(Json.ParseObject("{\"rate_limits\":{\"five_hour\":{\"used_percentage\":100,\"resets_at\":\"2026-12-16T15:00:00Z\"}}}"), Now);
            Assert.Equal(new DateTime(2026, 12, 16, 15, 0, 0, DateTimeKind.Utc), iso.Windows[0].ResetsUtc.Value, "ISO reset");
            Assert.True(iso.LimitReached, "100% = reached");
        }

        public static void TestSnapshotRoundTripAndHookFile()
        {
            var dir = Path.Combine(Path.GetTempPath(), "agentpet-usage-" + Guid.NewGuid().ToString("N"));
            try
            {
                var s = new UsageSnapshot
                {
                    Source = "deepseek", UpdatedUtc = Now, Plan = "x",
                    Windows = new List<UsageWindow> { new UsageWindow { Key = "primary", UsedPercent = 40, WindowMinutes = 300, ResetsUtc = Now.AddHours(2) } },
                    Balances = new List<UsageMoney> { new UsageMoney("CNY", 12.34m) }, Bonus = new List<UsageMoney> { new UsageMoney("CNY", 1m) },
                    TodayTokens = 5000, TodayDate = "2026-12-16", LastTurnTokens = 300
                };
                var path = Path.Combine(dir, "x.json");
                UsageFiles.Write(path, s);
                var r = UsageFiles.Read(path);
                Assert.Equal(40.0, r.Windows[0].UsedPercent, "window");
                Assert.Equal(Now.AddHours(2), r.Windows[0].ResetsUtc.Value, "reset");
                Assert.Equal(13.34m, r.Available().Amount, "balance + bonus");
                Assert.Equal(5000L, r.TodayTokens, "tokens");
                Assert.True(UsageFiles.Read(Path.Combine(dir, "missing.json")) == null, "missing file");
                File.WriteAllText(path, "{broken");
                Assert.True(UsageFiles.Read(path) == null, "broken file");
            }
            finally { try { Directory.Delete(dir, true); } catch (Exception) { } }
        }

        public static void TestDeepSeekUsageWire()
        {
            var line = "{\"v\":1,\"source\":\"deepseek\",\"kind\":\"usage\",\"session\":\"\",\"pid\":5,\"chain\":[],\"ts\":\"2026-12-16T10:00:00Z\",\"balance\":[{\"currency\":\"CNY\",\"balance\":\"5.0000000000000000\"},{\"currency\":\"CNY\",\"balance\":\"NaN\"}],\"bonus\":[{\"currency\":\"CNY\",\"balance\":\"0E-16\"}],\"tokens\":4500}";
            var e = AgentEvent.FromWire(line);
            Assert.True(e != null && e.Kind == EventKind.Usage, "usage kind");
            Assert.Equal(1, e.Balances.Count, "malformed amount dropped");
            Assert.Equal(5m, e.Balances[0].Amount, "amount");
            Assert.Equal(0m, e.Bonus[0].Amount, "0E-16");
            Assert.Equal(4500L, e.Tokens, "tokens");
            var back = AgentEvent.FromWire(e.ToWire());
            Assert.Equal(5m, back.Balances[0].Amount, "round trip");
            Assert.True(AgentEvent.FromWire("{\"v\":1,\"source\":\"deepseek\",\"kind\":\"usage\",\"pid\":5,\"chain\":[]}") == null, "empty usage rejected");
        }

        public static void TestBookMergesPartialUpdates()
        {
            var book = new UsageBook();
            var day = new DateTime(2026, 12, 16, 10, 0, 0);
            book.Apply(new UsageSnapshot { Source = "deepseek", UpdatedUtc = Now, Balances = new List<UsageMoney> { new UsageMoney("CNY", 9m) }, Bonus = new List<UsageMoney>() }, day);
            book.Apply(new UsageSnapshot { Source = "deepseek", UpdatedUtc = Now.AddMinutes(1), LastTurnTokens = 1000 }, day);
            book.Apply(new UsageSnapshot { Source = "deepseek", UpdatedUtc = Now.AddMinutes(2), LastTurnTokens = 500 }, day);
            var s = book.Get("deepseek");
            Assert.Equal(9m, s.Available().Amount, "balance kept when only tokens arrive");
            Assert.Equal(1500L, s.TodayTokens, "today adds up");
            Assert.Equal(500L, s.LastTurnTokens, "last task");
            book.Apply(new UsageSnapshot { Source = "deepseek", UpdatedUtc = Now.AddDays(1), LastTurnTokens = 7 }, day.AddDays(1));
            Assert.Equal(7L, book.Get("deepseek").TodayTokens, "new day starts over");
            var d = new Dictionary<string, object>();
            book.Save(d);
            var b2 = new UsageBook();
            b2.Load(Json.ParseObject(Json.CreateSerializer().Serialize(d)));
            Assert.Equal(9m, b2.Get("deepseek").Available().Amount, "saved and loaded");
        }

        private static UsageSnapshot Win(string src, double p, DateTime reset)
        {
            return new UsageSnapshot { Source = src, UpdatedUtc = Now, Windows = new List<UsageWindow> { new UsageWindow { Key = "five_hour", UsedPercent = p, WindowMinutes = 300, ResetsUtc = reset } } };
        }

        public static void TestWindowAlertsFireOncePerLevelAndPeriod()
        {
            var a = new UsageAlerts();
            var reset = Now.AddHours(3);
            Assert.Equal(0, a.Check(Win("claude", 50, reset), Now).Count, "below 80");
            var r = a.Check(Win("claude", 82, reset), Now);
            Assert.Equal(1, r.Count, "80% warns");
            Assert.Equal(1, r[0].Level, "level 1");
            Assert.True(r[0].Line.Contains("5 小时") && r[0].Line.Contains("82%"), "says which window and how much: " + r[0].Line);
            Assert.Equal(0, a.Check(Win("claude", 85, reset), Now).Count, "not again in the same period");
            r = a.Check(Win("claude", 96, reset), Now);
            Assert.True(r.Count == 1 && r[0].Level == 2 && r[0].Line.Contains("只剩 4%"), "95% warns again: " + (r.Count > 0 ? r[0].Line : ""));
            r = a.Check(Win("claude", 100, reset), Now);
            Assert.True(r.Count == 1 && r[0].Level == 3, "out");
            Assert.Equal(0, a.Check(Win("claude", 100, reset), Now).Count, "once");
            var next = reset.AddHours(5);
            Assert.Equal(1, a.Check(Win("claude", 81, next), Now).Count, "a new period may warn again");
            var b = new UsageAlerts();
            r = b.Check(Win("codex", 97, reset), Now);
            Assert.True(r.Count == 1 && r[0].Level == 2, "jumping straight past 80 gives only the higher warning");
            Assert.Equal(0, b.Check(Win("codex", 90, reset), Now).Count, "no late level-1 after level 2");
            Assert.Equal(0, new UsageAlerts().Check(Win("claude", 99, Now.AddMinutes(-1)), Now).Count, "window already reset: no warning");
        }

        public static void TestBalanceAlertsAndTopUp()
        {
            var a = new UsageAlerts { LowBalance = 5m, CriticalBalance = 1m };
            Func<decimal, UsageSnapshot> bal = x => new UsageSnapshot { Source = "deepseek", UpdatedUtc = Now, Balances = new List<UsageMoney> { new UsageMoney("CNY", x) }, Bonus = new List<UsageMoney>() };
            Assert.Equal(0, a.Check(bal(20m), Now).Count, "plenty");
            var r = a.Check(bal(4.5m), Now);
            Assert.True(r.Count == 1 && r[0].Level == 1 && r[0].Line.Contains("¥4.50"), "low: " + (r.Count > 0 ? r[0].Line : ""));
            Assert.Equal(0, a.Check(bal(4m), Now).Count, "once");
            r = a.Check(bal(0.8m), Now);
            Assert.True(r.Count == 1 && r[0].Level == 2, "critical");
            Assert.Equal(0, a.Check(bal(0.5m), Now).Count, "once");
            Assert.Equal(0, a.Check(bal(50m), Now).Count, "topped up");
            Assert.Equal(1, a.Check(bal(3m), Now).Count, "after a top-up it can warn again");
            var credits = new UsageSnapshot { Source = "codex", UpdatedUtc = Now, Balances = new List<UsageMoney> { new UsageMoney("credits", 0m) } };
            Assert.Equal(0, new UsageAlerts().Check(credits, Now).Count, "Codex credits are not money");
            var d = new Dictionary<string, object>();
            a.Save(d);
            var a2 = new UsageAlerts();
            a2.Load(Json.ParseObject(Json.CreateSerializer().Serialize(d)));
            Assert.Equal(0, a2.Check(bal(2.9m), Now).Count, "fired alerts survive a restart");
            a2.Prune(Now.AddDays(41));
            Assert.Equal(0, a2.Fired.Count, "old ones forgotten");
        }

        public static void TestReporterPacing()
        {
            var start = Now;
            var rep = new UsageReporter(start) { IntervalMinutes = 20, GapMinutes = 3 };
            var snap = Win("claude", 30, Now.AddHours(3));
            Assert.True(!rep.Due("claude", true, snap, start.AddMinutes(5)), "not right after start");
            Assert.True(rep.Due("claude", true, snap, start.AddMinutes(10)), "half an interval after start");
            Assert.True(!rep.Due("claude", true, snap, start.AddMinutes(25)), "not twice within the interval");
            Assert.True(!rep.Due("codex", true, Win("codex", 1, Now.AddDays(3)), start.AddMinutes(11)), "others wait for the gap");
            var codexSnap = Win("codex", 1, Now.AddDays(3));
            codexSnap.UpdatedUtc = start.AddMinutes(14);
            Assert.True(rep.Due("codex", true, codexSnap, start.AddMinutes(14)), "after the gap");
            Assert.True(!rep.Due("claude", false, snap, start.AddMinutes(40)), "only while working");
            Assert.True(!rep.Due("claude", true, snap, start.AddMinutes(90)), "stale reading (older than an hour) is not reported");
            snap.UpdatedUtc = start.AddMinutes(89);
            Assert.True(rep.Due("claude", true, snap, start.AddMinutes(90)), "fresh again");
            rep.Reported("deepseek", start.AddMinutes(100));
            var ds = new UsageSnapshot { Source = "deepseek", UpdatedUtc = start.AddMinutes(100), Balances = new List<UsageMoney>() };
            Assert.True(!rep.Due("deepseek", true, ds, start.AddMinutes(110)), "an alert counts as a report");
            Assert.True(!new UsageReporter(start) { IntervalMinutes = 0 }.Due("claude", true, snap, start.AddHours(5)), "0 = off");
        }

        public static void TestTexts()
        {
            Assert.Equal("9999", UsageText.Tokens(9999), "small");
            Assert.Equal("3.2 万", UsageText.Tokens(32000), "wan");
            Assert.Equal("120 万", UsageText.Tokens(1200000), "big wan");
            Assert.Equal("¥12.30", UsageText.Money(new UsageMoney("CNY", 12.3m)), "cny");
            Assert.Equal("$1.00", UsageText.Money(new UsageMoney("USD", 1m)), "usd");
            var s = Win("claude", 34.4, Now.AddHours(3));
            s.Windows.Add(new UsageWindow { Key = "seven_day", UsedPercent = 12, WindowMinutes = 10080 });
            var rep = UsageText.Report(s, Now);
            Assert.True(rep.Contains("5 小时额度用了 34%") && rep.Contains("本周额度用了 12%"), rep);
            var ds = new UsageSnapshot { Source = "deepseek", Balances = new List<UsageMoney> { new UsageMoney("CNY", 8.2m) }, TodayTokens = 45000 };
            rep = UsageText.Report(ds, Now);
            Assert.True(rep.Contains("¥8.20") && rep.Contains("4.5 万 token"), rep);
            Assert.True(UsageText.Report(new UsageSnapshot { Source = "claude" }, Now) == null, "nothing to say");
            Assert.True(UsageText.Summary(null, Now) == null, "no data");
            var nowLocal = new DateTime(2026, 12, 16, 9, 0, 0, DateTimeKind.Local);
            Assert.Equal("今天 19:00", UsageText.When(new DateTime(2026, 12, 16, 19, 0, 0, DateTimeKind.Local).ToUniversalTime(), nowLocal), "today");
            Assert.Equal("明天 08:00", UsageText.When(new DateTime(2026, 12, 17, 8, 0, 0, DateTimeKind.Local).ToUniversalTime(), nowLocal), "tomorrow");
            Assert.Equal("12月27日", UsageText.When(new DateTime(2026, 12, 27, 8, 0, 0, DateTimeKind.Local).ToUniversalTime(), nowLocal), "later");
        }

        public static void TestStatusLineInstallNeverReplacesYours()
        {
            bool foreign;
            var mine = HookConfig.InstallStatusLine("{\"hooks\":{}}", "C:/x/AgentPetHook.exe statusline", out foreign);
            Assert.True(!foreign && mine.Contains("statusline") && mine.Contains("\"hooks\""), "installed, rest kept");
            var again = HookConfig.InstallStatusLine(mine, "C:/y/AgentPetHook.exe statusline", out foreign);
            Assert.True(!foreign && again.Contains("C:/y/"), "ours is updated");
            var yours = "{\"statusLine\":{\"type\":\"command\",\"command\":\"my-line.sh\"}}";
            Assert.Equal(yours, HookConfig.InstallStatusLine(yours, "AgentPetHook.exe statusline", out foreign), "yours untouched");
            Assert.True(foreign, "reported");
            Assert.Equal(yours, HookConfig.UninstallStatusLine(yours), "uninstall leaves yours");
            Assert.True(!HookConfig.UninstallStatusLine(mine).Contains("statusLine"), "uninstall removes ours");
            Assert.True(HookConfig.UninstallStatusLine(mine).Contains("\"hooks\""), "and keeps the rest");
        }
    }
}

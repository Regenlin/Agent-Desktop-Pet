using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using AgentPet.Core;

namespace AgentPet.Tests
{
    /// <summary>Fixtures mirror the process trees recorded on this machine on 2026-12-13.</summary>
    public static class MatcherTests
    {
        private static readonly DateTime T0 = new DateTime(2026, 12, 13, 10, 0, 0);
        private const string ClaudeExe = @"C:\Program Files\WindowsApps\Claude_19.9903.1.0_x64__pzs8sxrjxfjjc\app\Claude.exe";
        private const string ClaudeCli = @"C:\Users\u\AppData\Local\Claude-Data\claude_pzs8sxrjxfjjc\claude-code\2.1.345\a\claude.exe";
        private const string CodexExe = @"C:\Program Files\WindowsApps\OpenAI.Codex_26.1209.2770.0_x64__2p2nqsd0c76g0\app\ChatGPT.exe";
        private const string CodexCli = @"C:\Program Files\WindowsApps\OpenAI.Codex_26.1209.2770.0_x64__2p2nqsd0c76g0\app\resources\codex.exe";
        private const string DshExe = @"D:\dafeiyu\DeepSeek Harness.exe";
        private const string GeminiExe = @"C:\Users\u\AppData\Local\Google\Gemini\app-1.27.4\Gemini.exe";

        private static ProcessInfo P(int pid, int ppid, string path, string args, int startSec)
        {
            return new ProcessInfo(pid, ppid, System.IO.Path.GetFileName(path), path, "\"" + path + "\" " + args, T0.AddSeconds(startSec));
        }

        public static List<ProcessInfo> RealisticSnapshot()
        {
            return new List<ProcessInfo>
            {
                // Claude desktop: main + helpers + embedded Claude Code CLI (child of a node utility helper)
                P(102928, 4232, ClaudeExe, "", 0),
                P(95028, 102928, ClaudeExe, "--type=crashpad-handler", 1),
                P(106440, 102928, ClaudeExe, "--type=gpu-process", 1),
                P(95108, 102928, ClaudeExe, "--type=renderer", 2),
                P(102352, 102928, ClaudeExe, "--type=utility --utility-sub-type=node.mojom.NodeService", 2),
                P(102796, 102352, ClaudeCli, "--output-format stream-json", 3),
                // Codex desktop (ChatGPT.exe in the OpenAI.Codex package) + codex.exe app-server
                P(21512, 4232, CodexExe, "", 0),
                P(93664, 21512, CodexExe, "--type=gpu-process", 1),
                P(88340, 21512, CodexExe, "--type=utility --utility-sub-type=node.mojom.NodeService", 1),
                P(86028, 88340, CodexCli, "-c features.code_mode_host=true app-server", 2),
                // DeepSeek Harness: host/runner/plugin children have NO --type flag
                P(22980, 4232, DshExe, "", 0),
                P(94268, 22980, DshExe, "--type=gpu-process", 1),
                P(95056, 22980, DshExe, "--expose-internals D:\\dafeiyu\\resources\\app.asar\\dsh\\...\\index.js", 1),
                P(83920, 95056, DshExe, "D:\\dafeiyu\\resources\\app.asar\\dsh\\...\\runner.js", 2),
                P(24464, 83920, DshExe, "D:\\1\\bridge.mjs", 3),
                // Gemini: main has a parent that is not running any more
                P(91396, 94240, GeminiExe, "\"C:\\Users\\u\\AppData\\Local\\Google\\Gemini\\Gemini.exe\"", 0),
                P(96360, 91396, GeminiExe, "--type=crashpad-handler", 1),
                P(90796, 91396, GeminiExe, "--type=gpu-process", 1),
                P(96852, 91396, GeminiExe, "--type=renderer", 2),
            };
        }

        public static void TestOneInstancePerAgentWithMainPid()
        {
            var inst = ProcessMatcher.FindMainInstances(RealisticSnapshot(), DefaultRules.Create());
            var map = inst.ToDictionary(i => i.AgentType, i => i.Pid);
            Assert.Equal(4, inst.Count, "exactly four instances: " + string.Join(";", inst.Select(i => i.AgentType + ":" + i.Pid)));
            Assert.Equal(102928, map["claude"], "claude main pid");
            Assert.Equal(21512, map["codex"], "codex main pid");
            Assert.Equal(22980, map["deepseek"], "deepseek main pid");
            Assert.Equal(91396, map["gemini"], "gemini main pid");
        }

        public static void TestCliRulesEnabledStillMergeEmbeddedChildren()
        {
            var rules = DefaultRules.Create();
            foreach (var r in rules) r.Enabled = true;
            var inst = ProcessMatcher.FindMainInstances(RealisticSnapshot(), rules);
            Assert.Equal(4, inst.Count, "embedded claude-code / codex app-server are merged into their desktop app");
        }

        public static void TestStandaloneCliIsSeparateInstanceWhenEnabled()
        {
            var rules = DefaultRules.Create();
            rules.First(r => r.RuleId == "claude-cli").Enabled = true;
            var snap = RealisticSnapshot();
            snap.Add(P(5000, 4800 /* powershell, not in snapshot */, @"C:\Users\u\.local\bin\claude.exe", "", 10));
            var inst = ProcessMatcher.FindMainInstances(snap, rules);
            Assert.Equal(2, inst.Count(i => i.AgentType == "claude"), "desktop + standalone CLI");
            Assert.True(inst.Any(i => i.Pid == 5000 && i.RuleId == "claude-cli"), "cli rule id");
        }

        public static void TestTwoMainInstancesOfSameAgentAreNotMerged()
        {
            var snap = RealisticSnapshot();
            snap.Add(P(30000, 4232, DshExe, "", 20));
            snap.Add(P(30001, 30000, DshExe, "--type=renderer", 21));
            snap.Add(P(30002, 30000, DshExe, "runner.js", 21));
            var inst = ProcessMatcher.FindMainInstances(snap, DefaultRules.Create());
            var ds = inst.Where(i => i.AgentType == "deepseek").Select(i => i.Pid).OrderBy(x => x).ToList();
            Assert.Equal("22980,30000", string.Join(",", ds), "two DSH main instances");
        }

        public static void TestWrongInstallPathIsIgnored()
        {
            var snap = new List<ProcessInfo>
            {
                P(1, 0, @"C:\Program Files\WindowsApps\OpenAI.ChatGPT-Desktop_1.0\app\ChatGPT.exe", "", 0),
                P(2, 0, @"C:\Games\Gemini.exe", "", 0),
            };
            Assert.Equal(0, ProcessMatcher.FindMainInstances(snap, DefaultRules.Create()).Count, "plain ChatGPT app / unrelated Gemini.exe not matched");
        }

        public static void TestRecycledParentPidDoesNotMerge()
        {
            // pid 22980 now belongs to a NEWER DSH process; an older orphan whose recorded parent is 22980 must not merge into it.
            var snap = new List<ProcessInfo>
            {
                P(22980, 4232, DshExe, "", 100),
                P(40000, 22980, DshExe, "", 50),
            };
            var inst = ProcessMatcher.FindMainInstances(snap, DefaultRules.Create());
            Assert.Equal(2, inst.Count, "orphan with recycled parent pid is its own instance");
        }

        public static void TestDisabledRuleAndCycleSafety()
        {
            var rules = DefaultRules.Create();
            rules.First(r => r.AgentType == "gemini").Enabled = false;
            var snap = RealisticSnapshot();
            snap.Add(new ProcessInfo(7, 8, "DeepSeek Harness.exe", DshExe, "", T0));
            snap.Add(new ProcessInfo(8, 7, "DeepSeek Harness.exe", DshExe, "", T0));
            var inst = ProcessMatcher.FindMainInstances(snap, rules);
            Assert.True(inst.All(i => i.AgentType != "gemini"), "disabled gemini");
        }

        public static void TestMissingPathRequiresNoPathRule()
        {
            var snap = new List<ProcessInfo> { new ProcessInfo(9, 0, "Claude.exe", null, null, T0), new ProcessInfo(10, 0, "DeepSeek Harness.exe", null, null, T0) };
            var inst = ProcessMatcher.FindMainInstances(snap, DefaultRules.Create());
            Assert.Equal(1, inst.Count, "path-restricted rule needs a path; DSH rule has no path restriction");
            Assert.Equal("deepseek", inst[0].AgentType, "dsh matched");
        }
    }

    public static class TrackerTests
    {
        private static AgentInstance I(string t, int pid, int sec)
        {
            return new AgentInstance { AgentType = t, Pid = pid, StartTime = new DateTime(2026, 1, 1).AddSeconds(sec) };
        }

        public static void TestAppearExitAndPidReuse()
        {
            var tr = new InstanceTracker();
            var d = tr.Update(new[] { I("codex", 1, 0), I("claude", 2, 0) });
            Assert.Equal(2, d.Appeared.Count, "both appear (pet started after agents)");
            d = tr.Update(new[] { I("codex", 1, 0), I("claude", 2, 0) });
            Assert.True(d.IsEmpty, "no change");
            d = tr.Update(new[] { I("claude", 2, 0) });
            Assert.Equal(1, d.Exited.Count, "codex exits");
            Assert.Equal("codex", d.Exited[0].AgentType, "only codex removed");
            d = tr.Update(new[] { I("claude", 2, 50) });
            Assert.Equal(1, d.Exited.Count, "same pid, new start time -> old one exited");
            Assert.Equal(1, d.Appeared.Count, "and new one appeared");
        }

        public static void TestSimulatedKeysNeverCollideWithReal()
        {
            var real = I("codex", 1, 0);
            var sim = new AgentInstance { AgentType = "codex", Pid = 1, Simulated = true };
            Assert.True(real.Key != sim.Key, "keys differ");
            Assert.True(sim.Key.StartsWith("sim:"), "sim prefix");
        }
    }

    /// <summary>Uses real Windows processes (ping.exe / cmd.exe) to exercise WMI scan + matching + tracking.</summary>
    public static class LiveProcessTests
    {
        private static List<AgentRule> PingRules()
        {
            return new List<AgentRule>
            {
                new AgentRule { RuleId = "test", AgentType = "test", ExeNames = new List<string> { "cmd.exe", "PING.EXE" },
                    PathContains = new List<string> { "\\System32\\" }, ExcludeArgs = new List<string>() }
            };
        }

        private static Process StartHidden(string file, string args)
        {
            var psi = new ProcessStartInfo(file, args) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true };
            return Process.Start(psi);
        }

        public static void TestLiveAppearMergeAndExit()
        {
            var rules = PingRules();
            var tracker = new InstanceTracker();
            var names = ProcessMatcher.ExeNamesOf(rules);
            tracker.Update(ProcessMatcher.FindMainInstances(ProcessScanner.QueryWmi(names), rules));

            var cmd = StartHidden("cmd.exe", "/c ping -n 60 127.0.0.1");
            try
            {
                Process ping = null;
                List<AgentInstance> found = null;
                for (int i = 0; i < 50 && ping == null; i++)
                {
                    Thread.Sleep(100);
                    var snap = ProcessScanner.QueryWmi(names);
                    var child = snap.FirstOrDefault(p => p.ParentPid == cmd.Id && p.Name.Equals("PING.EXE", StringComparison.OrdinalIgnoreCase));
                    if (child != null) { ping = Process.GetProcessById(child.Pid); found = ProcessMatcher.FindMainInstances(snap, rules); }
                }
                Assert.True(ping != null, "ping child started");
                Assert.True(found.Any(i => i.Pid == cmd.Id), "cmd main instance detected");
                Assert.True(!found.Any(i => i.Pid == ping.Id), "ping helper merged into cmd (same agent ancestor)");

                var diff = tracker.Update(found);
                Assert.True(diff.Appeared.Any(i => i.Pid == cmd.Id), "tracker reports appearance");

                ping.Kill();
                cmd.WaitForExit(5000);
                Assert.True(cmd.HasExited, "cmd exited after child killed");
                var after = ProcessMatcher.FindMainInstances(ProcessScanner.QueryWmi(names), rules);
                diff = tracker.Update(after);
                Assert.True(diff.Exited.Any(i => i.Pid == cmd.Id), "tracker reports exit");
            }
            finally
            {
                try { if (!cmd.HasExited) cmd.Kill(); } catch (InvalidOperationException) { }
            }
        }

        public static void TestCandidateSignatureChangesWhenProcessStarts()
        {
            var names = new List<string> { "PING.EXE" };
            var before = ProcessScanner.CandidateSignature(names);
            var p = StartHidden("ping.exe", "-n 30 127.0.0.1");
            try
            {
                Thread.Sleep(200);
                var during = ProcessScanner.CandidateSignature(names);
                Assert.True(before != during, "signature changed");
                Assert.True(during.Split(',').Contains(p.Id.ToString()), "pid in signature");
            }
            finally { p.Kill(); p.WaitForExit(3000); }
        }

        /// <summary>Informational: what the default rules see on this machine right now.</summary>
        public static void TestRealAgentsOnThisMachine()
        {
            var rules = DefaultRules.Create();
            var snap = ProcessScanner.QueryWmi(ProcessMatcher.ExeNamesOf(rules));
            var inst = ProcessMatcher.FindMainInstances(snap, rules);
            Console.WriteLine("     candidates=" + snap.Count + " -> instances: " +
                (inst.Count == 0 ? "(none)" : string.Join(", ", inst.Select(i => i.AgentType + " pid " + i.Pid))));
            foreach (var g in inst.GroupBy(i => i.AgentType))
            {
                int mains = snap.Count(p => rules.Any(r => r.Enabled && r.AgentType == g.Key && r.MatchesBinary(p)));
                Assert.True(g.Count() < mains || mains == 1, g.Key + ": helpers were merged (" + mains + " processes -> " + g.Count() + ")");
            }
        }
    }
}

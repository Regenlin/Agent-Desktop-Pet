using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using AgentPet.Core;
using AgentPet.Hook;

namespace AgentPet.Tests
{
    public static class WireTests
    {
        public static void TestRoundTripKeepsOnlyAllowedFields()
        {
            var e = new AgentEvent
            {
                Source = "claude", Kind = EventKind.Working, RawName = "PreToolUse", Session = "abc-123",
                SenderPid = 42, TimeUtc = new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc)
            };
            e.Chain.Add(new ProcRef(42, 638000000000000000));
            e.Chain.Add(new ProcRef(7, 0));
            var line = e.ToWire();
            Assert.True(!line.Contains("\n"), "single line");
            var back = AgentEvent.FromWire(line);
            Assert.Equal("claude", back.Source, "source");
            Assert.Equal(EventKind.Working, back.Kind, "kind");
            Assert.Equal("PreToolUse", back.RawName, "hook name");
            Assert.Equal("abc-123", back.Session, "session");
            Assert.Equal(2, back.Chain.Count, "chain");
            Assert.Equal(638000000000000000L, back.Chain[0].StartUtcTicks, "start ticks survive (no float rounding)");
            Assert.Equal(e.TimeUtc, back.TimeUtc, "time");
        }

        public static void TestRejectsGarbageAndUnknownValues()
        {
            Assert.True(AgentEvent.FromWire("") == null, "empty");
            Assert.True(AgentEvent.FromWire("not json") == null, "garbage");
            Assert.True(AgentEvent.FromWire("{\"v\":1,\"source\":\"evil\",\"kind\":\"working\"}") == null, "unknown source");
            Assert.True(AgentEvent.FromWire("{\"v\":1,\"source\":\"codex\",\"kind\":\"dance\"}") == null, "unknown kind");
            Assert.True(AgentEvent.FromWire("{\"v\":2,\"source\":\"codex\",\"kind\":\"working\"}") == null, "future version");
            Assert.True(AgentEvent.FromWire(new string('x', 20000)) == null, "oversized");
            var ok = AgentEvent.FromWire("{\"v\":1,\"source\":\"deepseek\",\"kind\":\"session_end\",\"pid\":5}");
            Assert.True(ok != null && ok.Kind == EventKind.SessionEnd && ok.Chain.Count == 0, "minimal event ok");
        }
    }

    public static class MapperTests
    {
        public static void TestClaudeMapping()
        {
            Assert.Equal(EventKind.Thinking, HookEventMapper.MapClaude("UserPromptSubmit", null).Value, "prompt->thinking");
            Assert.Equal(EventKind.Working, HookEventMapper.MapClaude("PreToolUse", null).Value, "tool->working");
            Assert.Equal(EventKind.Waiting, HookEventMapper.MapClaude("PermissionRequest", null).Value, "permission->waiting");
            Assert.Equal(EventKind.Waiting, HookEventMapper.MapClaude("Notification", "permission_prompt").Value, "notif permission->waiting");
            Assert.True(HookEventMapper.MapClaude("Notification", "idle_prompt") == null, "idle_prompt ignored");
            Assert.Equal(EventKind.Done, HookEventMapper.MapClaude("Stop", null).Value, "stop->done");
            Assert.Equal(EventKind.Error, HookEventMapper.MapClaude("StopFailure", null).Value, "api error->error");
            Assert.True(HookEventMapper.MapClaude("SubagentStop", null) == null, "subagent ignored");
            Assert.True(HookEventMapper.MapClaude(null, null) == null, "null");
            foreach (var ev in HookEventMapper.ClaudeHookEvents)
                Assert.True(ev == "Notification" || HookEventMapper.MapClaude(ev, null) != null, "registered event maps: " + ev);
        }

        public static void TestCodexMappingHasNoErrorEvent()
        {
            Assert.Equal(EventKind.Done, HookEventMapper.MapCodex("Stop").Value, "stop");
            Assert.Equal(EventKind.Waiting, HookEventMapper.MapCodex("PermissionRequest").Value, "permission");
            foreach (var ev in HookEventMapper.CodexHookEvents)
                Assert.True(HookEventMapper.MapCodex(ev) != null, "registered event maps: " + ev);
            Assert.True(HookEventMapper.CodexHookEvents.All(e => HookEventMapper.MapCodex(e) != EventKind.Error), "no error mapping");
        }
    }

    public static class BoardTests
    {
        private static readonly DateTime T = new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);

        public static void TestPriorityAcrossSessions()
        {
            var b = new StatusBoard();
            Assert.Equal(PetStatus.Running, b.Effective(T), "no events = generic running");
            b.Apply(EventKind.Thinking, "s1", T, false);
            Assert.Equal(PetStatus.Thinking, b.Effective(T), "thinking");
            b.Apply(EventKind.Working, "s2", T, false);
            Assert.Equal(PetStatus.Working, b.Effective(T), "working beats thinking");
            b.Apply(EventKind.Waiting, "s1", T, false);
            Assert.Equal(PetStatus.Waiting, b.Effective(T), "waiting beats working");
            b.Apply(EventKind.Error, "s3", T, false);
            Assert.Equal(PetStatus.Error, b.Effective(T), "error beats all");
            b.Apply(EventKind.SessionEnd, "s3", T, false);
            b.Apply(EventKind.Working, "s1", T, false);
            Assert.Equal(PetStatus.Working, b.Effective(T), "after error session ends");
        }

        public static void TestDoneAndErrorExpire()
        {
            var b = new StatusBoard();
            b.Apply(EventKind.Working, "s", T, false);
            b.Apply(EventKind.Done, "s", T, false);
            Assert.Equal(PetStatus.Done, b.Effective(T.AddSeconds(5)), "done shown briefly");
            Assert.Equal(PetStatus.Running, b.Effective(T.AddSeconds(9)), "then idle");
            b.Apply(EventKind.Error, "s", T, false);
            Assert.Equal(PetStatus.Error, b.Effective(T.AddSeconds(20)), "error held");
            Assert.Equal(PetStatus.Running, b.Effective(T.AddSeconds(31)), "error expires");
        }

        public static void TestStaleWorkingFallsBackButWaitingHoldsLonger()
        {
            var b = new StatusBoard();
            b.Apply(EventKind.Working, "a", T, false);
            b.Apply(EventKind.Waiting, "b", T, false);
            b.Apply(EventKind.SessionEnd, "b", T, false);
            Assert.Equal(PetStatus.Running, b.Effective(T.AddMinutes(11)), "working without events for 10+ min -> idle");
            var w = new StatusBoard();
            w.Apply(EventKind.Waiting, "b", T, false);
            Assert.Equal(PetStatus.Waiting, w.Effective(T.AddMinutes(20)), "waiting persists");
            Assert.Equal(PetStatus.Running, w.Effective(T.AddMinutes(31)), "eventually stale");
        }

        public static void TestLateHookArrivalsAreDropped()
        {
            var b = new StatusBoard();
            Assert.True(b.Apply(EventKind.Working, "s", T, false, T), "working");
            Assert.True(b.Apply(EventKind.Done, "s", T.AddSeconds(1), false, T.AddSeconds(1)), "done");
            // PostToolUse hook process fired before Stop but its message arrives after it.
            Assert.True(!b.Apply(EventKind.Working, "s", T.AddSeconds(2), false, T.AddMilliseconds(900)), "late working dropped");
            Assert.Equal(PetStatus.Done, b.Effective(T.AddSeconds(2)), "still done");
            Assert.True(b.Apply(EventKind.SessionEnd, "s", T.AddSeconds(3), false, T.AddSeconds(3)), "end");
            Assert.True(!b.Apply(EventKind.Working, "s", T.AddSeconds(4), false, T.AddSeconds(2)), "late event cannot resurrect an ended session");
            Assert.Equal(0, b.SessionCount, "no session");
            Assert.True(b.Apply(EventKind.SessionStart, "s", T.AddSeconds(5), false, T.AddSeconds(5)), "resumed session later is fine");
        }

        public static void TestSimulatedDoesNotCountAsReal()
        {
            var b = new StatusBoard();
            b.Apply(EventKind.Working, "sim", T, true);
            Assert.True(!b.HasRealEvents, "simulated only");
            b.Apply(EventKind.Working, "x", T, false);
            Assert.True(b.HasRealEvents, "real seen");
        }
    }

    public static class RouterTests
    {
        private static readonly DateTime Start = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);

        private static List<AgentInstance> Live()
        {
            return new List<AgentInstance>
            {
                new AgentInstance { AgentType = "claude", Pid = 100, StartTime = Start },
                new AgentInstance { AgentType = "claude", Pid = 200, StartTime = Start.AddMinutes(5) },
                new AgentInstance { AgentType = "codex", Pid = 300, StartTime = Start },
                new AgentInstance { AgentType = "codex", Pid = 1, Simulated = true },
            };
        }

        private static AgentEvent Ev(string source, params int[] chain)
        {
            var e = new AgentEvent { Source = source, Kind = EventKind.Working };
            foreach (var p in chain) e.Chain.Add(new ProcRef(p, 0));
            return e;
        }

        public static void TestMatchesByAncestorAndType()
        {
            var live = Live();
            Assert.Equal(200, EventRouter.Match(Ev("claude", 9001, 9000, 200), live).Pid, "second claude instance");
            Assert.Equal(100, EventRouter.Match(Ev("claude", 9001, 100), live).Pid, "first claude instance");
        }

        public static void TestNeverCrossesToAnotherCharacter()
        {
            var live = Live();
            // A Claude Code CLI started from Codex's terminal: chain contains Codex's PID, but the source is claude.
            Assert.True(EventRouter.Match(Ev("claude", 9001, 300), live) == null, "claude event inside codex tree is not given to codex");
            Assert.True(EventRouter.Match(Ev("claude", 9001, 9000), live) == null, "no instance in chain -> unmatched");
            Assert.True(EventRouter.Match(Ev("gemini", 100), live) == null, "no gemini instance");
        }

        public static void TestRecycledPidIsRejected()
        {
            var live = Live();
            var e = new AgentEvent { Source = "claude", Kind = EventKind.Working };
            e.Chain.Add(new ProcRef(100, Start.AddHours(3).Ticks)); // a different process that now owns pid 100
            Assert.True(EventRouter.Match(e, live) == null, "start time mismatch");
            e.Chain[0] = new ProcRef(100, Start.AddMilliseconds(400).Ticks);
            Assert.Equal(100, EventRouter.Match(e, live).Pid, "within tolerance");
        }

        public static void TestSimulatedNeedsExplicitTarget()
        {
            var live = Live();
            var e = Ev("codex", 300);
            e.Simulated = true;
            Assert.True(EventRouter.Match(e, live) == null, "simulated without target is dropped");
            e.TargetPid = 1;
            Assert.True(EventRouter.Match(e, live).Simulated, "targets the simulated codex");
            e.TargetPid = 300;
            Assert.Equal(300, EventRouter.Match(e, live).Pid, "or a real one, explicitly");
        }
    }

    public static class HookConfigTests
    {
        private const string Existing = "{\r\n  \"model\": \"opus\",\r\n  \"hooks\": {\r\n    \"PreToolUse\": [ { \"matcher\": \"Bash\", \"hooks\": [ { \"type\": \"command\", \"command\": \"my-linter.sh\" } ] } ],\r\n    \"Stop\": [ { \"hooks\": [ { \"type\": \"command\", \"command\": \"notify-send done\" } ] } ]\r\n  },\r\n  \"permissions\": { \"allow\": [\"Bash(ls:*)\"] }\r\n}";
        private const string Cmd = "C:/Users/u/.agentpet/bin/AgentPetHook.exe hook --source claude";

        public static void TestInstallKeepsUserEntries()
        {
            var text = HookConfig.Install(Existing, HookEventMapper.ClaudeHookEvents, Cmd, true);
            var root = Json.ParseObject(text);
            Assert.Equal("opus", Json.Str(root, "model", null), "other settings kept");
            Assert.True(Json.Obj(root, "permissions") != null, "permissions kept");
            Assert.True(text.Contains("my-linter.sh") && text.Contains("notify-send done"), "user hooks kept");
            Assert.Equal(HookEventMapper.ClaudeHookEvents.Length, HookConfig.CountOurs(text), "one handler per event");
            Assert.True(text.Contains("\"async\": true"), "claude hooks are async");
            var pre = (System.Collections.IList)Json.Obj(root, "hooks")["PreToolUse"];
            Assert.Equal(2, pre.Count, "user group + ours");
        }

        public static void TestInstallIsIdempotentAndUninstallRestores()
        {
            var once = HookConfig.Install(Existing, HookEventMapper.ClaudeHookEvents, Cmd, true);
            var twice = HookConfig.Install(once, HookEventMapper.ClaudeHookEvents, Cmd, true);
            Assert.Equal(HookEventMapper.ClaudeHookEvents.Length, HookConfig.CountOurs(twice), "no duplicates");
            var removed = HookConfig.Uninstall(twice);
            Assert.Equal(0, HookConfig.CountOurs(removed), "ours removed");
            var a = Json.CreateSerializer().Serialize(Json.ParseObject(removed));
            var b = Json.CreateSerializer().Serialize(Json.ParseObject(Existing));
            Assert.Equal(b, a, "document equals the original after uninstall");
        }

        public static void TestEmptyFileAndCodexStyle()
        {
            var text = HookConfig.Install("", HookEventMapper.CodexHookEvents, "C:/x/AgentPetHook.exe hook --source codex", false);
            Assert.Equal(HookEventMapper.CodexHookEvents.Length, HookConfig.CountOurs(text), "codex hooks");
            Assert.True(text.Contains("commandWindows") && text.Contains("\"async\": true"), "codex style, async");
            Assert.True(!Json.ParseObject(HookConfig.Uninstall(text)).ContainsKey("hooks"), "empty hooks removed again");
        }

        public static void TestRefusesInvalidJson()
        {
            bool threw = false;
            try { HookConfig.Install("{ broken", HookEventMapper.CodexHookEvents, Cmd, false); }
            catch (Exception) { threw = true; }
            Assert.True(threw, "never overwrite a file we cannot parse");
        }

        public static void TestDshBundleEdit()
        {
            const string pkg = "{\"name\":\"dsh-profile-desktop\",\"dependencies\":{\"x\":\"link:D:/x\",\"agent-desktop-pet\":\"link:C:/p\"},\"dsh\":{\"profile\":{\"bundles\":[\"@deepseek-ai/dsh-base\",\"x\"]}}}";
            var added = SetupMain.EditBundles(pkg, true);
            Assert.True(added.Contains("\"@deepseek-ai/dsh-base\"") && added.Contains("\"agent-desktop-pet\""), "added, others kept");
            var again = SetupMain.EditBundles(added, true);
            Assert.Equal(added, again, "idempotent");
            var removed = SetupMain.EditBundles(added, false);
            Assert.True(!removed.Contains("agent-desktop-pet") && removed.Contains("\"x\""), "removed ours only");
        }

        public static void TestHookCommandHasNoSpacesOrQuotesWhenPossible()
        {
            var cmd = SetupMain.HookCommand("claude");
            Assert.True(cmd.EndsWith("AgentPetHook.exe hook --source claude"), cmd);
            Assert.True(!cmd.Contains("\\"), "forward slashes for bash");
        }
    }

    /// <summary>Real pipe + real AgentPetHook.exe processes, on a private pipe name (does not touch a running pet).</summary>
    public static class LiveEventTests
    {
        public static void TestChainOfThisProcessIncludesParent()
        {
            var me = Process.GetCurrentProcess();
            var chain = ProcessTree.Chain(me.Id, 32);
            Assert.True(chain.Count >= 2, "has parent");
            Assert.Equal(me.Id, chain[0].Pid, "self first");
            var start = me.StartTime.ToUniversalTime();
            Assert.True(Math.Abs((new DateTime(chain[0].StartUtcTicks, DateTimeKind.Utc) - start).TotalSeconds) < 1, "start time");
            Assert.True(chain.Zip(chain.Skip(1), (c, p) => p.StartUtcTicks == 0 || p.StartUtcTicks <= c.StartUtcTicks).All(x => x), "parents start earlier");
        }

        public static void TestPipeServerReceivesLines()
        {
            var name = "AgentPetTest." + Guid.NewGuid().ToString("N");
            var got = new List<string>();
            var signal = new ManualResetEvent(false);
            using (var server = new EventPipeServer(name, l => { lock (got) { got.Add(l); if (got.Count >= 3) signal.Set(); } }))
            {
                Thread.Sleep(100);
                for (int i = 0; i < 3; i++) Assert.True(EventPipe.SendTo(name, "line" + i, 1000), "send " + i);
                Assert.True(signal.WaitOne(3000), "received all");
            }
            Assert.Equal("line0,line1,line2", string.Join(",", got.OrderBy(x => x)), "content");
            Assert.True(!EventPipe.SendTo("AgentPetTest.nobody." + Guid.NewGuid().ToString("N"), "x", 200), "no server -> false, no exception");
        }

        public static void TestHookExeEndToEnd()
        {
            var exe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "AgentPetHook.exe");
            Assert.True(File.Exists(exe), "hook exe built");
            var name = "AgentPetTest." + Guid.NewGuid().ToString("N");
            var got = new List<AgentEvent>();
            var signal = new ManualResetEvent(false);
            using (new EventPipeServer(name, l => { var e = AgentEvent.FromWire(l); if (e != null) lock (got) { got.Add(e); signal.Set(); } }))
            {
                Thread.Sleep(100);
                const string secret = "PROMPT-SECRET-should-never-leave";
                var stdin = "{\"session_id\":\"sess-42\",\"hook_event_name\":\"UserPromptSubmit\",\"prompt\":\"" + secret + "\",\"cwd\":\"C:\\\\code\"}";
                var sw = Stopwatch.StartNew();
                int exit = RunHook(exe, "hook --source claude", stdin, name);
                Assert.Equal(0, exit, "exit code 0");
                Assert.True(signal.WaitOne(3000), "event received");
                var ev = got[0];
                Assert.Equal("claude", ev.Source, "source");
                Assert.Equal(EventKind.Thinking, ev.Kind, "kind");
                Assert.Equal("sess-42", ev.Session, "session");
                Assert.True(ev.Chain.Count >= 2 && ev.Chain[1].Pid == Process.GetCurrentProcess().Id, "chain reaches the parent (this test process)");
                Assert.True(!ev.ToWire().Contains(secret) && !ev.ToWire().Contains("code"), "prompt and cwd are not forwarded");
                Console.WriteLine("     hook round trip " + sw.ElapsedMilliseconds + " ms");

                // Ignored / garbage input still exits 0 quickly and sends nothing.
                signal.Reset();
                Assert.Equal(0, RunHook(exe, "hook --source claude", "{\"hook_event_name\":\"SubagentStop\"}", name), "ignored event exit 0");
                Assert.Equal(0, RunHook(exe, "hook --source claude", "garbage", name), "garbage exit 0");
                Assert.Equal(0, RunHook(exe, "hook --source nope", "{}", name), "bad source exit 0");
                Assert.True(!signal.WaitOne(500), "nothing sent for ignored input");
            }
            // Pet not running: must still return promptly.
            var sw2 = Stopwatch.StartNew();
            Assert.Equal(0, RunHook(exe, "hook --source codex", "{\"hook_event_name\":\"Stop\",\"session_id\":\"x\"}", "AgentPetTest.none." + Guid.NewGuid().ToString("N")), "no pet exit 0");
            Assert.True(sw2.ElapsedMilliseconds < 3000, "no pet: fast (" + sw2.ElapsedMilliseconds + " ms)");
        }

        private static int RunHook(string exe, string args, string stdin, string pipe)
        {
            var psi = new ProcessStartInfo(exe, args) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true };
            psi.EnvironmentVariables["AGENTPET_PIPE"] = pipe;
            using (var p = Process.Start(psi))
            {
                var w = new StreamWriter(p.StandardInput.BaseStream, new UTF8Encoding(false));
                w.Write(stdin);
                w.Close();
                var output = p.StandardOutput.ReadToEnd();
                Assert.True(p.WaitForExit(5000), "hook exits");
                Assert.Equal("", output, "hook prints nothing");
                return p.ExitCode;
            }
        }
    }
}

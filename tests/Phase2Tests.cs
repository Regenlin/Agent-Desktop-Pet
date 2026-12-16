using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using AgentPet.Core;

namespace AgentPet.Tests
{
    /// <summary>Antigravity hook payloads → pet states (only the fields we keep).</summary>
    public static class AntigravityMapTests
    {
        private static AntigravityHooks.Fields F(string ev, string conv = "c1", string root = "c1", string tool = null, string reason = null, bool? idle = null)
        {
            return new AntigravityHooks.Fields { HookEventName = ev, ConversationId = conv, RootConversationId = root, ToolName = tool, TerminationReason = reason, FullyIdle = idle };
        }

        public static void TestEventsMapToPetStates()
        {
            Assert.Equal(EventKind.SessionStart, AntigravityHooks.Map(F("SessionStart")).Value, "session start");
            Assert.Equal(EventKind.Thinking, AntigravityHooks.Map(F("PreInvocation")).Value, "model call -> thinking");
            Assert.Equal(EventKind.Thinking, AntigravityHooks.Map(F("PostInvocation")).Value, "after model call -> thinking");
            Assert.Equal(EventKind.Working, AntigravityHooks.Map(F("PreToolUse", tool: "run_command")).Value, "tool -> working");
            Assert.Equal(EventKind.Waiting, AntigravityHooks.Map(F("PreToolUse", tool: "ask_question")).Value, "ask_question -> waiting");
            Assert.Equal(EventKind.Working, AntigravityHooks.Map(F("PostToolUse")).Value, "after tool -> working");
            Assert.Equal(EventKind.Done, AntigravityHooks.Map(F("Stop", reason: "NO_TOOL_CALL", idle: true)).Value, "stop -> done");
            Assert.Equal(EventKind.Error, AntigravityHooks.Map(F("Stop", reason: "ERROR", idle: true)).Value, "stop error -> error");
            Assert.Equal(EventKind.Idle, AntigravityHooks.Map(F("Stop", reason: "USER_CANCELED", idle: true)).Value, "user cancel -> idle");
            Assert.Equal(EventKind.Working, AntigravityHooks.Map(F("Stop", reason: "NO_TOOL_CALL", idle: false)).Value, "background work still running");
            Assert.True(AntigravityHooks.Map(F("SomethingNew")) == null, "unknown event ignored");
        }

        public static void TestSubagentDoesNotDriveTwice()
        {
            Assert.True(AntigravityHooks.Map(F("PreToolUse", conv: "sub-1", root: "root-1")) == null, "subagent event ignored (root already shows the work)");
            var top = F("PreToolUse", conv: "root-1", root: "root-1");
            Assert.True(AntigravityHooks.Map(top) != null && top.SessionKey == "root-1", "root event keyed by root id");
            var old = F("PreToolUse", conv: "c9", root: null);
            Assert.True(!old.IsSubagent && old.SessionKey == "c9", "older builds without rootConversationId use conversationId");
        }

        public static void TestExtractKeepsOnlyNeededFields()
        {
            var payload = Json.ParseObject("{\"hookEventName\":\"PreToolUse\",\"conversationId\":\"a\",\"rootConversationId\":\"a\",\"modelName\":\"claude-sonnet-5\"," +
                "\"lastUserInput\":\"SECRET PROMPT\",\"transcriptPath\":\"C:/x/transcript.jsonl\",\"toolCall\":{\"id\":\"1\",\"name\":\"run_command\",\"args\":{\"cmd\":\"del *\"}}}");
            var f = AntigravityHooks.Extract(payload);
            Assert.Equal("claude-sonnet-5", f.ModelName, "model");
            Assert.Equal("run_command", f.ToolName, "tool name (local only)");
            var fields = typeof(AntigravityHooks.Fields).GetFields().Select(x => x.Name).ToList();
            Assert.True(!fields.Any(n => n.Contains("Input") || n.Contains("Args") || n.Contains("Path") || n.Contains("Result")), "no field for prompt / args / paths / results");
        }
    }

    public static class ModelRoleTests
    {
        public static void TestExplicitTable()
        {
            var t = ModelRoles.Defaults();
            Assert.Equal("gemini", ModelRoles.Resolve("gemini-3.6-flash-medium", t), "gemini");
            Assert.Equal("claude", ModelRoles.Resolve("claude-sonnet-4-6-thinking", t), "claude");
            Assert.Equal("claude", ModelRoles.Resolve("anthropic/claude-opus-5", t), "vendor prefix");
            Assert.Equal("codex", ModelRoles.Resolve("gpt-oss-120b-medium", t), "gpt");
            Assert.Equal("codex", ModelRoles.Resolve("o3-mini", t), "o-series");
            Assert.Equal("deepseek", ModelRoles.Resolve("DeepSeek-V4", t), "case-insensitive");
            Assert.True(ModelRoles.Resolve("llama-4", t) == null, "unknown model -> null (host keeps it)");
            Assert.True(ModelRoles.Resolve("gptx", t) == null, "prefix must end at a word boundary");
            Assert.True(ModelRoles.Resolve("<script>", t) == null, "garbage dropped");
            Assert.True(ModelNames.Sanitize("model with spaces") == "model-with-spaces" && ModelNames.Sanitize("a<b") == null && ModelNames.Sanitize(new string('a', 81)) == null, "sanitize");
        }
    }

    /// <summary>Identity vs character: shared Gemini character, model-driven characters, delegated sessions.</summary>
    public static class PresenceTests
    {
        private static readonly DateTime T0 = new DateTime(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);

        private static AgentInstance Inst(string type, int pid) { return new AgentInstance { AgentType = type, RuleId = type, Pid = pid, StartTime = T0 }; }

        public static void TestGeminiAndAntigravityShareOneCharacter()
        {
            var hub = new PresenceHub();
            var gem = Inst("gemini", 10); var ag = Inst("antigravity", 20);
            var c1 = hub.InstanceAppeared(gem);
            Assert.Equal(1, c1.Created.Count, "gemini creates the character");
            var c2 = hub.InstanceAppeared(ag);
            Assert.Equal(0, c2.Created.Count, "antigravity joins it, no second Gemini");
            Assert.Equal(1, hub.Avatars.Count(), "one character on the desktop");
            Assert.True(hub.AvatarOfInstance(gem.Key) == hub.AvatarOfInstance(ag.Key), "same avatar");
            Assert.Equal("gemini", hub.AvatarOfInstance(ag.Key).Role, "shows Gemini");

            // Antigravity session state lives under its own board key.
            var d = hub.Drive("antigravity", ag.Key, "conv-1", "gemini", "gemini-3.6-flash", EventKind.Working, T0, null, false);
            Assert.Equal("antigravity/conv-1", d.Applies[0].BoardKey, "board key separated from gemini's own");

            // Closing Gemini keeps the character for Antigravity; Antigravity's session survives.
            var c3 = hub.InstanceExited(gem);
            Assert.Equal(0, c3.Removed.Count, "still shown");
            Assert.Equal(1, c3.PrimaryChanged.Count, "primary now antigravity");
            Assert.True(!c3.Applies.Any(), "Antigravity's session is not cleared by Gemini exiting");
            // Closing Antigravity ends its session and removes the character.
            var c4 = hub.InstanceExited(ag);
            Assert.Equal(1, c4.Removed.Count, "gone with the last member");
        }

        public static void TestClosingAntigravityKeepsGemini()
        {
            var hub = new PresenceHub();
            var gem = Inst("gemini", 10); var ag = Inst("antigravity", 20);
            hub.InstanceAppeared(ag); hub.InstanceAppeared(gem);
            hub.Drive("antigravity", ag.Key, "conv-1", "gemini", null, EventKind.Working, T0, null, false);
            var ch = hub.InstanceExited(ag);
            Assert.Equal(0, ch.Removed.Count, "Gemini app still running: character stays");
            Assert.True(ch.Applies.Any(x => x.BoardKey == "antigravity/conv-1" && x.Kind == EventKind.SessionEnd), "only Antigravity's own state is cleared");
            Assert.Equal(1, hub.Avatars.Count(), "one character");
        }

        public static void TestModelSwitchMovesWorkToMatchingCharacter()
        {
            var hub = new PresenceHub();
            var ag = Inst("antigravity", 20);
            var host = hub.InstanceAppeared(ag).Created[0];
            // Gemini model: shared character only, nothing new.
            var a = hub.Drive("antigravity", ag.Key, "c", "gemini", "gemini-3.6-pro", EventKind.Thinking, T0, null, false);
            Assert.Equal(0, a.Created.Count, "gemini model reuses the host character");
            Assert.Equal(host.Key, a.Applies[0].AvatarKey, "host shows it");
            // Switch to Claude: a Claude character is summoned and takes over; the host ends this work.
            var b = hub.Drive("antigravity", ag.Key, "c", "gemini", "claude-sonnet-5", EventKind.Working, T0.AddSeconds(5), null, false);
            Assert.Equal(1, b.Created.Count, "Claude summoned");
            Assert.Equal("claude", b.Created[0].Role, "claude role");
            Assert.True(b.Applies.Any(x => x.AvatarKey == host.Key && x.Kind == EventKind.SessionEnd), "host ends this session");
            Assert.True(b.Applies.Any(x => x.AvatarKey == b.Created[0].Key && x.Kind == EventKind.Working), "Claude shows working");
            // An event without modelName keeps the current character (no guessing).
            var c = hub.Drive("antigravity", ag.Key, "c", "gemini", null, EventKind.Done, T0.AddSeconds(9), null, false);
            Assert.Equal(b.Created[0].Key, c.Applies.Single().AvatarKey, "still Claude");
            // Switch back to Gemini: Claude (summoned only for this) leaves, host takes it.
            var dd = hub.Drive("antigravity", ag.Key, "c", "gemini", "gemini-3.6-flash", EventKind.Working, T0.AddSeconds(12), null, false);
            Assert.Equal(1, dd.Removed.Count, "summoned Claude leaves");
            Assert.Equal(host.Key, dd.Applies.Last().AvatarKey, "host works again");
        }

        public static void TestUnknownModelFallsBackToHost()
        {
            var hub = new PresenceHub();
            var ag = Inst("antigravity", 20);
            var host = hub.InstanceAppeared(ag).Created[0];
            var ch = hub.Drive("antigravity", ag.Key, "c", "gemini", "mystery-model-9", EventKind.Working, T0, null, false);
            Assert.Equal(0, ch.Created.Count, "no guessing");
            Assert.Equal(host.Key, ch.Applies[0].AvatarKey, "shared Gemini character works");
        }

        public static void TestDelegatedWorkOnExistingClaudeIsSeparate()
        {
            var hub = new PresenceHub();
            var claude = Inst("claude", 30); var ag = Inst("antigravity", 20);
            var claudeAv = hub.InstanceAppeared(claude).Created[0];
            hub.InstanceAppeared(ag);
            var ch = hub.Drive("antigravity", ag.Key, "c", "gemini", "claude-opus-5", EventKind.Working, T0, null, false);
            Assert.Equal(0, ch.Created.Count, "no duplicate Claude");
            Assert.Equal(claudeAv.Key, ch.Applies[0].AvatarKey, "the existing Claude character shows it");
            Assert.Equal("antigravity/c", ch.Applies[0].BoardKey, "own board key: Claude's own sessions are untouched");
            // Antigravity finishing/closing only removes its session; the Claude app's character stays.
            var ex = hub.InstanceExited(ag);
            Assert.True(ex.Applies.All(x => x.BoardKey == "antigravity/c"), "only the delegated session ends");
            Assert.Equal(0, ex.Removed.Count(a => a.Key == claudeAv.Key), "Claude stays");
        }

        public static void TestSummonedCharacterLeavesAfterLinger()
        {
            var hub = new PresenceHub();
            var ch = hub.Drive("antigravity", "", "c", "gemini", "deepseek-v4", EventKind.Working, T0, null, false);
            var av = ch.Created.Single();
            Assert.Equal("deepseek", av.Role, "summoned even with no Antigravity process detected (CLI)");
            hub.Drive("antigravity", "", "c", "gemini", null, EventKind.Done, T0.AddSeconds(10), null, false);
            Assert.Equal(0, hub.Tick(T0.AddSeconds(25)).Removed.Count, "still showing done");
            var t = hub.Tick(T0.AddSeconds(31));
            Assert.Equal(1, t.Removed.Count, "leaves after done + linger");
        }

        public static void TestRealProcessJoinsSummonedCharacter()
        {
            var hub = new PresenceHub();
            var av = hub.Drive("dialog-test", "dialog", "s1", "codex", null, EventKind.Working, T0, null, false).Created.Single();
            var codex = Inst("codex", 40);
            var ch = hub.InstanceAppeared(codex);
            Assert.Equal(0, ch.Created.Count, "no second Codex");
            Assert.Equal(av.Key, hub.AvatarOfInstance(codex.Key).Key, "joins the summoned one");
            Assert.Equal(1, ch.PrimaryChanged.Count, "identity refreshed");
        }

        public static void TestSimulatedAndRealNeverMix()
        {
            var hub = new PresenceHub();
            hub.InstanceAppeared(Inst("gemini", 10));
            var sim = new AgentInstance { AgentType = "antigravity", RuleId = "simulated", Pid = 1, StartTime = T0, Simulated = true };
            Assert.Equal(1, hub.InstanceAppeared(sim).Created.Count, "simulated antigravity does not join the real Gemini");
        }

        public static void TestReactionFindsSession()
        {
            var hub = new PresenceHub();
            var ag = Inst("antigravity", 20);
            hub.InstanceAppeared(ag);
            hub.Drive("antigravity", ag.Key, "old", "gemini", null, EventKind.Working, T0, null, false);
            hub.Drive("antigravity", ag.Key, "new", "gemini", null, EventKind.Working, T0.AddSeconds(5), null, false);
            Assert.Equal("new", hub.FindForReaction("antigravity", ag.Key, null).Session, "latest session when no id given");
            Assert.Equal("old", hub.FindForReaction("antigravity", ag.Key, "old").Session, "named session");
            Assert.True(hub.FindForReaction("antigravity", ag.Key, "gone") == null, "unknown session -> null");
        }
    }

    public static class ReactionGateTests
    {
        private static readonly DateTime T0 = new DateTime(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);

        public static void TestWhitelistRateLimitAndRealStates()
        {
            var g = new ReactionGate();
            Assert.Equal(ReactionGate.Verdict.UnknownAction, g.Check("rm -rf", "s", T0, PetStatus.Working, T0), "not whitelisted");
            Assert.Equal(ReactionGate.Verdict.UnknownAction, g.Check("idle_sleep", "s", T0, PetStatus.Working, T0), "raw animation names refused");
            Assert.Equal(ReactionGate.Verdict.NoSession, g.Check("wave", "s", null, PetStatus.Working, T0), "no session");
            Assert.Equal(ReactionGate.Verdict.StaleSession, g.Check("wave", "s", T0, PetStatus.Working, T0.AddMinutes(6)), "stale session");
            Assert.Equal(ReactionGate.Verdict.Blocked, g.Check("wave", "s", T0, PetStatus.Waiting, T0), "never over waiting");
            Assert.Equal(ReactionGate.Verdict.Blocked, g.Check("wave", "s", T0, PetStatus.Error, T0), "never over error");
            Assert.Equal(ReactionGate.Verdict.Play, g.Check("wave", "s", T0, PetStatus.Working, T0), "ok");
            Assert.Equal(ReactionGate.Verdict.TooSoon, g.Check("cheer", "s", T0, PetStatus.Working, T0.AddSeconds(2)), "min interval");
            Assert.Equal(ReactionGate.Verdict.Duplicate, g.Check("wave", "s", T0, PetStatus.Working, T0.AddSeconds(10)), "same action dedupe");
            Assert.Equal(ReactionGate.Verdict.Play, g.Check("cheer", "s", T0, PetStatus.Working, T0.AddSeconds(10)), "other action later ok");
            Assert.Equal(ReactionGate.Verdict.Play, g.Check("wave", "other", T0, PetStatus.Working, T0.AddSeconds(10)), "other session independent");
            Assert.Equal(ReactionGate.Verdict.Play, g.Check("bounce", "s", T0.AddSeconds(30), PetStatus.Working, T0.AddSeconds(30)), "3rd");
            Assert.Equal(ReactionGate.Verdict.Play, g.Check("ponder", "s", T0.AddSeconds(40), PetStatus.Working, T0.AddSeconds(40)), "4th");
            Assert.Equal(ReactionGate.Verdict.TooMany, g.Check("look_around", "s", T0.AddSeconds(50), PetStatus.Working, T0.AddSeconds(50)), "max 4 per minute");
        }

        public static void TestWireRejectsUnknownReaction()
        {
            Assert.True(AgentEvent.FromWire("{\"v\":1,\"source\":\"antigravity\",\"kind\":\"react\",\"action\":\"walk_left\"}") == null, "animation names are not actions");
            Assert.True(AgentEvent.FromWire("{\"v\":1,\"source\":\"antigravity\",\"kind\":\"react\"}") == null, "missing action");
            var ok = AgentEvent.FromWire("{\"v\":1,\"source\":\"antigravity\",\"kind\":\"react\",\"action\":\"celebrate\",\"model\":\"a<b\"}");
            Assert.True(ok != null && ok.Action == "celebrate" && ok.Model == null, "valid action; bad model text dropped");
        }
    }

    public static class McpTests
    {
        public static void TestProtocolAndWhitelist()
        {
            var sent = new List<string>();
            var s = new McpPetServer((a, c) => { sent.Add(a + "|" + c); return true; });
            var init = Json.ParseObject(s.Handle("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\",\"capabilities\":{}}}"));
            Assert.Equal("2025-06-18", Json.Str(Json.Obj(init, "result"), "protocolVersion", null), "echo protocol version");
            Assert.True(s.Handle("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}") == null, "notification: no reply");
            var list = s.Handle("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\"}");
            Assert.True(list.Contains("pet_react") && list.Contains("celebrate") && !list.Contains("idle_sleep"), "one tool, whitelisted enum");

            var ok = s.Handle("{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"pet_react\",\"arguments\":{\"action\":\"wave\",\"conversation_id\":\"abc-1\"}}}");
            Assert.True(ok.Contains("\"isError\":false"), "valid call ok");
            Assert.Equal("wave|abc-1", sent.Single(), "only action + id forwarded");

            var bad = s.Handle("{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"tools/call\",\"params\":{\"name\":\"pet_react\",\"arguments\":{\"action\":\"powershell\"}}}");
            Assert.True(bad.Contains("\"isError\":true"), "unknown action refused");
            var extra = s.Handle("{\"jsonrpc\":\"2.0\",\"id\":5,\"method\":\"tools/call\",\"params\":{\"name\":\"pet_react\",\"arguments\":{\"action\":\"wave\",\"text\":\"say hi\"}}}");
            Assert.True(extra.Contains("\"isError\":true"), "free text refused");
            var conv = s.Handle("{\"jsonrpc\":\"2.0\",\"id\":6,\"method\":\"tools/call\",\"params\":{\"name\":\"pet_react\",\"arguments\":{\"action\":\"cheer\",\"conversation_id\":\"a b; rm\"}}}");
            Assert.Equal("cheer|", sent.Last(), "odd conversation id dropped, not forwarded");
            Assert.True(s.Handle("{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"resources/list\"}").Contains("-32601"), "nothing else offered");
            Assert.Equal(2, sent.Count, "refused calls never reach the pet");
        }

        public static void TestMcpExeEndToEnd()
        {
            var exe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "AgentPetMcp.exe");
            if (!File.Exists(exe)) exe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "bin", "AgentPetMcp.exe");
            Assert.True(File.Exists(exe), "mcp exe built");
            var name = "AgentPetTest." + Guid.NewGuid().ToString("N");
            var got = new List<AgentEvent>();
            var signal = new ManualResetEvent(false);
            using (new EventPipeServer(name, l => { var e = AgentEvent.FromWire(l); if (e != null) lock (got) { got.Add(e); signal.Set(); } }))
            {
                Thread.Sleep(100);
                var psi = new ProcessStartInfo(exe, "--source antigravity") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true };
                psi.EnvironmentVariables["AGENTPET_PIPE"] = name;
                using (var p = Process.Start(psi))
                {
                    var input = new StreamWriter(p.StandardInput.BaseStream, new UTF8Encoding(false)) { NewLine = "\n" };
                    input.WriteLine("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\"}}");
                    input.WriteLine("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"pet_react\",\"arguments\":{\"action\":\"celebrate\"}}}");
                    input.Flush();
                    var l1 = p.StandardOutput.ReadLine();
                    var l2 = p.StandardOutput.ReadLine();
                    input.Close();
                    Assert.True(p.WaitForExit(3000), "exits when stdin closes");
                    Assert.True(l1.Contains("agent-desktop-pet") && l2.Contains("\"ok\""), "replies");
                }
                Assert.True(signal.WaitOne(3000), "event received");
                var ev = got[0];
                Assert.Equal(EventKind.React, ev.Kind, "react");
                Assert.Equal("celebrate", ev.Action, "action");
                Assert.True(ev.Chain.Count >= 2 && ev.Chain[1].Pid == Process.GetCurrentProcess().Id, "chain reaches the parent (Antigravity in real use)");
            }
        }
    }

    public static class AntigravityConfigTests
    {
        private const string UserHooks = "{\"lint\":{\"PostToolUse\":[{\"matcher\":\"write_file\",\"hooks\":[{\"type\":\"command\",\"command\":\"./lint.sh\"}]}]}}";

        public static void TestInstallKeepsUserHooksAndIsIdempotent()
        {
            var once = AntigravityConfig.InstallHooks(UserHooks, @"C:\Users\me\.agentpet\bin\AgentPetHook.exe");
            var twice = AntigravityConfig.InstallHooks(once, @"C:\Users\me\.agentpet\bin\AgentPetHook.exe");
            Assert.Equal(once, twice, "re-install changes nothing");
            var root = Json.ParseObject(twice);
            Assert.True(root.ContainsKey("lint"), "user hook kept");
            var ours = Json.Obj(root, AntigravityConfig.EntryName);
            foreach (var ev in AntigravityHooks.Events) Assert.True(ours.ContainsKey(ev), "event " + ev);
            Assert.True(twice.Contains("hook --source antigravity") && twice.Contains("\"timeout\": 5"), "command + short timeout");
            var back = Json.ParseObject(AntigravityConfig.UninstallHooks(twice));
            Assert.True(back.ContainsKey("lint") && !back.ContainsKey(AntigravityConfig.EntryName), "uninstall removes only ours");
            Assert.Equal(Norm(UserHooks), Norm(AntigravityConfig.UninstallHooks(twice)), "back to the user's content");
            Assert.True(AntigravityConfig.HooksInstalled(twice) && !AntigravityConfig.HooksInstalled(UserHooks), "detects install");
            Assert.True(AntigravityConfig.Quote(@"C:\a b\x.exe") == "\"C:\\a b\\x.exe\"", "paths with spaces are quoted for cmd");
        }

        public static void TestMcpConfigKeepsOtherServers()
        {
            const string user = "{\"mcpServers\":{\"github\":{\"command\":\"npx\",\"args\":[\"-y\",\"x\"],\"env\":{\"TOKEN\":\"abc\"}}}}";
            var a = AntigravityConfig.InstallMcp(user, @"C:\p\AgentPetMcp.exe");
            Assert.Equal(a, AntigravityConfig.InstallMcp(a, @"C:\p\AgentPetMcp.exe"), "idempotent");
            Assert.True(a.Contains("github") && a.Contains("TOKEN") && a.Contains("pet_react"), "others kept, tool limited to pet_react");
            Assert.Equal(Norm(user), Norm(AntigravityConfig.UninstallMcp(a)), "uninstall restores");
            Assert.True(AntigravityConfig.McpInstalled(a) && !AntigravityConfig.McpInstalled(user), "detect");
            Assert.True(AntigravityConfig.InstallMcp("", "x.exe").Contains("mcpServers"), "empty file (as Antigravity ships it) works");
            bool threw = false;
            try { AntigravityConfig.InstallMcp("{broken", "x.exe"); } catch (Exception) { threw = true; }
            Assert.True(threw, "unreadable file is never overwritten");
        }

        public static void TestSetupExeUsesTempConfigWithBackups()
        {
            var setup = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "AgentPetSetup.exe");
            Assert.True(File.Exists(setup), "setup exe built");
            var dir = Path.Combine(Path.GetTempPath(), "agentpet-ag-" + Guid.NewGuid().ToString("N"));
            var home = Path.Combine(dir, "home");
            Directory.CreateDirectory(Path.Combine(dir, "config"));
            File.WriteAllText(Path.Combine(dir, "config", "hooks.json"), UserHooks);
            File.WriteAllText(Path.Combine(dir, "config", "mcp_config.json"), "");
            try
            {
                Assert.Equal(0, RunSetup(setup, "install antigravity", dir, home), "install ok");
                var hooks = File.ReadAllText(Path.Combine(dir, "config", "hooks.json"));
                Assert.True(hooks.Contains("lint") && hooks.Contains(AntigravityConfig.EntryName), "installed into the temp config only");
                Assert.True(Directory.GetFiles(Path.Combine(dir, "config"), "hooks.json.agentpet-backup-*").Length == 1, "backup made");
                Assert.Equal(0, RunSetup(setup, "install antigravity", dir, home), "re-install ok");
                Assert.Equal(0, RunSetup(setup, "uninstall antigravity", dir, home), "uninstall ok");
                Assert.Equal(Norm(UserHooks), Norm(File.ReadAllText(Path.Combine(dir, "config", "hooks.json"))), "user hooks back as they were");
                Assert.True(!File.ReadAllText(Path.Combine(dir, "config", "mcp_config.json")).Contains(AntigravityConfig.EntryName), "mcp entry gone");
            }
            finally { try { Directory.Delete(dir, true); } catch (Exception) { } }
        }

        private static int RunSetup(string exe, string args, string agDir, string home)
        {
            var psi = new ProcessStartInfo(exe, args) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            psi.EnvironmentVariables["AGENTPET_GEMINI_CONFIG_DIR"] = Path.Combine(agDir, "config");
            psi.EnvironmentVariables["AGENTPET_HOME"] = home;   // the hook/mcp exes are copied under this temp folder
            using (var p = Process.Start(psi))
            {
                p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd();
                p.WaitForExit(20000);
                return p.ExitCode;
            }
        }

        private static string Norm(string json) { return Json.CreateSerializer().Serialize(Json.ParseObject(json)); }
    }

    public static class AntigravityHookExeTests
    {
        public static void TestHookForwardsOnlyStateFields()
        {
            var exe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "AgentPetHook.exe");
            var name = "AgentPetTest." + Guid.NewGuid().ToString("N");
            var lines = new List<string>();
            var signal = new ManualResetEvent(false);
            using (new EventPipeServer(name, l => { lock (lines) { lines.Add(l); signal.Set(); } }))
            {
                Thread.Sleep(100);
                const string secret = "TOP-SECRET-PROMPT";
                var payload = "{\"hookEventName\":\"PreToolUse\",\"conversationId\":\"conv-7\",\"rootConversationId\":\"conv-7\",\"modelName\":\"claude-sonnet-5\"," +
                              "\"lastUserInput\":\"" + secret + "\",\"cwd\":\"C:\\\\proj\",\"transcriptPath\":\"C:\\\\t.jsonl\",\"workspacePaths\":[\"C:\\\\proj\"]," +
                              "\"toolCall\":{\"id\":\"1\",\"name\":\"run_command\",\"args\":{\"CommandLine\":\"type secrets.txt\"}},\"stepIdx\":3}";
                string stdout;
                int exit = Run(exe, payload, name, out stdout);
                Assert.Equal(0, exit, "exit 0");
                Assert.Equal("{}", stdout, "answers {} = no opinion; never changes Antigravity's decision");
                Assert.True(signal.WaitOne(3000), "event sent");
                var line = lines[0];
                var e = AgentEvent.FromWire(line);
                Assert.Equal("antigravity", e.Source, "source");
                Assert.Equal(EventKind.Working, e.Kind, "kind");
                Assert.Equal("conv-7", e.Session, "root conversation id");
                Assert.Equal("claude-sonnet-5", e.Model, "model id");
                foreach (var bad in new[] { secret, "proj", "secrets", "run_command", "t.jsonl" })
                    Assert.True(!line.Contains(bad), "not forwarded: " + bad);

                signal.Reset();
                var sub = "{\"hookEventName\":\"PreToolUse\",\"conversationId\":\"sub\",\"rootConversationId\":\"conv-7\",\"modelName\":\"x\"}";
                Assert.Equal(0, Run(exe, sub, name, out stdout), "subagent exit 0");
                Assert.True(!signal.WaitOne(500), "subagent sends nothing");
            }
            var sw = Stopwatch.StartNew();
            string o2;
            Assert.Equal(0, Run(exe, "{\"hookEventName\":\"Stop\",\"conversationId\":\"x\",\"fullyIdle\":true}", "AgentPetTest.none." + Guid.NewGuid().ToString("N"), out o2), "pet absent exit 0");
            Assert.True(sw.ElapsedMilliseconds < 3000, "pet absent: fast");
            Assert.Equal("{}", o2, "still answers {}");
        }

        private static int Run(string exe, string stdin, string pipe, out string stdout)
        {
            var psi = new ProcessStartInfo(exe, "hook --source antigravity") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true };
            psi.EnvironmentVariables["AGENTPET_PIPE"] = pipe;
            using (var p = Process.Start(psi))
            {
                var w = new StreamWriter(p.StandardInput.BaseStream, new UTF8Encoding(false));
                w.Write(stdin); w.Close();
                stdout = p.StandardOutput.ReadToEnd();
                p.WaitForExit(5000);
                return p.ExitCode;
            }
        }
    }

    public static class Phase2SettingsTests
    {
        public static void TestOldSettingsGainAntigravityRule()
        {
            var s = PetSettings.CreateDefault();
            s.Rules.RemoveAll(r => r.RuleId == "antigravity-app");
            s.Rules[0].Enabled = false;    // a user's own edit
            s.Version = 3;
            s.SharedRoles = null; s.ModelRoleMap = null;
            s.Normalize();
            Assert.True(s.Rules.Any(r => r.RuleId == "antigravity-app"), "rule added");
            Assert.True(!s.Rules[0].Enabled, "user edit kept");
            Assert.Equal("gemini", s.SharedRoles["antigravity"], "shared role default");
            Assert.True(s.ModelRoleMap.Count > 0, "model table default");
            Assert.Equal(PetSettings.CurrentVersion, s.Version, "version");
            Assert.Equal(60, s.ChatNudgeMinutes, "old settings get the new nudge default");
        }

        public static void TestAntigravityProcessRule()
        {
            var t = new DateTime(2026, 12, 15, 10, 0, 0);
            var app = @"C:\Users\me\AppData\Local\Programs\antigravity\Antigravity.exe";
            var snap = new List<ProcessInfo>
            {
                new ProcessInfo(100, 1, "Antigravity.exe", app, "\"" + app + "\"", t),
                new ProcessInfo(101, 100, "Antigravity.exe", app, "\"" + app + "\" --type=renderer", t.AddSeconds(1)),
                new ProcessInfo(102, 100, "language_server.exe", @"C:\Users\me\AppData\Local\Programs\antigravity\resources\bin\language_server.exe", "x", t.AddSeconds(2)),
                new ProcessInfo(200, 1, "Gemini.exe", @"C:\Users\me\AppData\Local\Google\Gemini\app-1.27.4\Gemini.exe", "x", t),
            };
            var found = ProcessMatcher.FindMainInstances(snap, DefaultRules.Create());
            Assert.Equal(1, found.Count(i => i.AgentType == "antigravity"), "one Antigravity instance");
            Assert.Equal(100, found.Single(i => i.AgentType == "antigravity").Pid, "main process");
            Assert.Equal(1, found.Count(i => i.AgentType == "gemini"), "Gemini detected separately");
        }
    }
}

using System;
using System.Collections.Generic;
using AgentPet.Core;

namespace AgentPet.Tests
{
    /// <summary>
    /// Regression: Codex starts hooks through a helper process that exits at once, so the hook's process chain
    /// stops at a dead parent and no Codex instance can be found in it (seen live: "hook#19692 &lt; #115952(gone)").
    /// </summary>
    public static class OrphanRoutingTests
    {
        private static readonly DateTime Start = new DateTime(2026, 12, 14, 7, 51, 57, DateTimeKind.Utc);

        private static AgentInstance Codex(int pid) { return new AgentInstance { AgentType = "codex", Pid = pid, StartTime = Start }; }
        private static AgentInstance Claude(int pid) { return new AgentInstance { AgentType = "claude", Pid = pid, StartTime = Start }; }

        private static AgentEvent Orphan(string source, string session)
        {
            var e = new AgentEvent { Source = source, Kind = EventKind.Working, Session = session, Orphaned = true };
            e.Chain.Add(new ProcRef(19692, 0));
            e.Chain.Add(new ProcRef(115952, 0));
            return e;
        }

        public static void TestOrphanedCodexEventGoesToTheOnlyCodex()
        {
            var live = new List<AgentInstance> { Claude(100), Codex(20360), new AgentInstance { AgentType = "codex", Pid = 1, Simulated = true } };
            var m = EventRouter.Match(Orphan("codex", "s1"), live);
            Assert.True(m != null && m.Pid == 20360, "routed to the single real Codex (simulated ones don't count)");
        }

        public static void TestOrphanedEventWithTwoInstancesIsDropped()
        {
            var live = new List<AgentInstance> { Codex(20360), Codex(30000) };
            Assert.True(EventRouter.Match(Orphan("codex", "s1"), live) == null, "ambiguous: never guess between instances");
        }

        public static void TestOrphanNeverCrossesToAnotherCharacter()
        {
            var live = new List<AgentInstance> { Claude(100) };
            Assert.True(EventRouter.Match(Orphan("codex", "s1"), live) == null, "a codex event never goes to claude");
        }

        public static void TestAChainThatSimplyEndsIsNotGuessed()
        {
            var live = new List<AgentInstance> { Codex(20360) };
            var e = Orphan("codex", "s1");
            e.Orphaned = false;   // the chain reached a system process: really not from this Codex
            Assert.True(EventRouter.Match(e, live) == null, "only orphaned chains fall back");
        }

        public static void TestSessionStaysWithTheInstanceItWasTracedTo()
        {
            var sessions = new Dictionary<string, string>();
            var a = Codex(20360); var b = Codex(30000);
            var traced = new AgentEvent { Source = "codex", Kind = EventKind.Thinking, Session = "s9" };
            traced.Chain.Add(new ProcRef(5, 0)); traced.Chain.Add(new ProcRef(30000, 0));
            Assert.Equal(30000, EventRouter.Match(traced, new[] { a, b }, sessions).Pid, "traced by chain");
            // Later orphaned events of the same session go to the same instance even with two Codex running.
            Assert.Equal(30000, EventRouter.Match(Orphan("codex", "s9"), new[] { a, b }, sessions).Pid, "remembered session");
            Assert.True(EventRouter.Match(Orphan("codex", "other"), new[] { a, b }, sessions) == null, "unknown session still dropped");
        }

        public static void TestOrphanFlagSurvivesTheWire()
        {
            var e = Orphan("codex", "s1");
            e.TimeUtc = DateTime.UtcNow;
            var back = AgentEvent.FromWire(e.ToWire());
            Assert.True(back.Orphaned, "orphan flag round trip");
            e.Orphaned = false;
            Assert.True(!AgentEvent.FromWire(e.ToWire()).Orphaned, "absent by default");
        }

        public static void TestCodexHookOptionsAvoidCodexWarnings()
        {
            int t; bool a;
            HookConfig.Options("SessionEnd", false, out t, out a);
            Assert.True(t <= 3 && !a, "Codex SessionEnd: ≤3 s, synchronous");
            HookConfig.Options("Interrupt", false, out t, out a);
            Assert.True(t <= 3 && a, "Codex Interrupt: ≤3 s");
            HookConfig.Options("PreToolUse", false, out t, out a);
            Assert.True(t == 10 && a, "other Codex hooks unchanged");
            HookConfig.Options("SessionEnd", true, out t, out a);
            Assert.True(t == 10 && a, "Claude unchanged");
            var json = HookConfig.Install("", new[] { "SessionEnd" }, "AgentPetHook.exe hook --source codex", false);
            Assert.True(json.Contains("\"timeout\": 3") || json.Contains("\"timeout\":3"), "written timeout 3: " + json);
            Assert.True(!json.Contains("async"), "no async on SessionEnd");
        }
    }
}

using System;
using System.Collections.Generic;
using AgentPet.Core;

namespace AgentPet.Tests
{
    public static class NudgeTests
    {
        private static NudgePlanner.Candidate C(string id, DateTime last, DateTime? nudge = null, bool reach = true, bool pet = true, bool busy = false)
        {
            return new NudgePlanner.Candidate { Id = id, LastFromUser = last, LastNudge = nudge, Reachable = reach, HasCharacter = pet, Busy = busy };
        }

        public static void TestAsksAfterAQuietHour()
        {
            var now = new DateTime(2026, 12, 15, 22, 0, 0);
            var p = new NudgePlanner { IntervalMinutes = 60 };
            Assert.True(p.Pick(new[] { C("codex", now.AddMinutes(-30)) }, now, 5) == null, "not yet: only 30 min");
            Assert.Equal("codex", p.Pick(new[] { C("codex", now.AddMinutes(-61)) }, now, 5), "an hour without a task: she asks");
        }

        public static void TestOnlyWhenSheCanReallyTakeOne()
        {
            var now = new DateTime(2026, 12, 15, 22, 0, 0);
            var old = now.AddHours(-3);
            Assert.True(new NudgePlanner().Pick(new[] { C("claude", old, null, false) }, now, 5) == null, "not connected (e.g. not logged in)");
            Assert.True(new NudgePlanner().Pick(new[] { C("claude", old, null, true, false) }, now, 5) == null, "her character isn't on the desktop");
            Assert.True(new NudgePlanner().Pick(new[] { C("claude", old, null, true, true, true) }, now, 5) == null, "busy with a task");
            Assert.True(new NudgePlanner().Pick(new[] { C("claude", old) }, now, 600) == null, "you are away from the computer");
            Assert.True(new NudgePlanner { IntervalMinutes = 0 }.Pick(new[] { C("claude", old) }, now, 5) == null, "turned off");
        }

        public static void TestOncePerQuietSpellAndOneAtATime()
        {
            var now = new DateTime(2026, 12, 15, 22, 0, 0);
            var p = new NudgePlanner { IntervalMinutes = 60 };
            var asked = now.AddMinutes(-10);
            Assert.True(p.Pick(new[] { C("codex", now.AddHours(-2), asked) }, now, 5) == null, "she already asked this quiet spell");
            Assert.Equal("codex", p.Pick(new[] { C("codex", now.AddHours(-5), now.AddHours(-3.1)) }, now, 5), "asks again only after 3x the interval");
            Assert.True(p.Pick(new[] { C("claude", now.AddHours(-2)) }, now.AddMinutes(1), 5) == null, "one ask every few minutes across characters");
            Assert.Equal("claude", p.Pick(new[] { C("claude", now.AddHours(-2)) }, now.AddMinutes(6), 5), "then the next one");
            Assert.Equal("codex", new NudgePlanner().Pick(new[] { C("claude", now.AddHours(-2)), C("codex", now.AddHours(-4)) }, now, 5), "who waited longest goes first");
            Assert.Equal("codex", new NudgePlanner().Pick(new[] { C("codex", now.AddHours(-2), now.AddHours(-2.5)) }, now, 5), "you wrote to her after her last ask: a new quiet spell");
        }

        public static void TestLinesAreHers()
        {
            Assert.True(NudgePlanner.Line("deepseek", new Random(1)).Length > 5, "deepseek line");
            Assert.True(NudgePlanner.Line("unknown", new Random(1)).Contains("任务"), "fallback line");
        }
    }
}

namespace AgentPet.Tests
{
    public static class AntigravityModelNameTests
    {
        public static void TestClaudeModelsInAntigravityFormats()
        {
            var t = AgentPet.Core.ModelRoles.Defaults();
            foreach (var m in new[] { "claude-opus-4-6-thinking", "Claude Opus 4.6 (Thinking)", "Claude Sonnet 4.6", "MODEL_CLAUDE_4_OPUS", "models/claude-opus-4-6", "opus-4.6", "antigravity-claude-opus" })
                AgentPet.Tests.Assert.Equal("claude", AgentPet.Core.ModelRoles.Resolve(m, t), m);
            AgentPet.Tests.Assert.Equal("gemini", AgentPet.Core.ModelRoles.Resolve("Gemini 3.1 Pro (High)", t), "gemini display name");
            AgentPet.Tests.Assert.Equal("codex", AgentPet.Core.ModelRoles.Resolve("GPT-OSS 120B (Medium)", t), "gpt display name");
            AgentPet.Tests.Assert.True(AgentPet.Core.ModelRoles.Resolve("MODEL_PLACEHOLDER_M26", t) == null, "opaque ids stay with the host");
        }
    }
}

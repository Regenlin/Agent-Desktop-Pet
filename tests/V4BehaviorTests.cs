using System;
using System.Collections.Generic;
using System.Linq;
using AgentPet.Core;

namespace AgentPet.Tests
{
    /// <summary>v4 assets: per-character idle pools, sleep, new idle_look, group celebration, encouragement visits.</summary>
    public static class V4BehaviorTests
    {
        private static AssetCatalog V4()
        {
            var c = AssetTests.AllCatalogs().FirstOrDefault(x => x.Version >= 4);
            Assert.True(c != null, "角色动作素材_v4 not found");
            return c;
        }

        // ---------- idle pools ----------
        public static void TestIdlePoolsAreIsolatedPerCharacter()
        {
            var c = V4();
            Assert.True(c.Characters["deepseek"].IdleVariants.Contains("idle_rice"), "deepseek eats rice");
            foreach (var id in new[] { "claude", "codex", "gemini" })
                Assert.True(!c.Characters[id].IdleVariants.Contains("idle_rice") && !c.Characters[id].IdleVariants.Contains("idle_noodles"), id + " never gets DeepSeek's food");
            Assert.True(c.Characters["claude"].IdleVariants.Contains("idle_read") && !c.Characters["codex"].IdleVariants.Contains("idle_read"), "reading is Claude's");
            Assert.True(c.Characters["codex"].IdleVariants.Contains("idle_draw") && c.Characters["gemini"].IdleVariants.Contains("idle_starmap"), "own idles present");
            foreach (var ch in c.Characters.Values)
                foreach (var s in ch.IdleVariants) Assert.True(ch.AnimationConfigs.ContainsKey(s), ch.Id + " pool lists missing " + s);
        }

        public static void TestSchedulerOnlyPicksFromThePool()
        {
            var c = V4();
            var pool = c.Characters["claude"].IdleVariants;
            var s = new IdleScheduler(IdlePools.Weights(pool, PetSettings.DefaultIdleWeights(), true), new Random(4));
            var seen = new HashSet<string>();
            for (int i = 0; i < 5000; i++) seen.Add(s.Next());
            Assert.True(seen.All(pool.Contains), "only Claude's idles: " + string.Join(",", seen));
            Assert.True(seen.Contains("idle_read") && seen.Contains("idle_math"), "own idles are used");
        }

        public static void TestOldGlobalWeightsCarryOverAndSleepIsRare()
        {
            var pool = new List<string> { "idle_rice", "idle_snack", "idle_sleep", "idle_breathe", "idle_look", "idle_bounce" };
            var global = new Dictionary<string, double> { { "idle_breathe", 0.6 }, { "idle_look", 0.2 }, { "idle_bounce", 0.2 } };
            var w = IdlePools.Weights(pool, global, true);
            Assert.Near(1.0, w.Values.Sum(), 1e-9, "normalised");
            Assert.Near(3.0, w["idle_breathe"] / w["idle_look"], 1e-9, "user's breathe:look ratio kept");
            Assert.True(w["idle_sleep"] > 0 && w["idle_sleep"] < 0.1, "sleep is rare");
            Assert.True(w["idle_rice"] > w["idle_look"], "own idles get real time");
            var off = IdlePools.Weights(pool, global, false);
            Assert.Equal(0.0, off["idle_sleep"], "sleep off");
            // Old v2 package (no own idles, no sleep): exactly the global weights, as before.
            var v2 = IdlePools.Weights(new List<string> { "idle_breathe", "idle_look", "idle_bounce" }, global, true);
            Assert.Near(0.6, v2["idle_breathe"], 1e-9, "v2 unchanged");
        }

        public static void TestSleepIsALongIdle()
        {
            var s = new IdleScheduler(new Dictionary<string, double> { { "idle_sleep", 1 } }, new Random(1), new string[0]);
            for (int i = 0; i < 100; i++) Assert.True(s.NextLoopCount("idle_sleep") >= 4, "sleep plays several loops");
        }

        public static void TestNewIdleLookIsNotTreatedAsTurningInPlace()
        {
            var c = V4();
            foreach (var ch in c.Characters.Values) Assert.True(!ch.IsTurnInPlace("idle_look"), ch.Id + ": v4 idle_look only turns the head");
            var v2 = AssetTests.AllCatalogs().FirstOrDefault(x => x.Version > 0 && x.Version < 4);
            if (v2 != null) Assert.True(v2.Characters["claude"].IsTurnInPlace("idle_look"), "v2 idle_look still turns the whole body");
            // With no turn states, looks are not limited to one loop or spaced out.
            var s = new IdleScheduler(new Dictionary<string, double> { { "idle_look", 1 }, { "idle_breathe", 1 } }, new Random(3), new string[0]);
            Assert.True(!s.IsTurn("idle_look"), "not a turn");
            var loops = new HashSet<int>();
            for (int i = 0; i < 200; i++) loops.Add(s.NextLoopCount("idle_look"));
            Assert.True(loops.Count > 1, "normal 1–3 loops");
        }

        // ---------- done-turn dedupe ----------
        public static void TestSameTurnDoneIsCelebratedOnce()
        {
            var t = new DoneTurnTracker();
            t.Activity("codex#1", "s1");
            Assert.True(t.IsNewTurn("codex#1", "s1"), "first done");
            Assert.True(!t.IsNewTurn("codex#1", "s1"), "repeated done of the same turn");
            t.Activity("codex#1", "s1");
            Assert.True(t.IsNewTurn("codex#1", "s1"), "next turn");
            Assert.True(t.IsNewTurn("codex#1", "s2"), "another session is its own turn");
            Assert.True(t.IsNewTurn("claude#2", "s1"), "another instance");
        }

        // ---------- group celebration ----------
        private static List<CelebrationMember> Four(PetStatus b = PetStatus.Running, PetStatus c = PetStatus.Working, PetStatus d = PetStatus.Running)
        {
            return new List<CelebrationMember>
            {
                new CelebrationMember { Key = "a", Status = PetStatus.Done },
                new CelebrationMember { Key = "b", Status = b },
                new CelebrationMember { Key = "c", Status = c },
                new CelebrationMember { Key = "d", Status = d },
            };
        }

        private static readonly DateTime T0 = new DateTime(2026, 12, 14, 9, 0, 0, DateTimeKind.Utc);

        public static void TestOneDoneMakesEveryEligibleCompanionCheer()
        {
            var g = new GroupCelebration(new Random(1));
            var plan = g.OnDone("a", Four(), T0);
            Assert.Equal("celebrate_self", plan.Scripts["a"][0].Anim, "finisher celebrates");
            foreach (var k in new[] { "b", "c", "d" })
            {
                Assert.Equal("interact_cheer", plan.Scripts[k][0].Anim, k + " cheers");
                Assert.Equal(250, plan.Scripts[k][0].AtMs, "≈250 ms later");
            }
            Assert.Equal(3200, InteractionCoordinator.ScriptLengthMs(plan.Scripts["a"]), "≈3.2 s show");
        }

        public static void TestImportantStatesAndDraggedPetsAreLeftAlone()
        {
            var g = new GroupCelebration(new Random(1));
            var pets = Four(PetStatus.Waiting, PetStatus.Error);
            pets[3].Available = false;   // being dragged
            var plan = g.OnDone("a", pets, T0);
            Assert.True(plan.Scripts.ContainsKey("a") && plan.Scripts.Count == 1, "only the finisher: " + string.Join(",", plan.Scripts.Keys));
        }

        public static void TestCelebrationCooldownAndMerging()
        {
            var g = new GroupCelebration(new Random(1));
            Assert.True(!g.OnDone("a", Four(), T0).Merged, "first show");
            var during = g.OnDone("c", Four(), T0.AddMilliseconds(1000));
            Assert.True(during.Merged && during.Scripts.ContainsKey("c") && during.Scripts["c"][0].Anim == "celebrate_self", "a second finisher joins the running show");
            var cool = g.OnDone("b", Four(), T0.AddSeconds(6));
            Assert.True(cool.Merged && cool.Scripts.Count == 0, "inside the 10 s cooldown: folded in, no new show");
            Assert.True(!g.OnDone("b", Four(), T0.AddSeconds(10.5)).Merged, "after the cooldown: a new show");
        }

        public static void TestNoShowWithoutAnyoneToAnimate()
        {
            var g = new GroupCelebration(new Random(1));
            var pets = new List<CelebrationMember> { new CelebrationMember { Key = "a", Status = PetStatus.Done, Available = false } };
            Assert.True(g.OnDone("a", pets, T0) == null, "nothing to play");
            Assert.True(!g.Running(T0), "and no cooldown started");
        }

        // ---------- encouragement ----------
        private static VisitPet P(string key, PetStatus st, double x, double y = 800)
        {
            return new VisitPet { Key = key, Status = st, X = x, Y = y, Width = 256, Height = 336, CharPx = 256 };
        }

        private static readonly IntRect Area = new IntRect(0, 0, 2560, 1392);

        public static void TestVisitorStandsBesideTheWorkerAtTheRadius()
        {
            var e = new EncouragePlanner();
            var visitor = P("v", PetStatus.Running, 200);
            var worker = P("w", PetStatus.Working, 1000);
            var plan = e.Plan(visitor, new List<VisitPet> { visitor, worker }, Area, T0);
            Assert.True(plan != null && plan.TargetKey == "w", "targets the worker");
            Assert.Near(1000 - 170, plan.X, 1e-9, "170 px centre distance at 256 px, on the visitor's side");
            Assert.Near(800, plan.Y, 1e-9, "same ground line");
            Assert.True(!plan.Mirror, "worker on the right: gesture faces right");
            Assert.True(Math.Abs(plan.X - worker.X) >= Collision.Body(0, 0, 256, 80).Width, "doesn't walk into the worker");
            var right = e.Plan(P("v", PetStatus.Running, 2000), new List<VisitPet> { P("v", PetStatus.Running, 2000), worker }, Area, T0);
            Assert.True(right.Mirror && right.X > worker.X, "from the right: mirrored gesture");
            Assert.Near(340, EncouragePlanner.Radius(512), 1e-9, "radius scales with display size");
        }

        public static void TestOnlyRealWorkersAreVisited()
        {
            var e = new EncouragePlanner();
            var v = P("v", PetStatus.Running, 200);
            Assert.True(e.Plan(v, new List<VisitPet> { v, P("x", PetStatus.Running, 900) }, Area, T0) == null, "an idle program is not 'working'");
            var gem = P("g", PetStatus.Working, 900); gem.StatusCapable = false;
            Assert.True(e.Plan(v, new List<VisitPet> { v, gem }, Area, T0) == null, "no status interface: unknown, not working");
            Assert.True(e.Plan(P("v", PetStatus.Working, 200), new List<VisitPet> { P("v", PetStatus.Working, 200), P("w", PetStatus.Working, 900) }, Area, T0) == null, "a busy pet doesn't go visiting");
        }

        public static void TestOneVisitorPerWorkerAndPairCooldown()
        {
            var e = new EncouragePlanner();
            var w = P("w", PetStatus.Working, 1000);
            var v1 = P("v1", PetStatus.Running, 200);
            var v2 = P("v2", PetStatus.Running, 2000);
            var all = new List<VisitPet> { w, v1, v2 };
            var p1 = e.Plan(v1, all, Area, T0);
            e.Begin(p1, T0);
            Assert.True(e.Plan(v2, all, Area, T0) == null, "worker already has a visitor");
            e.End("w");
            Assert.True(e.Plan(v2, all, Area, T0.AddSeconds(1)) != null, "free again for someone else");
            Assert.True(e.Plan(v1, all, Area, T0.AddSeconds(30)) == null, "same pair within 60 s");
            Assert.True(e.Plan(v1, all, Area, T0.AddSeconds(61)) != null, "after the cooldown");
        }

        public static void TestWorkerKeepsTypingVisitorScriptOnly()
        {
            // The plan only scripts the visitor; nothing is ever scheduled for the worker.
            var beats = EncouragePlanner.Script(true, "加油！");
            Assert.Equal(1, beats.Count, "one beat");
            Assert.Equal("encourage_work", beats[0].Anim, "visitor cheers");
            Assert.True(beats[0].Mirror, "mirrored toward a worker on the left");
            Assert.Equal(2800, InteractionCoordinator.ScriptLengthMs(beats), "≈2.8 s");
        }

        public static void TestVisitSpotFlipsSideAtTheScreenEdge()
        {
            var e = new EncouragePlanner();
            var w = P("w", PetStatus.Working, 60);           // worker near the left edge
            var v = P("v", PetStatus.Running, 0, 300);      // visitor comes from the left
            var plan = e.Plan(v, new List<VisitPet> { v, w }, Area, T0);
            Assert.True(plan != null && plan.X > w.X && plan.Mirror, "no room on the left: stands on the right, mirrored");
        }

        public static void TestPairRuleStepsAsideForTheGroupShow()
        {
            var c = new InteractionCoordinator(new ScriptedRandomLow()) { DoneRuleEnabled = false };
            var pets = new List<PetSnapshot>
            {
                new PetSnapshot { Key = "a", Status = PetStatus.Working, StatusCapable = true, Width = 256 },
                new PetSnapshot { Key = "b", Status = PetStatus.Working, StatusCapable = true, Width = 256 },
            };
            c.Evaluate(pets, T0);
            pets[0].Status = PetStatus.Done;
            var plans = c.Evaluate(pets, T0.AddMinutes(5));
            Assert.True(plans.All(p => p.Rule != PairRule.DoneWhileWorking), "done is left to the group celebration");
        }

        private class ScriptedRandomLow : Random { protected override double Sample() { return 0.0; } }
    }
}

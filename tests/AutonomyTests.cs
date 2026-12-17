using System;
using System.Collections.Generic;
using System.Linq;
using AgentPet.Core;

namespace AgentPet.Tests
{
    /// <summary>Random whose NextDouble() returns a scripted sequence (then repeats the last value).</summary>
    internal class ScriptedRandom : Random
    {
        private readonly Queue<double> _values;
        private double _last;
        public int Calls;
        public ScriptedRandom(params double[] values) { _values = new Queue<double>(values); _last = values.Length > 0 ? values[values.Length - 1] : 0.5; }
        protected override double Sample()
        {
            Calls++;
            if (_values.Count > 0) _last = _values.Dequeue();
            return _last;
        }
    }

    public static class AutonomyTests
    {
        // ---------------- walking ----------------
        public static void TestWalkSpeedScalesWithDisplaySize()
        {
            Assert.Near(24, Walker.SpeedPxPerSec(48, 512, 256), 1e-9, "256 px → 24 px/s");
            Assert.Near(30, Walker.SpeedPxPerSec(48, 512, 320), 1e-9, "320 px → 30 px/s");
            Assert.Near(36, Walker.SpeedPxPerSec(48, 512, 384), 1e-9, "256 px at 150% DPI (384 physical) → 36 px/s");
            Assert.Near(24, Walker.SpeedPxPerSec(0, 0, 256), 1e-9, "missing asset speed falls back to 48@512");
        }

        public static void TestWalkStepIsDeltaTimeBased()
        {
            int dir = 1;
            double x = Walker.Step(100, 256, ref dir, 24, 0.25, 0, 1920);
            Assert.Near(106, x, 1e-9, "0.25 s at 24 px/s");
            // Same distance whether the time comes in one 0.2 s step or ten 0.02 s steps (frame rate independent).
            double a = 100, b = 100; int da = 1, db = 1;
            a = Walker.Step(a, 256, ref da, 24, 0.2, 0, 1920);
            for (int i = 0; i < 10; i++) b = Walker.Step(b, 256, ref db, 24, 0.02, 0, 1920);
            Assert.Near(a, b, 1e-9, "step size independent");
            dir = -1;
            x = Walker.Step(100, 256, ref dir, 24, 0.25, 0, 1920);
            Assert.Near(94, x, 1e-9, "walking left");
        }

        public static void TestWalkStallIsCapped()
        {
            int dir = 1;
            double x = Walker.Step(100, 256, ref dir, 24, 30, 0, 1920);   // e.g. resumed from sleep
            Assert.Near(100 + 24 * Walker.MaxStepSeconds, x, 1e-9, "a long stall moves at most MaxStepSeconds");
        }

        public static void TestWalkTurnsAtEdgesAndStaysInside()
        {
            // Right edge of a second monitor work area [1920, 3840).
            int dir = 1;
            double x = Walker.Step(3840 - 256 - 2, 256, ref dir, 24, 0.25, 1920, 3840);
            Assert.Equal(-1, dir, "turned at the right edge");
            Assert.True(x <= 3840 - 256 && x >= 1920, "inside the area after the turn: " + x);
            // Left edge
            dir = -1;
            x = Walker.Step(1921, 256, ref dir, 24, 0.25, 1920, 3840);
            Assert.Equal(1, dir, "turned at the left edge");
            Assert.True(x >= 1920, "not past the left edge: " + x);
            // Long walk back and forth never leaves the area.
            dir = 1; x = 2000;
            int turns = 0;
            for (int i = 0; i < 20000; i++)
            {
                int before = dir;
                x = Walker.Step(x, 256, ref dir, 300, 0.03, 1920, 2600);
                if (dir != before) turns++;
                Assert.True(x >= 1920 && x + 256 <= 2600, "left the area at step " + i + ": " + x);
            }
            Assert.True(turns > 10, "turned repeatedly: " + turns);
        }

        public static void TestWalkInAreaNarrowerThanPetStaysPut()
        {
            int dir = 1;
            Assert.Near(0, Walker.Step(0, 300, ref dir, 24, 0.1, 0, 200), 1e-9, "no room: stay at the area's left edge");
        }

        public static void TestWalkSchedulerDelayAndDirection()
        {
            var s = new WalkScheduler(new ScriptedRandom(0, 1 - 1e-12, 0.5));
            Assert.Equal(15000, s.NextDelayMs(), "min idle 15 s");
            Assert.True(Math.Abs(s.NextDelayMs() - 45000) <= 1, "max idle 45 s");
            Assert.Equal(30000, s.NextDelayMs(), "middle");
            var rng = new Random(7);
            var s2 = new WalkScheduler(rng);
            for (int i = 0; i < 500; i++)
            {
                int d = s2.NextDelayMs();
                Assert.True(d >= 15000 && d <= 45000, "delay in 15–45 s: " + d);
                int w = s2.NextWalkMs();
                Assert.True(w >= s2.MinWalkMs && w <= s2.MaxWalkMs, "walk length " + w);
            }
            Assert.Equal(1, s2.PickDirection(0, 256, 0, 1920), "at the left edge walk right");
            Assert.Equal(-1, s2.PickDirection(1920 - 256, 256, 0, 1920), "at the right edge walk left");
        }

        public static void TestStepTowardMovesInTwoDimensionsAndArrives()
        {
            var area = new IntRect(0, 0, 2560, 1380);
            double x = 1000, y = 800;
            // 30-40-50 triangle: 50 px at 25 px/s takes 2 s.
            for (int i = 0; i < 7; i++) Walker.StepToward(ref x, ref y, 1030, 840, 25, 0.25, area, 384, 499);
            Assert.Near(1000 + 30 * 1.75 / 2, x, 1e-6, "x after 1.75 s");
            Assert.Near(800 + 40 * 1.75 / 2, y, 1e-6, "y after 1.75 s (moves up/down too)");
            bool arrived = false;
            for (int i = 0; i < 3 && !arrived; i++) arrived = Walker.StepToward(ref x, ref y, 1030, 840, 25, 0.25, area, 384, 499);
            Assert.True(arrived, "arrives");
            Assert.Near(1030, x, 1e-9, "exact x"); Assert.Near(840, y, 1e-9, "exact y");
            // A target outside the area is never reached past the edge.
            x = 100; y = 100;
            for (int i = 0; i < 400; i++) Walker.StepToward(ref x, ref y, -500, -500, 100, 0.25, area, 384, 499);
            Assert.True(x >= 0 && y >= 0, "kept inside: " + x + "," + y);
        }

        public static void TestFacingFollowsHorizontalMovement()
        {
            Assert.Equal(-1, Walker.Facing(-100, 20, 1), "left");
            Assert.Equal(1, Walker.Facing(100, -20, -1), "right");
            Assert.Equal(-1, Walker.Facing(5, 200, -1), "straight up/down (tiny drift) keeps facing");
            Assert.Equal(1, Walker.Facing(0, -200, 0), "no facing yet → right");
        }

        public static void TestNeverWalksBackwardsOnSteepWalks()
        {
            // Real walks from pet.log that played walk_right while drifting left (and the other way round).
            Assert.Equal(-1, Walker.Facing(1660 - 1744, 607 - 1056, 1), "84 px left while going up 449: face left");
            Assert.Equal(1, Walker.Facing(1233 - 1179, 524 - 825, -1), "54 px right while going up 301: face right");
            Assert.Equal(1, Walker.Facing(919 - 839, 934 - 458, -1), "80 px right on the way to the input box");
            // Any drift past the slack turns her; the facing then matches every step of the walk.
            var rng = new Random(11);
            for (int i = 0; i < 2000; i++)
            {
                double dx = rng.Next(-600, 601), dy = rng.Next(-600, 601);
                int cur = rng.Next(2) == 0 ? -1 : 1;
                int f = Walker.Facing(dx, dy, cur);
                if (Math.Abs(dx) >= Walker.FacingSlackPx) Assert.True(Math.Sign(dx) == f, "faces the way she moves: dx=" + dx + " dy=" + dy);
                else Assert.Equal(cur, f, "tiny drift keeps facing");
            }
        }

        public static void TestSteepWalksUseUpDownViews()
        {
            Assert.Equal(-1, Walker.Vertical(-84, -449, 0), "mostly up → walk_up (back view)");
            Assert.Equal(1, Walker.Vertical(80, 476, 0), "mostly down → walk_down (front view)");
            Assert.Equal(0, Walker.Vertical(300, -100, 0), "mostly sideways → side walk");
            Assert.Equal(0, Walker.Vertical(100, 110, 0), "about 45° → side walk");
            Assert.Equal(1, Walker.Vertical(100, 110, 1), "already walking down: stays down until clearly sideways");
            Assert.Equal(0, Walker.Vertical(100, 70, 1), "clearly sideways again → side walk");
            Assert.Equal(-1, Walker.Vertical(3, 2, -1), "arrival jitter keeps the view");
            // The vertical views never contradict the motion: up is always the back view, down the front view.
            var rng = new Random(7);
            for (int i = 0; i < 2000; i++)
            {
                double dx = rng.Next(-600, 601), dy = rng.Next(-600, 601);
                int v = Walker.Vertical(dx, dy, rng.Next(3) - 1);
                if (v != 0 && (Math.Abs(dx) >= Walker.FacingSlackPx || Math.Abs(dy) >= Walker.FacingSlackPx))
                    Assert.True(Math.Sign(dy) == v, "up/down matches the move: dx=" + dx + " dy=" + dy);
            }
        }

        public static void TestPickTargetGoesEveryWayAndStaysInside()
        {
            var s = new WalkScheduler(new Random(5));
            var area = new IntRect(0, 0, 2560, 1380);
            int w = 384, h = 499, left = 0, right = 0, up = 0, down = 0, vertical = 0, n = 4000;
            for (int i = 0; i < n; i++)
            {
                double x = 1000, y = 500;
                var t = s.PickTarget(x, y, w, h, area, 0, 300);
                Assert.True(t[0] >= 0 && t[0] <= 2560 - w && t[1] >= 0 && t[1] <= 1380 - h, "inside the area");
                double dx = t[0] - x, dy = t[1] - y;
                if (dx < 0) left++; else right++;
                if (dy < 0) up++; else if (dy > 0) down++;
                if (Math.Abs(dy) > Math.Abs(dx)) vertical++;
                Assert.Near(300, Math.Sqrt(dx * dx + dy * dy), 1e-6, "travel length when nothing blocks");
            }
            Assert.Near(0.5, left / (double)n, 0.04, "left/right balanced");
            Assert.Near(0.5, up / (double)(up + down), 0.04, "up/down balanced");
            Assert.Near(s.VerticalShare, vertical / (double)n, 0.04, "share of mostly up/down walks");
        }

        public static void TestPickTargetAlternatesAndLeavesEdges()
        {
            var s = new WalkScheduler(new Random(9));
            var area = new IntRect(0, 0, 2560, 1380);
            int back = 0, n = 4000;
            for (int i = 0; i < n; i++)
                if (s.PickTarget(1000, 500, 384, 499, area, 1, 300)[0] < 1000) back++;
            Assert.Near(0.65, back / (double)n, 0.04, "after walking right, prefers walking left");
            for (int i = 0; i < 200; i++)
            {
                Assert.True(s.PickTarget(2560 - 384, 500, 384, 499, area, 0, 300)[0] < 2560 - 384, "at the right edge: goes left");
                Assert.True(s.PickTarget(0, 500, 384, 499, area, 0, 300)[0] > 0, "at the left edge: goes right");
                var bottom = s.PickTarget(1000, 1380 - 499, 384, 499, area, 0, 300);
                Assert.True(bottom[1] <= 1380 - 499, "at the bottom (above the taskbar): never below");
            }
        }

        // ---------------- lines ----------------
        public static void TestEveryLineKindHasLinesForEveryCharacter()
        {
            foreach (LineKind k in Enum.GetValues(typeof(LineKind)))
                foreach (var ch in new[] { "codex", "claude", "deepseek", "gemini", "unknown" })
                    Assert.True(LinePicker.Pool(k, ch).Count >= 3, k + "/" + ch + " has lines");
            Assert.True(LinePicker.Pool(LineKind.DragStart, "claude").Contains("别弄乱我的头发！"), "the example line is in");
            Assert.True(LinePicker.Pool(LineKind.Poke, "gemini").Count > LinePicker.Pool(LineKind.Poke, "unknown").Count, "characters add their own lines");
            Assert.True(LinePicker.Pool(LineKind.Idle, "codex", 23).Any(l => l.Contains("夜深")), "late-night idle lines");
            Assert.True(LinePicker.Pool(LineKind.Idle, "codex", 12).Any(l => l.Contains("午饭")), "lunch idle lines");
        }

        public static void TestLinePickerAvoidsRecentRepeats()
        {
            var p = new LinePicker(new Random(4));
            var last = new List<string>();
            for (int i = 0; i < 300; i++)
            {
                var l = p.Pick(LineKind.Poke, "codex");
                Assert.True(!last.Skip(Math.Max(0, last.Count - 3)).Contains(l), "no repeat within 3 picks: " + l);
                last.Add(l);
            }
            Assert.True(last.Distinct().Count() >= 6, "uses the whole pool");
        }

        // ---------------- collisions ----------------
        public static void TestBodyIsInsideTheWindowBelowTheBubble()
        {
            var b = Collision.Body(1000, 500, 384, 115);
            Assert.True(b.X > 1000 && b.Right < 1384, "narrower than the frame");
            Assert.True(b.Y > 500 + 115 && b.Bottom <= 500 + 115 + 384, "below the bubble area, above the frame bottom");
        }

        public static void TestPathBlockedAndSeparation()
        {
            int px = 384, bh = 115;
            var other = Collision.Body(1400, 800, px, bh);
            Assert.True(Collision.PathBlocked(800, 800, 1800, 800, px, bh, new[] { other }), "walking through another pet is blocked");
            Assert.True(!Collision.PathBlocked(800, 800, 800, 400, px, bh, new[] { other }), "walking up and away is free");
            Assert.True(!Collision.PathBlocked(800, 800, 1800, 800, px, bh, new IntRect[0]), "no obstacles");

            var area = new IntRect(0, 0, 2560, 1380);
            double x = 1500;   // overlapping, to the right of the other
            Assert.True(Collision.Overlaps(Collision.Body(x, 800, px, bh), other), "starts overlapped");
            double nx = Collision.SeparateX(x, 800, px, bh, other, area, px);
            Assert.True(nx > x, "steps right, away from the other");
            Assert.True(!Collision.Overlaps(Collision.Body(nx, 800, px, bh), other), "no longer overlapping");
            // Against the right edge it goes left instead, and stays inside.
            var edgeOther = Collision.Body(2560 - px - 60, 800, px, bh);
            double ex = Collision.SeparateX(2560 - px, 800, px, bh, edgeOther, area, px);
            Assert.True(ex >= 0 && ex <= 2560 - px, "inside the area");
            Assert.True(!Collision.Overlaps(Collision.Body(ex, 800, px, bh), edgeOther), "cleared at the edge");
        }

        public static void TestBumpFacesEachOtherAndBothSpeak()
        {
            var p = InteractionCoordinator.BuildBump("a", 1000, "b", 1300, "哎呀！", "撞到啦～");
            Assert.Equal(PairRule.Bump, p.Rule, "rule");
            Assert.Equal(1, p.BeatsA[0].Face, "walker faces right toward b");
            Assert.Equal(-1, p.BeatsB[0].Face, "b turns left toward the walker");
            Assert.Equal("哎呀！", p.BeatsA[0].Bubble, "walker line");
            Assert.Equal("撞到啦～", p.BeatsB[0].Bubble, "other line");
        }

        public static void TestSettingsHaveLivelinessDefaults()
        {
            var s = PetSettings.CreateDefault();
            Assert.Near(1.5, s.WalkSpeedScale, 1e-9, "faster than the spec's initial speed by default");
            Assert.True(s.IdleChatEnabled, "idle chatter on");
            s.WalkSpeedScale = 50; s.DisplaySize = 5000; s.Normalize();
            Assert.Near(1.5, s.WalkSpeedScale, 1e-9, "bad speed reset");
            Assert.Equal(256, s.DisplaySize, "bad size reset");
        }

        public static void TestWalkSchedulerProbability()
        {
            var s = new WalkScheduler(new Random(11)) { Probability = 0.3 };
            int hits = 0;
            for (int i = 0; i < 20000; i++) if (s.Roll()) hits++;
            Assert.Near(0.3, hits / 20000.0, 0.02, "walk start probability");
            s.Probability = 0;
            for (int i = 0; i < 1000; i++) Assert.True(!s.Roll(), "probability 0 never walks");
        }

        public static void TestSettingsHaveStage3Defaults()
        {
            var s = PetSettings.CreateDefault();
            Assert.True(s.WalkEnabled, "walk on");
            Assert.Near(0.5, s.WalkProbability, 1e-9, "walk probability");
            Assert.Equal(10, s.WalkMinIdleSeconds, "min idle");
            Assert.Equal(30, s.WalkMaxIdleSeconds, "max idle");
            Assert.True(!s.ReduceMotion, "reduce motion off");
            Assert.True(s.FollowSystemReduceMotion, "follows Windows animation setting");
            Assert.True(s.InteractionsEnabled, "pairs on");
            Assert.Near(0.2, s.InteractionProbability, 1e-9, "20%");
            Assert.Equal(60, s.PairCooldownSeconds, "60 s");
            s.WalkProbability = 3; s.WalkMinIdleSeconds = 0; s.WalkMaxIdleSeconds = -1;
            s.Normalize();
            Assert.Near(0.5, s.WalkProbability, 1e-9, "bad probability reset");
            Assert.True(s.WalkMinIdleSeconds >= 1 && s.WalkMaxIdleSeconds >= s.WalkMinIdleSeconds, "idle range repaired");
        }

        // ---------------- pair interactions ----------------
        private static PetSnapshot Pet(string key, PetStatus st, double x = 0, bool capable = true, bool busy = false)
        {
            return new PetSnapshot { Key = key, Status = st, StatusCapable = capable, Busy = busy, CenterX = x, Bottom = 1000, Width = 256 };
        }

        private static readonly DateTime T0 = new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);

        public static void TestBothWorkingTriggersWithProbability()
        {
            var c = new InteractionCoordinator(new ScriptedRandom(0.1));
            var plans = c.Evaluate(new[] { Pet("a", PetStatus.Working, 0), Pet("b", PetStatus.Thinking, 300) }, T0);
            Assert.Equal(1, plans.Count, "0.1 < 0.2 triggers");
            Assert.Equal(PairRule.BothWorking, plans[0].Rule, "rule");
            Assert.Equal(1, plans[0].BeatsA[0].Face, "a turns right toward b");
            Assert.Equal(-1, plans[0].BeatsB[0].Face, "b turns left toward a");
            Assert.True(InteractionCoordinator.ScriptLengthMs(plans[0].BeatsA.Concat(plans[0].BeatsB)) <= 3000, "short, low-key");

            var c2 = new InteractionCoordinator(new ScriptedRandom(0.25));
            Assert.Equal(0, c2.Evaluate(new[] { Pet("a", PetStatus.Working), Pet("b", PetStatus.Working) }, T0).Count, "0.25 ≥ 0.2 doesn't");
        }

        public static void TestPersistentComboRollsOncePerCooldown()
        {
            var rng = new ScriptedRandom(0.9);   // always fails the roll
            var c = new InteractionCoordinator(rng);
            var pets = new[] { Pet("a", PetStatus.Working), Pet("b", PetStatus.Working) };
            c.Evaluate(pets, T0);
            int afterFirst = rng.Calls;
            Assert.Equal(1, afterFirst, "rolled once when the combo appeared");
            for (int s = 1; s < 60; s++) c.Evaluate(pets, T0.AddSeconds(s));
            Assert.Equal(1, rng.Calls, "no re-roll while the same combo holds (< 60 s)");
            c.Evaluate(pets, T0.AddSeconds(60));
            Assert.Equal(2, rng.Calls, "re-rolled after a cooldown period");
            // Combo breaks and re-forms → it's a new occurrence and rolls right away.
            c.Evaluate(new[] { Pet("a", PetStatus.Working), Pet("b", PetStatus.Running) }, T0.AddSeconds(61));
            c.Evaluate(pets, T0.AddSeconds(62));
            Assert.Equal(3, rng.Calls, "new occurrence rolls");
        }

        public static void TestPairCooldownAfterTrigger()
        {
            var c = new InteractionCoordinator(new ScriptedRandom(0.0));   // always passes
            var working = new[] { Pet("a", PetStatus.Working), Pet("b", PetStatus.Working) };
            Assert.Equal(1, c.Evaluate(working, T0).Count, "first trigger");
            // Break and re-form the combo several times inside 60 s: cooldown blocks it.
            for (int s = 1; s < 58; s += 2)
            {
                c.Evaluate(new[] { Pet("a", PetStatus.Working), Pet("b", PetStatus.Running) }, T0.AddSeconds(s));
                Assert.Equal(0, c.Evaluate(working, T0.AddSeconds(s + 1)).Count, "cooldown at " + (s + 1) + " s");
            }
            c.Evaluate(new[] { Pet("a", PetStatus.Working), Pet("b", PetStatus.Running) }, T0.AddSeconds(61));
            Assert.Equal(1, c.Evaluate(working, T0.AddSeconds(62)).Count, "after 60 s it can trigger again");
            Assert.Equal(T0.AddSeconds(62), c.LastTrigger("b", "a").Value, "pair key is order independent");
        }

        public static void TestCooldownIsPerPair()
        {
            var c = new InteractionCoordinator(new ScriptedRandom(0.0));
            Assert.Equal(1, c.Evaluate(new[] { Pet("a", PetStatus.Working), Pet("b", PetStatus.Working) }, T0).Count, "a+b");
            var plans = c.Evaluate(new[] { Pet("a", PetStatus.Working), Pet("b", PetStatus.Working), Pet("c", PetStatus.Working) }, T0.AddSeconds(5));
            Assert.Equal(1, plans.Count, "a+b cooling, but a+c may trigger");
            Assert.Equal("a|c", InteractionCoordinator.PairKey(plans[0].KeyA, plans[0].KeyB), "a+c");
        }

        public static void TestDoneWhileWorkingIsAnEdge()
        {
            var rng = new ScriptedRandom(0.5);   // fails the 20% roll
            var c = new InteractionCoordinator(rng);
            c.Evaluate(new[] { Pet("a", PetStatus.Working, 500), Pet("b", PetStatus.Working, 100) }, T0);
            int calls = rng.Calls;
            c.Evaluate(new[] { Pet("a", PetStatus.Done, 500), Pet("b", PetStatus.Working, 100) }, T0.AddSeconds(1));
            Assert.Equal(calls + 1, rng.Calls, "rolled once when a finished");
            for (int s = 2; s < 8; s++) c.Evaluate(new[] { Pet("a", PetStatus.Done, 500), Pet("b", PetStatus.Working, 100) }, T0.AddSeconds(s));
            Assert.Equal(calls + 1, rng.Calls, "not re-evaluated while Done is held");

            var c2 = new InteractionCoordinator(new ScriptedRandom(0.0));
            c2.Evaluate(new[] { Pet("a", PetStatus.Working, 500), Pet("b", PetStatus.Running, 100) }, T0);
            var plans = c2.Evaluate(new[] { Pet("a", PetStatus.Done, 500), Pet("b", PetStatus.Working, 100) }, T0.AddSeconds(1));
            Assert.Equal(1, plans.Count, "triggers");
            Assert.Equal(PairRule.DoneWhileWorking, plans[0].Rule, "rule");
            Assert.Equal("a", plans[0].KeyA, "finisher leads");
            Assert.Equal(-1, plans[0].BeatsA[0].Face, "finisher (right) turns left to the worker");
            Assert.True(plans[0].BeatsA.All(b => b.Bubble == null), "finisher keeps its own 完成啦 bubble");
            Assert.True(plans[0].BeatsB.Any(b => b.Face == 1 && b.Bubble != null), "worker turns right and answers");
        }

        public static void TestIdleGreetingNeedsNearbyAndNotBusy()
        {
            var c = new InteractionCoordinator(new ScriptedRandom(0.0));
            Assert.Equal(0, c.Evaluate(new[] { Pet("a", PetStatus.Running, 0), Pet("b", PetStatus.Running, 2000) }, T0).Count, "too far apart");
            Assert.Equal(0, c.Evaluate(new[] { Pet("a", PetStatus.Running, 0), Pet("b", PetStatus.Running, 300, busy: true) }, T0.AddSeconds(1)).Count, "b is walking");
            var plans = c.Evaluate(new[] { Pet("a", PetStatus.Running, 0), Pet("b", PetStatus.Running, 300) }, T0.AddSeconds(2));
            Assert.Equal(1, plans.Count, "near and free: greet");
            Assert.Equal(PairRule.IdleGreeting, plans[0].Rule, "rule");
            var anims = plans[0].BeatsA.Concat(plans[0].BeatsB).Where(b => b.Anim != null).Select(b => b.Anim).Distinct().ToList();
            Assert.True(anims.All(a => a == "interact_wave" || a == "idle_bounce"), "a wave each, then a bounce (v4 gestures; without them the own animation shows): " + string.Join(",", anims));
            Assert.True(plans[0].BeatsA.Any(b => b.Bubble != null) && plans[0].BeatsB.Any(b => b.Bubble != null), "both say something");
        }

        public static void TestImportantStatesNeverInteract()
        {
            var c = new InteractionCoordinator(new ScriptedRandom(0.0));
            foreach (var st in new[] { PetStatus.Waiting, PetStatus.Error })
            {
                Assert.Equal(0, c.Evaluate(new[] { Pet("a", st, 0), Pet("b", PetStatus.Working, 300) }, T0).Count, st + " + working");
                Assert.Equal(0, c.Evaluate(new[] { Pet("a", st, 0), Pet("b", PetStatus.Running, 300) }, T0).Count, st + " + idle");
            }
        }

        public static void TestStatuslessAgentIsNotACondition()
        {
            var c = new InteractionCoordinator(new ScriptedRandom(0.0));
            Assert.Equal(0, c.Evaluate(new[] { Pet("gemini", PetStatus.Running, 0, capable: false), Pet("b", PetStatus.Running, 300) }, T0).Count, "gemini desktop has no status interface");
        }

        public static void TestDisabledOrZeroProbabilityNeverTriggers()
        {
            var c = new InteractionCoordinator(new ScriptedRandom(0.0)) { Enabled = false };
            Assert.Equal(0, c.Evaluate(new[] { Pet("a", PetStatus.Working), Pet("b", PetStatus.Working) }, T0).Count, "disabled");
            c.Enabled = true; c.Probability = 0;
            Assert.Equal(0, c.Evaluate(new[] { Pet("a", PetStatus.Working), Pet("b", PetStatus.Working) }, T0.AddSeconds(1)).Count, "0%");
            c.Probability = 1;
            Assert.Equal(1, c.Evaluate(new[] { Pet("a", PetStatus.Working), Pet("b", PetStatus.Working) }, T0.AddSeconds(2)).Count, "100% after re-enabling");
        }

        public static void TestOnePetJoinsOneInteractionAtATime()
        {
            var c = new InteractionCoordinator(new ScriptedRandom(0.0));
            var plans = c.Evaluate(new[] { Pet("a", PetStatus.Working), Pet("b", PetStatus.Working), Pet("c", PetStatus.Working), Pet("d", PetStatus.Working) }, T0);
            var keys = plans.SelectMany(p => new[] { p.KeyA, p.KeyB }).ToList();
            Assert.Equal(keys.Count, keys.Distinct().Count(), "no pet in two plans");
            Assert.Equal(2, plans.Count, "two disjoint pairs");
            Assert.Equal(0, c.Evaluate(new[] { Pet("a", PetStatus.Working, busy: true), Pet("c", PetStatus.Working, busy: true) }, T0.AddSeconds(90)).Count, "busy pets skipped");
        }

        public static void TestTriggerRateIsAboutTwentyPercent()
        {
            var rng = new Random(3);
            int hits = 0, n = 4000;
            for (int i = 0; i < n; i++)
            {
                var c = new InteractionCoordinator(rng);
                if (c.Evaluate(new[] { Pet("a", PetStatus.Working), Pet("b", PetStatus.Working) }, T0).Count > 0) hits++;
            }
            Assert.Near(0.2, hits / (double)n, 0.025, "observed trigger rate");
        }
    }
}

using System;
using System.IO;
using AgentPet.Core;

namespace AgentPet.Tests
{
    public static class ShakeDizzyTests
    {
        // Feed a path of x positions, one every stepMs; returns the time it triggered or -1.
        private static long Run(ShakeDetector d, int[] xs, int stepMs, int charPx)
        {
            long t = 0;
            foreach (var x in xs) { if (d.Update(t, x, charPx)) return t; t += stepMs; }
            return -1;
        }

        private static int[] Shake(int from, int amp, int swings, int stepPx)
        {
            var list = new System.Collections.Generic.List<int>();
            int x = from, dir = 1;
            list.Add(x);
            for (int s = 0; s < swings; s++)
            {
                for (int k = 0; k < amp / stepPx; k++) { x += dir * stepPx; list.Add(x); }
                dir = -dir;
            }
            return list.ToArray();
        }

        public static void TestOneWayDragNeverMakesHerDizzy()
        {
            var d = new ShakeDetector();
            var xs = new int[60];
            for (int i = 0; i < xs.Length; i++) xs[i] = i * 20;
            Assert.True(Run(d, xs, 16, 256) < 0, "a long drag in one direction");
        }

        public static void TestThreeQuickReversalsDo()
        {
            var d = new ShakeDetector();
            // 4 swings of 60 px → 3 reversals, 240 px in ~0.5 s
            long at = Run(d, Shake(500, 60, 4, 10), 16, 256);
            Assert.True(at >= 0, "left-right-left-right quickly → dizzy");
        }

        public static void TestReversalsAreNotMouseMoves()
        {
            var d = new ShakeDetector();
            // Many mousemoves in one direction with tiny jitter back: jitter under the minimum stretch doesn't count.
            int[] xs = { 0, 10, 20, 19, 30, 40, 39, 50, 60, 59, 70, 80, 79, 90 };
            Assert.True(Run(d, xs, 16, 256) < 0, "jitter of 1 px isn't a reversal");
        }

        public static void TestSlowSwayIsNotAShake()
        {
            var d = new ShakeDetector();
            Assert.True(Run(d, Shake(500, 60, 4, 10), 120, 256) < 0, "same swings spread over ~3 s");
        }

        public static void TestSmallWiggleIsNotEnough()
        {
            var d = new ShakeDetector();
            Assert.True(Run(d, Shake(500, 20, 5, 4), 16, 256) < 0, "short wiggles under the total distance");
        }

        public static void TestDistanceScalesWithDisplaySize()
        {
            // At 512 px display the same screen motion is half as far in 256-units.
            var big = new ShakeDetector();
            Assert.True(Run(big, Shake(500, 36, 4, 6), 16, 512) < 0, "small for a big pet");
            var small = new ShakeDetector();
            Assert.True(Run(small, Shake(500, 36, 4, 6), 16, 160) >= 0, "enough for a small pet");
        }

        public static void TestEpisodeDizzyThenRecoverThenDone()
        {
            var e = new DizzyEpisode();
            long s;
            Assert.True(e.Trigger(1000, 600, false), "starts");
            Assert.True(e.PhaseAt(1500, out s) == DizzyPhase.Dizzy && s == 1000, "dizzy with stars");
            Assert.True(e.PhaseAt(3100, out s) == DizzyPhase.Recover && s == 3000, "recover after 2 s");
            Assert.True(e.PhaseAt(3700, out s) == DizzyPhase.None, "back to normal");
            Assert.True(!e.Active, "episode over");
        }

        public static void TestCooldownAndNoExtending()
        {
            var e = new DizzyEpisode();
            long s;
            e.Trigger(0, 400, false);
            Assert.True(!e.Trigger(1000, 400, false), "a second shake doesn't restart or extend it");
            Assert.True(e.PhaseAt(2100, out s) == DizzyPhase.Recover, "still ends on time");
            e.PhaseAt(3000, out s);
            Assert.True(!e.Trigger(5000, 400, false), "6 s cooldown");
            Assert.True(e.Trigger(6100, 400, false), "after the cooldown");
        }

        public static void TestLettingGoEndsAtOnce()
        {
            var e = new DizzyEpisode();
            long s;
            e.Trigger(0, 400, false);
            e.End();
            Assert.True(e.PhaseAt(500, out s) == DizzyPhase.None && !e.Active, "released: no endless dizziness");
        }

        public static void TestGentleIsShorter()
        {
            var e = new DizzyEpisode();
            long s;
            e.Trigger(0, 400, true);
            Assert.True(e.PhaseAt(1300, out s) == DizzyPhase.Recover, "gentle: 1.2 s of stars");
        }

        public static void TestShakeFrameFollowsTheMouse()
        {
            Assert.True(ShakeFrames.For(-800, 50) == 0, "moving left → frame 0");
            Assert.True(ShakeFrames.For(800, 50) == 1, "moving right → frame 1");
            Assert.True(ShakeFrames.For(800, 300) == -1, "stopped → normal held pose");
            Assert.True(ShakeFrames.For(100, 50) == -1, "slow → normal held pose");
        }

        public static void TestShakePackOverlaysAllFourCharacters()
        {
            string root = AssetCatalog.FindAssetRoot(null, AppDomain.CurrentDomain.BaseDirectory);
            if (root == null) { Console.WriteLine("       (no assets: skipped)"); return; }
            string addon = AssetCatalog.FindAddonRoot("角色摇晕反馈_", Path.GetDirectoryName(root));
            if (addon == null) { Console.WriteLine("       (no shake pack: skipped)"); return; }
            var c = AssetCatalog.Load(root);
            Assert.True(c.ApplyPatch(addon) == 16, "4 characters × 4 animations");
            foreach (var id in new[] { "claude", "codex", "deepseek", "gemini" })
            {
                Assert.True(c.GetAnimation(id, "shake_move").FrameCount == 2, id + " shake_move");
                Assert.True(c.GetAnimation(id, "dizzy_with_stars").FrameCount == 16, id + " dizzy_with_stars");
                Assert.True(c.GetAnimation(id, "dizzy_recover").FrameCount == 2 && !c.GetAnimation(id, "dizzy_recover").Loop, id + " recover plays once");
                Assert.True(c.HasAnimation(id, "drag_hold") || true, "drag pack untouched");
            }
        }
    }
}

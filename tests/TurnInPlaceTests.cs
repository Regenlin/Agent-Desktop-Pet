using System;
using System.Collections.Generic;
using System.Linq;
using AgentPet.Core;

namespace AgentPet.Tests
{
    /// <summary>
    /// Regression: pets "只转身不走". idle_look turns the whole body left and right on the spot; with the old
    /// defaults it played 25 % of idles for 1–3 loops (up to 7 s) while walks came only every ~100 s.
    /// </summary>
    public static class TurnInPlaceTests
    {
        public static void TestLookIdleIsTheOnlyTurnInPlaceIdle()
        {
            Assert.True(IdleScheduler.TurnInPlace.Contains("idle_look"), "idle_look turns on the spot");
            Assert.True(!IdleScheduler.TurnInPlace.Contains("idle_breathe") && !IdleScheduler.TurnInPlace.Contains("idle_bounce"), "others don't");
        }

        public static void TestLookNeverRepeatsWithinTheGap()
        {
            // Even with weights that favour looking, two looks always have TurnGap other idles between them.
            var w = new Dictionary<string, double> { { "idle_breathe", 0.2 }, { "idle_look", 0.6 }, { "idle_bounce", 0.2 } };
            var s = new IdleScheduler(w, new Random(5));
            int since = 99;
            for (int i = 0; i < 20000; i++)
            {
                var v = s.Next();
                if (v == "idle_look")
                {
                    Assert.True(since >= IdleScheduler.TurnGap, "look after only " + since + " other idles");
                    since = 0;
                }
                else since++;
            }
        }

        public static void TestLookPlaysOneLoopOnly()
        {
            var s = new IdleScheduler(PetSettings.DefaultIdleWeights(), new Random(2));
            for (int i = 0; i < 200; i++) Assert.Equal(1, s.NextLoopCount("idle_look"), "one look loop");
            var seen = new HashSet<int>();
            for (int i = 0; i < 300; i++) seen.Add(s.NextLoopCount("idle_breathe"));
            Assert.Equal("1,2,3", string.Join(",", seen.OrderBy(x => x)), "other idles still vary");
        }

        public static void TestTurningIsAShortShareOfIdleTime()
        {
            // Time-weighted: with the new defaults, turning on the spot is at most about a tenth of standing time
            // (old defaults: about 25 %).
            var s = new IdleScheduler(PetSettings.DefaultIdleWeights(), new Random(9));
            double turn = 0, total = 0;
            for (int i = 0; i < 30000; i++)
            {
                var v = s.Next();
                double t = s.NextLoopCount(v) * 2.4;
                total += t;
                if (IdleScheduler.TurnInPlace.Contains(v)) turn += t;
            }
            Assert.True(turn / total < 0.12, "turning share " + (turn / total).ToString("0.000"));
        }

        public static void TestWalksComeMuchMoreOftenByDefault()
        {
            // Expected wait between walks = mean idle delay / probability. Old: 30 s / 0.3 = 100 s.
            var d = PetSettings.CreateDefault();
            double wait = (d.WalkMinIdleSeconds + d.WalkMaxIdleSeconds) / 2.0 / d.WalkProbability;
            Assert.True(wait <= 45, "expected wait " + wait + " s");
        }

        public static void TestOldDefaultSettingsAreMigrated()
        {
            var s = new PetSettings
            {
                Version = 1,
                IdleWeights = new Dictionary<string, double> { { "idle_breathe", 0.6 }, { "idle_look", 0.25 }, { "idle_bounce", 0.15 } },
                WalkProbability = 0.3, WalkMinIdleSeconds = 15, WalkMaxIdleSeconds = 45,
            };
            s.Normalize();
            Assert.Equal(PetSettings.CurrentVersion, s.Version, "version bumped");
            Assert.Near(0.12, s.IdleWeights["idle_look"], 1e-9, "look weight lowered");
            Assert.Near(0.5, s.WalkProbability, 1e-9, "walk probability raised");
            Assert.Equal(10, s.WalkMinIdleSeconds, "min");
            Assert.Equal(30, s.WalkMaxIdleSeconds, "max");
        }

        public static void TestUserChoicesSurviveMigration()
        {
            var s = new PetSettings
            {
                Version = 1,
                IdleWeights = new Dictionary<string, double> { { "idle_breathe", 0.5 }, { "idle_look", 0.5 } },
                WalkProbability = 0.8, WalkMinIdleSeconds = 5, WalkMaxIdleSeconds = 9,
            };
            s.Normalize();
            Assert.Near(0.5, s.IdleWeights["idle_look"], 1e-9, "custom weights kept");
            Assert.Near(0.8, s.WalkProbability, 1e-9, "custom probability kept");
            Assert.Equal(5, s.WalkMinIdleSeconds, "custom min kept");
        }
    }
}

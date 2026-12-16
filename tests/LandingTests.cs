using System;
using System.Linq;
using AgentPet.Core;

namespace AgentPet.Tests
{
    public static class LandingTests
    {
        public static void TestHowSheWasCarriedPicksTheReaction()
        {
            Assert.Equal(LandingKind.Normal, Landing.Classify(1200, 600), "short calm carry");
            Assert.Equal(LandingKind.Long, Landing.Classify(8000, 600), "held a long time");
            Assert.Equal(LandingKind.Shaken, Landing.Classify(800, 4000), "shaken about");
            Assert.Equal(LandingKind.Shaken, Landing.Classify(9000, 4000), "shaking wins over a long hold");
            Assert.Equal(LineKind.DropShaken, Landing.LineFor(LandingKind.Shaken), "dizzy lines");
            Assert.Equal(LineKind.DropLong, Landing.LineFor(LandingKind.Long), "long-hold lines");
            Assert.Equal(LineKind.Drop, Landing.LineFor(LandingKind.Normal), "normal landing lines");
        }

        public static void TestSquashGoesDownReboundsAndSettles()
        {
            double sx, sy;
            Landing.Squash(0, 1, out sx, out sy);
            Assert.True(sy < 0.9 && sx > 1.05, "lands squashed: shorter and wider " + sy + " " + sx);
            double minY = 1, maxY = 1;
            for (int t = 0; t < Landing.SquashMs; t += 5) { Landing.Squash(t, 1, out sx, out sy); minY = Math.Min(minY, sy); maxY = Math.Max(maxY, sy); }
            Assert.True(maxY > 1.005, "one small rebound (taller for a moment)");
            Assert.True(maxY - 1 < 1 - minY, "rebound smaller than the squash");
            Landing.Squash(Landing.SquashMs, 1, out sx, out sy);
            Assert.True(sx == 1 && sy == 1, "settled");
            double soft, hard;
            Landing.Squash(0, Landing.Strength(LandingKind.Normal), out sx, out soft);
            Landing.Squash(0, Landing.Strength(LandingKind.Shaken), out sx, out hard);
            Assert.True(hard < soft, "a rough carry lands harder");
        }

        public static void TestDustFadesOut()
        {
            Assert.Near(0, Landing.Dust(0).Value, 1e-9, "starts");
            Assert.True(Landing.Dust(Landing.DustMs) == null && Landing.Dust(-1) == null, "over");
        }

        public static void TestEveryCharacterHasLandingLines()
        {
            foreach (var id in new[] { "codex", "claude", "deepseek", "gemini" })
                foreach (var k in new[] { LineKind.Drop, LineKind.DropLong, LineKind.DropShaken })
                {
                    var pool = LinePicker.Pool(k, id);
                    Assert.True(pool.Count >= 4, id + " " + k);
                }
            Assert.True(LinePicker.Pool(LineKind.Drop, "gemini").Contains("哼！"), "Gemini lands grumpy");
            Assert.True(!LinePicker.Pool(LineKind.Drop, "claude").Contains("哼！"), "but only Gemini");
        }
    }
}

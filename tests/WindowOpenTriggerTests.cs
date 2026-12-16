using AgentPet.Core;

namespace AgentPet.Tests
{
    public static class WindowOpenTriggerTests
    {
        private static WindowOpenTrigger T() { return new WindowOpenTrigger { DelayMs = 20000, Chance = 0.6 }; }

        public static void TestComesAfterTwentySecondsOpenWhenTheRollHits()
        {
            var t = T();
            Assert.True(!t.Update(0, true, true, true, () => 0.3), "just opened");
            Assert.True(!t.Update(19000, true, false, true, () => 0.3), "19 s: not yet (switching away is fine)");
            Assert.True(t.Update(20000, true, false, true, () => 0.3), "open 20 s and the 60% roll hit: she comes");
            Assert.True(!t.Update(60000, true, true, true, () => 0.3), "only once per opening");
        }

        public static void TestRollMissMeansNotThisTime()
        {
            var t = T();
            t.Update(0, true, true, true, () => 0.9);
            Assert.True(!t.Update(21000, true, true, true, () => 0.9), "roll missed (0.9 ≥ 0.6)");
            Assert.True(!t.Update(90000, true, true, true, () => 0.1), "no second roll while it stays open");
        }

        public static void TestClosingBeforeTwentySecondsCancels()
        {
            var t = T();
            t.Update(0, true, true, true, () => 0.1);
            t.Update(10000, false, false, true, () => 0.1);   // minimised / closed
            Assert.True(!t.Update(21000, true, false, true, () => 0.1), "reopened but not brought to the front yet");
            t.Update(22000, true, true, true, () => 0.1);
            Assert.True(!t.Update(41000, true, true, true, () => 0.1), "19 s into the new opening");
            Assert.True(t.Update(42000, true, true, true, () => 0.1), "20 s into the new opening");
        }

        public static void TestWaitsUntilSheIsFreeButNotForever()
        {
            var t = T();
            t.Update(0, true, true, false, () => 0.1);
            Assert.True(!t.Update(20000, true, true, false, () => 0.1) && t.Pending, "she is working: wait");
            Assert.True(t.Update(50000, true, true, true, () => 0.1), "free again: she comes");
            var late = T();
            late.Update(0, true, true, false, () => 0.1);
            late.Update(20000, true, true, false, () => 0.1);
            Assert.True(!late.Update(200000, true, true, true, () => 0.1), "busy for over two minutes: dropped");
        }

        public static void TestNeverOpenedNeverComes()
        {
            var t = T();
            for (long ms = 0; ms < 100000; ms += 1000) Assert.True(!t.Update(ms, false, false, true, () => 0.0), "no window");
        }
    }
}

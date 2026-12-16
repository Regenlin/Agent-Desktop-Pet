using System;
using AgentPet.Core;

namespace AgentPet.Tests
{
    public static class PeekTests
    {
        public static void TestSinksSoTheChestMeetsTheEdge()
        {
            int px = 256, bubble = 72;
            // Standing on the box: the box's top edge is at feet-minus-SinkIn in the window.
            double edgeInWindow = bubble + px * (InputBoxes.FeetY - InputBoxes.SinkIn);
            double chestAfter = bubble + px * Peek.EdgeAt + Peek.SinkDepth(px);
            Assert.Near(edgeInWindow, chestAfter, 1, "after sinking, her chest is level with the box edge");
            Assert.True(Peek.EdgeAt > 0.45 && Peek.EdgeAt < 0.65, "head and shoulders show, legs hidden");
        }

        public static void TestSinkTypingLiftAndClimbOut()
        {
            int px = 256, depth = Peek.SinkDepth(px);
            Assert.Near(0, Peek.Offset(0, 0, -1, depth, 0, px, false), 1e-9, "starts standing on the edge");
            Assert.Near(depth, Peek.Offset(Peek.SinkMs, 0, -1, depth, 0, px, false), 1e-6, "fully sunk");
            double lift = 0;
            for (int i = 0; i < 20; i++) lift = Peek.StepLift(lift, true, px, 50);
            Assert.Near(Peek.TypingLift * px, lift, 0.5, "typing: pops up");
            double typingOffset = Peek.Offset(5000, 0, -1, depth, lift, px, false);
            Assert.True(typingOffset < depth - 15, "higher while you type");
            for (int i = 0; i < 20; i++) lift = Peek.StepLift(lift, false, px, 50);
            Assert.True(lift < 0.5, "settles back when you stop");
            Assert.Near(0, Peek.Offset(10000, 0, 9000, depth, 0, px, false), 1e-9, "climbs back out before leaving");
        }

        public static void TestNodOnlyWhileTyping()
        {
            int px = 256, depth = Peek.SinkDepth(px);
            double a = Peek.Offset(2000, 0, -1, depth, 0, px, false), b = Peek.Offset(2090, 0, -1, depth, 0, px, false);
            Assert.Near(a, b, 1e-9, "still when you aren't typing");
            double c = Peek.Offset(2000, 0, -1, depth, 20, px, true), d = Peek.Offset(2090, 0, -1, depth, 20, px, true);
            Assert.True(Math.Abs(c - d) > 0.5, "nods while you type");
        }

        public static void TestTypingNeedsForegroundAndKeysNotMouse()
        {
            var t = new TypingDetector();
            Assert.True(!t.Sample(0, true, 100, 50, 50), "first sample only primes");
            Assert.True(t.Sample(500, true, 480, 50, 50), "input time moved, mouse still, her window in front: typing");
            Assert.True(t.Sample(1000, true, 480, 50, 50), "held briefly after the last key");
            Assert.True(!t.Sample(2600, true, 480, 50, 50), "stopped typing");
            Assert.True(!t.Sample(3000, true, 2900, 80, 60), "mouse moved: that was the mouse, not typing");
            Assert.True(!t.Sample(3500, false, 3400, 80, 60), "another window in front: not typing to her");
            Assert.True(t.Sample(4000, true, 3900, 80, 60), "back in front and typing");
        }
    }
}

namespace AgentPet.Tests
{
    public static class TypingReactionTests
    {
        public static void TestReactsEveryFiveSecondsWhileTyping()
        {
            var r = new AgentPet.Core.TypingReactions();
            int n = 0;
            for (long ms = 0; ms <= 20000; ms += 500) if (r.Due(ms, true)) n++;
            Assert.True(n == 5, "0, 5, 10, 15, 20 s: five reactions while you keep typing, got " + n);
        }

        public static void TestQuietWhenYouStopAndBackWhenYouResume()
        {
            var r = new AgentPet.Core.TypingReactions();
            Assert.True(r.Due(0, true), "right away when you start");
            Assert.True(!r.Due(6000, false), "not while you aren't typing");
            Assert.True(r.Due(7000, true), "typing again after the 5 s gap: reacts at once");
            Assert.True(!r.Due(9000, true), "but never more often than every 5 s");
        }

        public static void TestHopIsShortAndUpward()
        {
            Assert.True(AgentPet.Core.Peek.Hop(AgentPet.Core.Peek.HopMs / 2, 256) > 10, "hops up");
            Assert.True(AgentPet.Core.Peek.Hop(AgentPet.Core.Peek.HopMs, 256) == 0, "and is done quickly");
        }
    }

    public static class SendKeyWatchTests
    {
        public static void TestEnterInHerWindowMeansSent()
        {
            var w = new SendKeyWatch();
            w.Reset();
            Assert.True(!w.Update(true, false, true), "Enter already held when she sat down does not count");
            Assert.True(!w.Update(false, false, true), "released");
            Assert.True(w.Update(true, false, true), "Enter pressed in her agent's window: sent");
            Assert.True(!w.Update(true, false, true), "holding it is still one send");
            w.Update(false, false, true);
            Assert.True(!w.Update(true, true, true), "Shift+Enter is a new line, not a send");
            w.Update(false, false, true);
            Assert.True(!w.Update(true, false, false), "Enter in some other window does not count");
        }

        public static void TestGlideFollowsTheBoxSmoothly()
        {
            double y = 1000;
            y = Peek.Glide(y, 960, 16);
            Assert.True(y < 1000 && y > 960, "moves part of the way in one frame: " + y);
            for (int t = 16; t < 400; t += 16) y = Peek.Glide(y, 960, 16);
            Assert.Equal(960.0, y, "arrives within 0.4 s");
            Assert.Equal(960.0, Peek.Glide(960, 960, 16), "stays put once there");
            Assert.Equal(1000.0, Peek.Glide(1000, 960, 0), "no time, no move");
        }
    }
}

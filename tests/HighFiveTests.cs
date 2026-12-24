using System;
using System.Collections.Generic;
using System.Linq;
using AgentPet.Core;

namespace AgentPet.Tests
{
    public static class HighFiveTests
    {
        private static readonly IntRect Area = new IntRect(0, 0, 2560, 1392);

        public static void TestVisitorStandsBesideTheTargetWithHandsMeeting()
        {
            int px = 256, w = 256, h = 330;
            // Visitor coming from the left ends up on the left, centres Gap apart, feet level.
            var s = HighFive.Spot(200, w, h, 1000, 600, w, h, px, Area);
            double vc = s[0] + w / 2.0, tc = 1000 + w / 2.0;
            Assert.Near(tc - HighFive.Gap * px, vc, 1, "left of the target, hands' distance apart");
            Assert.Equal(600.0, s[1], "feet level with the target's");
            // From the right: on the right.
            s = HighFive.Spot(1800, w, h, 1000, 600, w, h, px, Area);
            Assert.Near(tc + HighFive.Gap * px, s[0] + w / 2.0, 1, "right of the target");
            // Bodies (0.46 wide) don't overlap there, so nobody is pushed apart afterwards.
            var a = Collision.Body(s[0], s[1], px, h - px);
            var b = Collision.Body(1000, 600, px, h - px);
            Assert.True(!Collision.Overlaps(a, b), "bodies just apart");
        }

        public static void TestSpotFlipsSideAtTheScreenEdge()
        {
            int px = 256, w = 256, h = 330;
            // Target at the far left edge: a visitor from the left goes to its right side instead.
            var s = HighFive.Spot(0, w, h, 0, 600, w, h, px, Area);
            Assert.True(s != null && s[0] > 0, "other side");
            Assert.True(HighFive.Spot(0, w, h, 0, 600, w, h, px, new IntRect(0, 0, 300, 1392)) == null, "no room on either side");
        }

        public static void TestLeftPetAsDrawnRightPetMirrored()
        {
            List<Beat> l, r;
            HighFive.Scripts("来击个掌！", "耶！", out l, out r);
            Assert.True(l[0].Anim == HighFive.Anim && !l[0].Mirror, "left one raises the hand on the frame's right, toward the partner");
            Assert.True(r[0].Anim == HighFive.Anim && r[0].Mirror, "right one is mirrored so the hands meet");
            Assert.Equal(l[0].AtMs, r[0].AtMs, "together");
            Assert.True(l.Any(b => b.Bubble == "来击个掌！") && r.Any(b => b.Bubble == "耶！"), "both say something");
            Assert.True(InteractionCoordinator.ScriptLengthMs(l) > 1620, "at least one full pass of the 1.62 s animation");
        }

        public static void TestGreetingWavesTowardEachOther()
        {
            var a = new PetSnapshot { Key = "a", Status = PetStatus.Running, StatusCapable = true, CenterX = 500, Bottom = 900, Width = 256 };
            var b = new PetSnapshot { Key = "b", Status = PetStatus.Running, StatusCapable = true, CenterX = 800, Bottom = 900, Width = 256 };
            var p = InteractionCoordinator.BuildPlan(PairRule.IdleGreeting, a, b);
            var wa = p.BeatsA.First(x => x.Anim == HighFive.WaveAnim);
            var wb = p.BeatsB.First(x => x.Anim == HighFive.WaveAnim);
            Assert.True(!wa.Mirror, "A (left) waves to the right, as drawn");
            Assert.True(wb.Mirror, "B (right) waves back to the left, mirrored");
            Assert.True(wb.AtMs > wa.AtMs, "B answers after A");
            p = InteractionCoordinator.BuildPlan(PairRule.IdleGreeting, b, a);
            Assert.True(p.BeatsA.First(x => x.Anim == HighFive.WaveAnim).Mirror, "greeter on the right mirrors");
        }

        public static void TestMenuOnlyRefusesWhenItReallyCant()
        {
            foreach (var s in new[] { PetStatus.Running, PetStatus.Thinking, PetStatus.Working, PetStatus.Done })
                Assert.True(HighFive.MenuBlock(s, false) == null, s + " can be picked");
            Assert.True(HighFive.MenuBlock(PetStatus.Waiting, false) != null, "waiting for you: no");
            Assert.True(HighFive.MenuBlock(PetStatus.Error, false) != null, "error: no");
            Assert.True(HighFive.MenuBlock(PetStatus.Running, true) != null, "held: no");
        }

        public static void TestTheIdleOneWalks()
        {
            Assert.Equal(1, HighFive.WhoWalks(PetStatus.Running, PetStatus.Working), "the asked one goes to the worker");
            Assert.Equal(1, HighFive.WhoWalks(PetStatus.Running, PetStatus.Running), "both free: the asked one goes");
            Assert.Equal(2, HighFive.WhoWalks(PetStatus.Working, PetStatus.Running), "she works: the other comes over");
            Assert.Equal(0, HighFive.WhoWalks(PetStatus.Working, PetStatus.Thinking), "both at work");
        }

        public static void TestHighFiveShareDefaultsAndClamps()
        {
            Assert.Near(0.5, new PetSettings().HighFiveShare, 1e-9, "half of the greetings");
            var s = new PetSettings { HighFiveShare = 3 };
            s.Normalize();
            Assert.Near(0.5, s.HighFiveShare, 1e-9, "out of range → default");
        }
    }
}

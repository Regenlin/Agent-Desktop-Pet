using System;
using System.Collections.Generic;
using AgentPet.Core;

namespace AgentPet.Tests
{
    public static class MoveModeTests
    {
        private static readonly IntRect Area = new IntRect(0, 0, 2560, 1392);

        public static void TestDefaultModeIsWander()
        {
            var s = PetSettings.CreateDefault();
            Assert.Equal(MoveModes.Wander, s.MoveMode, "default");
            s.MoveMode = "fly"; s.Normalize();
            Assert.Equal(MoveModes.Wander, s.MoveMode, "invalid value repaired");
        }

        public static void TestModesHaveChineseLabels()
        {
            Assert.Equal("原地待命", MoveModes.Label(MoveModes.Stay), "stay");
            Assert.Equal("到处走动", MoveModes.Label(MoveModes.Wander), "wander");
            Assert.Equal("跟随鼠标", MoveModes.Label(MoveModes.Follow), "follow");
        }

        public static void TestOldWalkSwitchMigrates()
        {
            var off = new PetSettings { Version = 2, WalkEnabled = false };
            off.Normalize();
            Assert.Equal(MoveModes.Stay, off.MoveMode, "walking off → stay in place");
            var on = new PetSettings { Version = 2, WalkEnabled = true };
            on.Normalize();
            Assert.Equal(MoveModes.Wander, on.MoveMode, "walking on → wander");
            var chosen = new PetSettings { Version = 3, WalkEnabled = false, MoveMode = MoveModes.Follow };
            chosen.Normalize();
            Assert.Equal(MoveModes.Follow, chosen.MoveMode, "a v3 choice is kept");
        }

        public static void TestSlotsAlternateSidesAndNeverRepeat()
        {
            var seen = new HashSet<double>();
            for (int i = 0; i < 6; i++)
            {
                double o = FollowPlanner.SlotOffset(i);
                Assert.True(seen.Add(o), "slot " + i + " distinct");
                Assert.True(Math.Abs(o) >= 0.8, "never on top of the cursor");
            }
            Assert.True(FollowPlanner.SlotOffset(0) < 0 && FollowPlanner.SlotOffset(1) > 0, "left, then right");
        }

        public static void TestTargetPutsBodyBesideTheCursor()
        {
            int charPx = 256, bubbleH = 80;
            var t = FollowPlanner.Target(1200, 700, 0, charPx, bubbleH, 256, 336, Area);
            var body = Collision.Body(t[0], t[1], charPx, bubbleH);
            double cx = body.X + body.Width / 2.0, cy = body.Y + body.Height / 2.0;
            Assert.Near(1200 - 0.8 * body.Width, cx, 1.0, "body centre left of the cursor");
            Assert.Near(700, cy, 1.0, "body centre at cursor height");
            Assert.True(body.Right < 1200, "cursor not covered by the body");
        }

        public static void TestTwoPetsFollowingDoNotOverlap()
        {
            int charPx = 256, bubbleH = 80;
            var a = FollowPlanner.Target(1200, 700, 0, charPx, bubbleH, 256, 336, Area);
            var b = FollowPlanner.Target(1200, 700, 1, charPx, bubbleH, 256, 336, Area);
            var c = FollowPlanner.Target(1200, 700, 2, charPx, bubbleH, 256, 336, Area);
            var ba = Collision.Body(a[0], a[1], charPx, bubbleH);
            var bb = Collision.Body(b[0], b[1], charPx, bubbleH);
            var bc = Collision.Body(c[0], c[1], charPx, bubbleH);
            Assert.True(!Collision.Overlaps(ba, bb) && !Collision.Overlaps(ba, bc) && !Collision.Overlaps(bb, bc), "bodies apart");
        }

        public static void TestTargetStaysInsideTheWorkArea()
        {
            var t = FollowPlanner.Target(5, 5, 0, 256, 80, 256, 336, Area);
            Assert.True(t[0] >= 0 && t[1] >= 0, "clamped at the top-left corner");
            t = FollowPlanner.Target(2555, 1390, 1, 256, 80, 256, 336, Area);
            Assert.True(t[0] + 256 <= Area.Right && t[1] + 336 <= Area.Bottom, "clamped at the bottom-right corner");
        }

        public static void TestSmallMouseMovesDoNotStartAWalk()
        {
            double d = FollowPlanner.StartDistance(256);
            Assert.True(!FollowPlanner.ShouldStart(100, 100, 100 + d * 0.6, 100, 256), "small move ignored");
            Assert.True(FollowPlanner.ShouldStart(100, 100, 100 + d * 1.5, 100, 256), "real move followed");
        }

        public static void TestSlotsFollowLeftToRightOrderSoPathsDontCross()
        {
            // The regression seen live: claude (far right) was sent to the far-left slot and kept bumping into codex.
            var xs = new List<KeyValuePair<string, double>>
            {
                new KeyValuePair<string, double>("claude", 2280), new KeyValuePair<string, double>("codex", 1950),
                new KeyValuePair<string, double>("deepseek", 1630),
            };
            var s = FollowPlanner.AssignSlots(xs);
            Assert.True(FollowPlanner.SlotOffset(s["deepseek"]) < FollowPlanner.SlotOffset(s["codex"])
                && FollowPlanner.SlotOffset(s["codex"]) < FollowPlanner.SlotOffset(s["claude"]), "left-to-right kept");
            Assert.Equal(3, new HashSet<int>(s.Values).Count, "one slot each");
        }

        public static void TestEachCharacterCanHaveItsOwnMode()
        {
            var s = PetSettings.CreateDefault();
            s.MoveMode = MoveModes.Wander;
            s.MoveModeByAgent["claude"] = MoveModes.Follow;
            s.MoveModeByAgent["codex"] = MoveModes.Stay;
            Assert.Equal(MoveModes.Follow, s.ModeFor("claude"), "claude follows");
            Assert.Equal(MoveModes.Stay, s.ModeFor("codex"), "codex stays");
            Assert.Equal(MoveModes.Wander, s.ModeFor("deepseek"), "others use the common mode");
            Assert.Equal(MoveModes.Wander, s.ModeFor(null), "unknown → common mode");
        }

        public static void TestBadPerCharacterValuesAreDropped()
        {
            var s = PetSettings.CreateDefault();
            s.MoveModeByAgent["gemini"] = "teleport";
            s.MoveModeByAgent["claude"] = MoveModes.Stay;
            s.Normalize();
            Assert.True(!s.MoveModeByAgent.ContainsKey("gemini"), "invalid entry removed");
            Assert.Equal(MoveModes.Stay, s.ModeFor("claude"), "valid entry kept");
            var old = new PetSettings { Version = 3, MoveMode = MoveModes.Follow };
            old.Normalize();
            Assert.True(old.MoveModeByAgent != null && old.MoveModeByAgent.Count == 0, "older files get an empty map");
        }
    }
}


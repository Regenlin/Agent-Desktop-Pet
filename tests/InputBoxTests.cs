using System.Collections.Generic;
using AgentPet.Core;

namespace AgentPet.Tests
{
    public static class InputBoxTests
    {
        private static readonly IntRect Win = new IntRect(126, 132, 1823, 1215);

        public static void TestPicksTheChatBoxNotOtherFields()
        {
            var boxes = new List<InputBoxCandidate>
            {
                new InputBoxCandidate { Rect = new IntRect(300, 180, 400, 30) },                    // search field at the top
                new InputBoxCandidate { Rect = new IntRect(629, 1228, 603, 32) },                   // chat input (left pane)
                new InputBoxCandidate { Rect = new IntRect(1335, 1228, 508, 32) },                  // chat input (right pane)
                new InputBoxCandidate { Rect = new IntRect(700, 600, 300, 30), Password = true },   // never a password box
                new InputBoxCandidate { Rect = new IntRect(700, 700, 60, 20) },                     // too small
            };
            var r = InputBoxes.Pick(boxes, Win, 150);
            Assert.True(r.X == 629 && r.Y == 1228, "lowest, then widest: the main chat input");
            boxes[2].HasFocus = true;
            Assert.Equal(1335, InputBoxes.Pick(boxes, Win, 150).X, "the box you are typing in wins");
        }

        public static void TestNothingUsableMeansNoVisit()
        {
            Assert.True(InputBoxes.Pick(new List<InputBoxCandidate>(), Win, 150) == null, "no boxes");
            var outside = new List<InputBoxCandidate> { new InputBoxCandidate { Rect = new IntRect(3000, 500, 400, 30) } };
            Assert.True(InputBoxes.Pick(outside, Win, 150) == null, "box outside the window");
            var disabled = new List<InputBoxCandidate> { new InputBoxCandidate { Rect = new IntRect(629, 1228, 603, 32), Enabled = false } };
            Assert.True(InputBoxes.Pick(disabled, Win, 150) == null, "disabled box");
        }

        public static void TestSitsOnTheTopEdgeNearTheRightEnd()
        {
            var box = new IntRect(629, 1228, 603, 32);
            int px = 240, bubble = 72, w = 240, h = 312;
            var spot = InputBoxes.Spot(box, px, bubble, w, h, new IntRect(0, 0, 2560, 1392));
            Assert.True(spot != null, "fits");
            double feet = spot[1] + bubble + px * InputBoxes.FeetY;
            Assert.Near(InputBoxes.EdgeY(box) + px * InputBoxes.SinkIn, feet, 1, "feet just on the box's top edge");
            Assert.True(InputBoxes.EdgeY(box) < box.Y && InputBoxes.EdgeY(box) >= box.Y - 30, "edge a little above the editable area (the card border)");
            double centre = spot[0] + w / 2.0;
            Assert.True(centre > box.X + box.Width / 2.0 && centre < box.Right, "on the right half, away from the text being typed");
        }

        public static void TestNoRoomNoVisit()
        {
            Assert.True(InputBoxes.Spot(new IntRect(100, 1228, 100, 32), 240, 72, 240, 312, new IntRect(0, 0, 2560, 1392)) == null, "box narrower than she is");
            Assert.True(InputBoxes.Spot(new IntRect(100, 150, 600, 32), 240, 72, 240, 312, new IntRect(0, 0, 2560, 1392)) == null, "box at the very top: she'd stick out of the screen");
        }

        public static void TestFollowsTheBoxWhenItGrowsWithMoreLines()
        {
            // Claude's input: one line, then the text wraps and the box grows upward by a line, then two.
            var one = new IntRect(629, 1228, 603, 32);
            int pad = InputBoxes.Pad(one), px = 240, bubble = 72, w = 240, h = 312;
            var area = new IntRect(0, 0, 2560, 1392);
            var sat = InputBoxes.Spot(one, px, bubble, w, h, area);
            int edge; bool leave;
            Assert.True(InputBoxes.Follow(one, new IntRect(630, 1229, 602, 32), pad, 2, px, bubble, w, h, area, out edge, out leave) == null && !leave,
                        "a pixel of jitter: stay");
            var two = new IntRect(629, 1200, 603, 60);
            var spot = InputBoxes.Follow(one, two, pad, 2, px, bubble, w, h, area, out edge, out leave);
            Assert.True(spot != null && !leave, "box grew: move");
            Assert.Equal(two.Y - pad, edge, "the edge moves up with the box (same card padding)");
            Assert.Near(sat[1] - 28, spot[1], 1, "she moves up exactly as much as the box grew");
            Assert.Near(sat[0], spot[0], 1, "same place along the box");
            double feet = spot[1] + bubble + px * InputBoxes.FeetY;
            Assert.True(feet - px * InputBoxes.SinkIn <= two.Y, "she stays above the text, never on it");
            // Lines deleted again: back down.
            var back = InputBoxes.Follow(two, one, pad, 2, px, bubble, w, h, area, out edge, out leave);
            Assert.Near(sat[1], back[1], 1, "back where she sat");
            // Grown so tall she'd stick out of the top of the screen: she climbs out instead.
            var huge = new IntRect(629, 200, 603, 1060);
            Assert.True(InputBoxes.Follow(one, huge, pad, 2, px, bubble, w, h, area, out edge, out leave) == null && leave, "too tall: leave");
        }

        public static void TestPickCandidateKeepsTheElement()
        {
            var el = new object();
            var boxes = new List<InputBoxCandidate> { new InputBoxCandidate { Rect = new IntRect(629, 1228, 603, 32), Source = el } };
            Assert.True(InputBoxes.PickCandidate(boxes, Win, 150).Source == el, "the element comes along for re-reading");
        }

        public static void TestWindowMoveDetection()
        {
            Assert.True(InputBoxes.SameRect(new IntRect(10, 10, 100, 100), new IntRect(11, 9, 100, 101), 2), "jitter ignored");
            Assert.True(!InputBoxes.SameRect(new IntRect(10, 10, 100, 100), new IntRect(40, 10, 100, 100), 2), "moved");
        }
    }
}

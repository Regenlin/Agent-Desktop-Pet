using System;
using System.Collections.Generic;

namespace AgentPet.Core
{
    /// <summary>
    /// Two pets high-five (interact_highfive) and wave at each other (interact_wave). Both gestures are drawn with the
    /// raised hand on the right of the frame, so the pet on the right is mirrored: the hands then meet in the middle.
    /// Pure geometry and scripts; the app does the walking.
    /// </summary>
    public static class HighFive
    {
        public const string Anim = "interact_highfive";
        public const string WaveAnim = "interact_wave";
        /// <summary>Centre-to-centre distance (fraction of the display size) where the raised hands touch.</summary>
        public const double Gap = 0.56;
        /// <summary>One pass of interact_highfive is 1.62 s; play it a little over once.</summary>
        public const int PlayMs = 1900;

        /// <summary>
        /// Where the visitor's window goes to stand beside the target, feet level with the target's: on the side
        /// she is already on, or the other side when that one is off the work area. Null when neither side fits.
        /// </summary>
        public static double[] Spot(double visitorLeft, int visitorW, int visitorH,
                                    double targetLeft, double targetTop, int targetW, int targetH, int charPx, IntRect area)
        {
            double targetCx = targetLeft + targetW / 2.0;
            double visitorCx = visitorLeft + visitorW / 2.0;
            int side = visitorCx <= targetCx ? -1 : 1;
            double y = targetTop + targetH - visitorH;
            for (int i = 0; i < 2; i++, side = -side)
            {
                double x = Math.Round(targetCx + side * Gap * charPx - visitorW / 2.0);
                if (area == null || (x >= area.X && x + visitorW <= area.Right && y >= area.Y && y + visitorH <= area.Bottom + charPx * 0.1))
                    return new[] { x, Math.Round(y) };
            }
            return null;
        }

        /// <summary>
        /// The high-five itself, for the pet on the left (unmirrored) and the one on the right (mirrored), then a
        /// happy bounce each. <paramref name="leftLine"/> / <paramref name="rightLine"/> pop as bubbles.
        /// </summary>
        public static void Scripts(string leftLine, string rightLine, out List<Beat> left, out List<Beat> right)
        {
            left = new List<Beat>
            {
                new Beat { AtMs = 0, DurationMs = PlayMs, Anim = Anim, Bubble = leftLine, BubbleMs = 1800 },
                new Beat { AtMs = PlayMs, DurationMs = 1000, Anim = "idle_bounce" },
            };
            right = new List<Beat>
            {
                new Beat { AtMs = 0, DurationMs = PlayMs, Anim = Anim, Mirror = true },
                new Beat { AtMs = 500, DurationMs = 0, Bubble = rightLine, BubbleMs = 1800 },
                new Beat { AtMs = PlayMs, DurationMs = 1000, Anim = "idle_bounce" },
            };
        }

        /// <summary>The partner stands still, facing the visitor, while the visitor walks over (at most <paramref name="waitMs"/>).</summary>
        public static List<Beat> WaitFor(int toVisitor, int waitMs, string line)
        {
            return new List<Beat> { new Beat { AtMs = 0, DurationMs = Math.Max(500, waitMs), Face = toVisitor, Bubble = line, BubbleMs = 1600 } };
        }

        /// <summary>A wave toward the partner: the raised hand is on the frame's right, so mirror when the partner is on the left.</summary>
        public static Beat Wave(int atMs, int toPartner, string bubble)
        {
            return new Beat { AtMs = atMs, DurationMs = 1800, Anim = WaveAnim, Mirror = toPartner < 0, Bubble = bubble, BubbleMs = 1800 };
        }

        /// <summary>
        /// Why this pet can't be picked for a high-five from the menu right now, or null when she can. Walking,
        /// napping, peeking, playing or working is no reason: she is called over (or visited at her work).
        /// </summary>
        public static string MenuBlock(PetStatus status, bool held)
        {
            if (held) return "正被拎着或在预览";
            if (status == PetStatus.Waiting) return "在等你确认";
            if (status == PetStatus.Error) return "出错了";
            return null;
        }

        /// <summary>Only an idle pet can walk: 1 = the asked one goes, 2 = she is at work so the other comes over, 0 = nobody can.</summary>
        public static int WhoWalks(PetStatus asked, PetStatus other)
        {
            return asked == PetStatus.Running ? 1 : other == PetStatus.Running ? 2 : 0;
        }

        public static readonly string[] Calls = { "来击个掌！", "耶～击掌！", "give me five！", "啪！" };
        public static readonly string[] Answers = { "耶！", "啪～", "好嘞！", "嘿嘿～" };
    }
}

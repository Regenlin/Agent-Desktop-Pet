using System;
using System.Collections.Generic;
using System.Linq;

namespace AgentPet.Core
{
    /// <summary>An editable box found in an agent's own window (screen px). Only type, position and focus are known.</summary>
    public class InputBoxCandidate
    {
        public IntRect Rect;
        public bool Focusable = true, Enabled = true, Password, HasFocus;
        /// <summary>Whatever the finder wants to keep for re-reading this box later (the UI Automation element).</summary>
        public object Source;
    }

    /// <summary>
    /// Picks the message box in an agent window and where a pet sits on it. Pure geometry; the boxes come from UI
    /// Automation (control type and bounds only; their text is never read).
    /// </summary>
    public static class InputBoxes
    {
        /// <summary>
        /// The chat input: an enabled, focusable, non-password edit box inside the window, at least
        /// <paramref name="minWidth"/> wide and 14–400 px tall. The focused one wins, else the lowest
        /// (chat inputs sit at the bottom), then the widest. Null when none fits.
        /// </summary>
        public static IntRect Pick(IList<InputBoxCandidate> boxes, IntRect window, int minWidth)
        {
            var c = PickCandidate(boxes, window, minWidth);
            return c != null ? c.Rect : null;
        }

        /// <summary>As <see cref="Pick"/>, but returns the whole candidate (with its <see cref="InputBoxCandidate.Source"/>).</summary>
        public static InputBoxCandidate PickCandidate(IList<InputBoxCandidate> boxes, IntRect window, int minWidth)
        {
            if (boxes == null || window == null) return null;
            var ok = boxes.Where(b => b.Rect != null && b.Enabled && b.Focusable && !b.Password
                                      && b.Rect.Width >= minWidth && b.Rect.Height >= 14 && b.Rect.Height <= 400
                                      && b.Rect.X >= window.X - 2 && b.Rect.Right <= window.Right + 2
                                      && b.Rect.Y >= window.Y - 2 && b.Rect.Bottom <= window.Bottom + 2).ToList();
            if (ok.Count == 0) return null;
            var focused = ok.FirstOrDefault(b => b.HasFocus);
            if (focused != null) return focused;
            return ok.OrderByDescending(b => b.Rect.Bottom).ThenByDescending(b => b.Rect.Width).First();
        }

        /// <summary>Frame-relative height of the feet (pivot y 480 of 512).</summary>
        public const double FeetY = 480.0 / 512.0;
        /// <summary>The pet sits this far into the box (fraction of the display size), so she looks perched on it.</summary>
        public const double SinkIn = 0.04;

        /// <summary>
        /// Pet window position so she sits on the box's top edge near its right end (the text starts on the left, so
        /// she doesn't cover what is being typed). Null when the box is too narrow or the spot is off the work area.
        /// </summary>
        public static double[] Spot(IntRect box, int charPx, int bubbleH, int winW, int winH, IntRect area)
        {
            if (box == null) return null;
            return SpotAtEdge(box, EdgeY(box), charPx, bubbleH, winW, winH, area);
        }

        /// <summary>As <see cref="Spot"/>, with the box's visible top edge given (screen y).</summary>
        public static double[] SpotAtEdge(IntRect box, int edgeY, int charPx, int bubbleH, int winW, int winH, IntRect area)
        {
            if (box == null || box.Width < charPx * 0.6) return null;
            double centerX = box.Right - Math.Max(charPx * 0.32, Math.Min(box.Width * 0.18, charPx * 0.6));
            double x = Math.Round(centerX - winW / 2.0);
            double y = Math.Round(edgeY + charPx * SinkIn - bubbleH - charPx * FeetY);
            if (area != null)
            {
                if (y < area.Y || y + winH > area.Bottom + charPx * 0.2) return null;
                x = Math.Max(area.X, Math.Min(area.Right - winW, x));
            }
            return new[] { x, y };
        }

        /// <summary>
        /// The visible top edge of the input: the editable area usually sits inside a rounded card with some padding,
        /// so the edge used is half the editor's height above it.
        /// </summary>
        public static int EdgeY(IntRect box) { return box.Y - Pad(box); }

        /// <summary>
        /// The card padding above the editable area, judged once from the box as first seen. It stays the same while
        /// the box grows with more lines, so the edge then is simply <c>box.Y - pad</c>.
        /// </summary>
        public static int Pad(IntRect box) { return (int)Math.Round(Math.Min(box.Height, 60) * 0.5); }

        /// <summary>
        /// The box changed while she sits on it (typing wrapped onto more lines, or lines were deleted): the new
        /// window position, with <paramref name="edgeY"/> the new top edge. Null when nothing that matters moved
        /// (within <paramref name="tolerance"/> px), or, with <paramref name="leave"/> set, when the new spot doesn't
        /// fit (the box grew too tall), so she gets out.
        /// </summary>
        public static double[] Follow(IntRect sat, IntRect now, int pad, int tolerance, int charPx, int bubbleH, int winW, int winH,
                                      IntRect area, out int edgeY, out bool leave)
        {
            edgeY = 0; leave = false;
            if (sat == null || now == null) return null;
            if (Math.Abs(sat.Y - now.Y) <= tolerance && Math.Abs(sat.Right - now.Right) <= tolerance
                && Math.Abs(sat.Width - now.Width) <= tolerance) return null;
            edgeY = now.Y - pad;
            var spot = SpotAtEdge(now, edgeY, charPx, bubbleH, winW, winH, area);
            if (spot == null) leave = true;
            return spot;
        }

        public static bool SameRect(IntRect a, IntRect b, int tolerance)
        {
            if (a == null || b == null) return false;
            return Math.Abs(a.X - b.X) <= tolerance && Math.Abs(a.Y - b.Y) <= tolerance
                && Math.Abs(a.Width - b.Width) <= tolerance && Math.Abs(a.Height - b.Height) <= tolerance;
        }
    }
}

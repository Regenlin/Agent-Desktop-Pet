using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AgentPet.Core
{
    /// <summary>Where a pet window must stand to inspect / lean on a desktop icon.</summary>
    public class IconSpot
    {
        public double X, Y;       // window top-left (physical px)
        public bool Mirror;       // pose drawn mirrored (icon on the pet's left)
    }

    public static class IconPlacement
    {
        /// <summary>
        /// Window position so the real icon's top-left lands on iconAnchor.rect's top-left (scaled from 512 px frame
        /// space to the displayed size). The poses face right, so the pet normally stands left of the icon; if its
        /// body wouldn't fit in the work area there, the pose is mirrored and the icon's top-right is aligned with
        /// the mirrored rect instead. Returns null when neither side fits (e.g. an icon in the top row).
        /// The icon itself is never scaled or moved.
        /// </summary>
        public static IconSpot Compute(IntRect icon, IntRect anchor, int frameSize, int charPx, int bubbleH, IntRect area,
                                       int offsetX = 0, int offsetY = 0)
        {
            if (frameSize <= 0) frameSize = 512;
            double s = charPx / (double)frameSize;
            double y = icon.Y - anchor.Y * s - bubbleH + offsetY;
            var normal = new IconSpot { X = icon.X - anchor.X * s + offsetX, Y = y, Mirror = false };
            var mirrored = new IconSpot { X = icon.Right - (frameSize - anchor.X) * s - offsetX, Y = y, Mirror = true };
            bool nOk = Fits(normal, charPx, bubbleH, area), mOk = Fits(mirrored, charPx, bubbleH, area);
            if (nOk) return normal;
            if (mOk) return mirrored;
            return null;
        }

        /// <summary>The character's body (and so the pose) must be fully inside the work area.</summary>
        public static bool Fits(IconSpot spot, int charPx, int bubbleH, IntRect area)
        {
            var b = Collision.Body(spot.X, spot.Y, charPx, bubbleH);
            return b.X >= area.X && b.Right <= area.Right && b.Y >= area.Y && b.Bottom <= area.Bottom;
        }
    }

    /// <summary>Which desktop shortcut belongs to which agent by default.</summary>
    public static class IconTargets
    {
        private static readonly Dictionary<string, string[]> Keywords = new Dictionary<string, string[]>
        {
            { "claude", new[] { "claude" } },
            { "codex", new[] { "codex", "chatgpt" } },
            { "deepseek", new[] { "deepseek", "dsh" } },
            { "gemini", new[] { "gemini" } },
        };

        /// <summary>
        /// The configured shortcut (matched by its full parsing path), or else the first desktop item whose name or
        /// file name contains one of the agent's keywords. Null when there is none.
        /// </summary>
        public static DesktopIcon Resolve(string agentType, string configured, IList<DesktopIcon> icons)
        {
            if (icons == null) return null;
            if (!string.IsNullOrEmpty(configured))
                return icons.FirstOrDefault(i => string.Equals(i.ParsingName, configured, StringComparison.OrdinalIgnoreCase));
            string[] words;
            if (!Keywords.TryGetValue(agentType ?? "", out words)) return null;
            foreach (var i in icons)
            {
                var name = (i.Name ?? "") + " " + SafeFileName(i.ParsingName);
                if (words.Any(w => name.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0)) return i;
            }
            return null;
        }

        private static string SafeFileName(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            try { return Path.GetFileName(path); } catch (ArgumentException) { return path; }
        }

        /// <summary>The same icon is still in the same place (Explorer may have re-laid out the desktop).</summary>
        public static bool SamePlace(IntRect a, IntRect b, int tolerance = 2)
        {
            return Math.Abs(a.X - b.X) <= tolerance && Math.Abs(a.Y - b.Y) <= tolerance && Math.Abs(a.Width - b.Width) <= tolerance;
        }
    }
}

namespace AgentPet.Core
{
    /// <summary>Planned push: where she starts (hands on the icon's edge), where she stops, and where the icon goes.</summary>
    public class PushPlan
    {
        public IconSpot Start;
        public double EndX;
        public int Dir;                      // +1 pushes right, −1 left (the right-facing pose mirrored)
        public int FromViewX, FromViewY;     // icon position now (desktop view coords)
        public int ToViewX, ToViewY;
    }

    /// <summary>
    /// Hands-to-icon geometry for the v7 icon actions. Their animation.json gives targetPoint (where the hands meet
    /// the icon, 512 px frame space); the icon itself is never drawn in the frames, Windows shows the real one.
    /// </summary>
    public static class IconHands
    {
        /// <summary>Hands position inside the pet window for this pose, size fit and mirroring.</summary>
        public static void Offset(double[] tp, SizeFit fit, int charPx, int bubbleH, bool mirror, out double hx, out double hy)
        {
            double s = charPx / 512.0, scale = fit.Scale <= 0 ? 1 : fit.Scale;
            hx = (256 + (tp[0] - 256) * scale) * s;
            hy = bubbleH + (tp[1] * scale + fit.OffsetY) * s;
            if (mirror) hx = charPx - hx;
        }

        /// <summary>Window position that puts the hands on screen point (sx, sy).</summary>
        public static IconSpot SpotFor(double sx, double sy, double[] tp, SizeFit fit, int charPx, int bubbleH, bool mirror)
        {
            double hx, hy;
            Offset(tp, fit, charPx, bubbleH, mirror, out hx, out hy);
            return new IconSpot { X = sx - hx, Y = sy - hy, Mirror = mirror };
        }

        /// <summary>
        /// Push from the icon's current place to <paramref name="dest"/> (same row). Pushing right she stands left of
        /// it with her hands on its left edge; pushing left the pose is mirrored and her hands are on its right edge.
        /// Null when her body wouldn't stay in the work area at the start or the end.
        /// </summary>
        public static PushPlan Plan(IntRect icon, int viewX, int viewY, int[] dest, double[] tp, SizeFit fit, int charPx, int bubbleH, IntRect area)
        {
            if (dest == null || tp == null || dest[0] == viewX) return null;
            int dir = dest[0] > viewX ? 1 : -1;
            bool mirror = dir < 0;
            double sx = dir > 0 ? icon.X : icon.Right, sy = icon.Y + icon.Height / 2.0;
            var start = SpotFor(sx, sy, tp, fit, charPx, bubbleH, mirror);
            double endX = start.X + (dest[0] - viewX);
            if (!IconPlacement.Fits(start, charPx, bubbleH, area)) return null;
            if (!IconPlacement.Fits(new IconSpot { X = endX, Y = start.Y }, charPx, bubbleH, area)) return null;
            return new PushPlan { Start = start, EndX = endX, Dir = dir, FromViewX = viewX, FromViewY = viewY, ToViewX = dest[0], ToViewY = dest[1] };
        }

        /// <summary>The icon follows her hands: same horizontal distance as she has walked since the start.</summary>
        public static int IconViewX(PushPlan p, double windowX)
        {
            double moved = windowX - p.Start.X;
            if (p.Dir > 0) moved = Math.Max(0, Math.Min(p.ToViewX - p.FromViewX, moved));
            else moved = Math.Min(0, Math.Max(p.ToViewX - p.FromViewX, moved));
            return p.FromViewX + (int)Math.Round(moved);
        }

        /// <summary>Where to stand to double-click an icon: fingertip a little left of its centre (mirrored if needed).</summary>
        public static IconSpot ClickSpot(IntRect icon, double[] tp, SizeFit fit, int charPx, int bubbleH, IntRect area)
        {
            var normal = SpotFor(icon.X + icon.Width * 0.35, icon.Y + icon.Height * 0.5, tp, fit, charPx, bubbleH, false);
            if (IconPlacement.Fits(normal, charPx, bubbleH, area)) return normal;
            var mirrored = SpotFor(icon.Right - icon.Width * 0.35, icon.Y + icon.Height * 0.5, tp, fit, charPx, bubbleH, true);
            if (IconPlacement.Fits(mirrored, charPx, bubbleH, area)) return mirrored;
            return null;
        }
    }
}

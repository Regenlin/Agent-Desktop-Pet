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

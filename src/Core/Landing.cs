using System;

namespace AgentPet.Core
{
    public enum LandingKind { Normal, Long, Shaken }

    /// <summary>
    /// What a pet does when she is put down: a squash-and-rebound at the feet, a puff of dust, and a line that fits
    /// how she was carried (held a long time, or shaken about). Shaken also gives a few dizzy stars over her head.
    /// Everything is drawn by the program over the drag_release frames; no model calls.
    /// </summary>
    public static class Landing
    {
        public const int LongHoldMs = 5000;
        /// <summary>Peak cursor speed (px/s, compared at a 256 px pet) that counts as being shaken about.</summary>
        public const double ShakenSpeed = 2600;
        public const int SquashMs = 650, DustMs = 520, DizzyMs = 1600;

        public static LandingKind Classify(long heldMs, double peakSpeed256)
        {
            if (peakSpeed256 >= ShakenSpeed) return LandingKind.Shaken;
            if (heldMs >= LongHoldMs) return LandingKind.Long;
            return LandingKind.Normal;
        }

        public static LineKind LineFor(LandingKind k)
        {
            return k == LandingKind.Shaken ? LineKind.DropShaken : k == LandingKind.Long ? LineKind.DropLong : LineKind.Drop;
        }

        public static double Strength(LandingKind k) { return k == LandingKind.Shaken ? 1.0 : k == LandingKind.Long ? 0.85 : 0.7; }

        /// <summary>
        /// Squash at t ms after landing: a damped spring, squashed first (shorter and wider), one small rebound,
        /// settling at 1 by <see cref="SquashMs"/>. Area is roughly kept (wider when shorter).
        /// </summary>
        public static void Squash(long tMs, double strength, out double scaleX, out double scaleY)
        {
            scaleX = scaleY = 1;
            if (tMs < 0 || tMs >= SquashMs || strength <= 0) return;
            double s = 0.13 * strength * Math.Exp(-tMs / 170.0) * Math.Cos(2 * Math.PI * tMs / 320.0);
            scaleY = 1 - s;
            scaleX = 1 + s * 0.6;
        }

        /// <summary>Dust puff progress 0..1 (null when over).</summary>
        public static double? Dust(long tMs) { return tMs < 0 || tMs >= DustMs ? (double?)null : tMs / (double)DustMs; }
    }
}

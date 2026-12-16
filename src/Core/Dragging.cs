using System;
using System.Collections.Generic;

namespace AgentPet.Core
{
    /// <summary>Optional per-character feel of being held (from drag_* animation.json "personality").</summary>
    public class DragPersonality
    {
        public string Label;
        public int HoldFrameMs;
        /// <summary>Largest extra sway while held, degrees.</summary>
        public double MaxSwing;
        /// <summary>How strongly the sway follows the cursor's speed (relative; 3 = calm … 9 = wild).</summary>
        public double Sensitivity;
    }

    /// <summary>
    /// Picked up by the mouse: drag_start once → drag_hold looping while held → drag_release once on letting go,
    /// then nothing (the pet's own state shows again). Durations come from each animation.json.
    /// A missing animation is skipped (start → hold, or straight to the end).
    /// </summary>
    public class DragSequence
    {
        public const string Start = "drag_start", Hold = "drag_hold", Release = "drag_release";
        private readonly Func<string, int> _lengthMs;   // total ms of a state, or -1 when the character lacks it
        private long _t0;
        private bool _held, _releasing;
        private long _releaseAt;

        public DragSequence(Func<string, int> lengthMs) { _lengthMs = lengthMs; }

        public bool Active { get { return _held || _releasing; } }
        public bool Releasing { get { return _releasing; } }

        public void PickUp(long nowMs) { _held = true; _releasing = false; _t0 = nowMs; }

        public void LetGo(long nowMs)
        {
            if (!_held) return;
            _held = false;
            _releasing = _lengthMs(Release) > 0;
            _releaseAt = nowMs;
        }

        public void Cancel() { _held = false; _releasing = false; }

        /// <summary>The drag animation to show now, its own start time, and whether it loops; null = none.</summary>
        public string StateAt(long nowMs, out long stateStartMs, out bool loop)
        {
            loop = false; stateStartMs = nowMs;
            if (_held)
            {
                int start = _lengthMs(Start);
                bool hasHold = _lengthMs(Hold) > 0;
                if (start > 0 && (nowMs - _t0 < start || !hasHold)) { stateStartMs = _t0; return Start; }
                if (hasHold) { stateStartMs = _t0 + Math.Max(0, start); loop = true; return Hold; }
                return null;
            }
            if (_releasing)
            {
                if (nowMs - _releaseAt < _lengthMs(Release)) { stateStartMs = _releaseAt; return Release; }
                _releasing = false;
            }
            return null;
        }
    }

    /// <summary>
    /// Extra sway while held: the body lags behind the cursor like a pendulum (moving right tilts it back to the
    /// left), up to the character's MaxSwing, and settles back to upright when the cursor rests.
    /// </summary>
    public class DragSwing
    {
        public double Angle { get; private set; }   // degrees; positive = clockwise (bottom swings left)
        public const double SettleMs = 140;

        /// <param name="vxPxPerSec">Cursor speed in physical px/s.</param>
        /// <param name="charPx">Display size (speeds are compared at 256 px).</param>
        public double Update(DragPersonality p, double vxPxPerSec, double dtMs, int charPx)
        {
            if (p == null || p.MaxSwing <= 0) { Angle = 0; return 0; }
            double sens = p.Sensitivity > 0 ? p.Sensitivity : 5;
            double v256 = vxPxPerSec * 256.0 / Math.Max(64, charPx);
            double target = Clamp(v256 * sens / 800.0, p.MaxSwing);
            double k = Math.Min(1.0, Math.Max(0, dtMs) / SettleMs);
            Angle = Clamp(Angle + (target - Angle) * k, p.MaxSwing);
            if (Math.Abs(Angle) < 0.05 && target == 0) Angle = 0;
            return Angle;
        }

        public void Reset() { Angle = 0; }

        private static double Clamp(double v, double max) { return v > max ? max : v < -max ? -max : v; }
    }
}

namespace AgentPet.Core
{
    /// <summary>
    /// Shaken about while held → dizzy. Fast cursor movement (above <see cref="Threshold"/> px/s at a 256 px pet)
    /// builds up dizziness, which wears off on its own; dizzy from 1.0, back to normal below 0.3.
    /// </summary>
    public class DizzyMeter
    {
        public const double Threshold = 1500, EnterAt = 1.0, LeaveAt = 0.3, DecayPerSec = 0.5, Cap = 2.0;
        public double Level { get; private set; }
        public bool Dizzy { get; private set; }

        public bool Update(double speed256, double dtMs)
        {
            if (dtMs <= 0) return Dizzy;
            double dt = Math.Min(dtMs, 200) / 1000.0;
            if (speed256 > Threshold) Level += (speed256 - Threshold) / Threshold * 2.0 * dt;
            Level = Math.Max(0, Math.Min(Cap, Level - DecayPerSec * dt));
            if (!Dizzy && Level >= EnterAt) Dizzy = true;
            else if (Dizzy && Level < LeaveAt) Dizzy = false;
            return Dizzy;
        }

        public void Reset() { Level = 0; Dizzy = false; }
    }

    /// <summary>Where the eyes are on one drag_hold frame (512 px frame pixels), for drawing swirl eyes.</summary>
    public class DizzyFace
    {
        public int Frame;
        public int LX, LY, RX, RY, R;
    }

    /// <summary>
    /// Swirl eyes are drawn over one chosen drag_hold frame per character (eyes open and visible), so they line up
    /// exactly. Measured on 角色拖拽反馈_v2; a character missing here (or a different pack) just gets the stars.
    /// </summary>
    public static class DizzyFaces
    {
        private static readonly Dictionary<string, DizzyFace> Faces = new Dictionary<string, DizzyFace>(StringComparer.OrdinalIgnoreCase)
        {
            { "deepseek", new DizzyFace { Frame = 0, LX = 217, LY = 205, RX = 272, RY = 205, R = 16 } },
            { "claude",   new DizzyFace { Frame = 0, LX = 215, LY = 202, RX = 276, RY = 201, R = 15 } },
            { "codex",    new DizzyFace { Frame = 1, LX = 214, LY = 213, RX = 287, RY = 215, R = 16 } },
            { "gemini",   new DizzyFace { Frame = 0, LX = 212, LY = 192, RX = 275, RY = 192, R = 15 } },
        };

        public static DizzyFace For(string characterId)
        {
            DizzyFace f;
            return characterId != null && Faces.TryGetValue(characterId, out f) ? f : null;
        }
    }
}

namespace AgentPet.Core
{
    /// <summary>Which decoded frame a pet draws (-1 = the still base picture).</summary>
    public static class FramePick
    {
        /// <param name="stillPose">Error state: the still pose.</param>
        /// <param name="frameCount">Decoded frames of the animation shown (0 = still decoding).</param>
        /// <param name="dizzyFrame">Frame to hold while dizzy, or -1.</param>
        public static int Choose(bool stillPose, int frameCount, int frameIndex, int dizzyFrame)
        {
            if (stillPose || frameCount <= 0) return -1;
            if (dizzyFrame >= 0) return Math.Min(dizzyFrame, frameCount - 1);
            return Math.Max(0, Math.Min(frameIndex, frameCount - 1));
        }
    }
}

using System;

namespace AgentPet.Core
{
    /// <summary>
    /// Peeking out from behind the chat input box: she stands on the box's top edge, then sinks behind it so only
    /// her upper body shows above the edge (everything below the edge is simply not drawn, so the box looks in
    /// front of her). While you type she pops up a little higher and nods.
    /// </summary>
    public static class Peek
    {
        /// <summary>Frame height (0..1 of the 512 frame) that ends up level with the box's top edge: about the chest.</summary>
        public const double EdgeAt = 0.56;
        public const int SinkMs = 650, RiseMs = 420;
        /// <summary>Extra lift while you type (fraction of display size) and the nod on top of it.</summary>
        public const double TypingLift = 0.09, NodAmp = 0.012;
        public const double NodPeriodMs = 360;

        /// <summary>How far she sinks (px) from standing on the edge to peeking: feet → chest.</summary>
        public static int SinkDepth(int charPx) { return (int)Math.Round(charPx * (InputBoxes.FeetY - InputBoxes.SinkIn - EdgeAt)); }

        /// <summary>Clip line in window coordinates: the box's top edge.</summary>
        public static int ClipY(int boxTopScreen, int windowTopScreen) { return boxTopScreen - windowTopScreen; }

        private static double Ease(double t) { t = Math.Max(0, Math.Min(1, t)); return t * t * (3 - 2 * t); }

        /// <summary>
        /// Downward draw offset (px) of the frame at a moment: 0 while standing on the edge; sinks to
        /// <paramref name="depth"/> over SinkMs after <paramref name="sinkStartMs"/>; minus the typing lift and nod;
        /// back to 0 over RiseMs after <paramref name="riseStartMs"/> (≥ 0 when leaving).
        /// </summary>
        public static double Offset(long nowMs, long sinkStartMs, long riseStartMs, int depth, double lift, int charPx, bool typing)
        {
            double sunk = depth * Ease((nowMs - sinkStartMs) / (double)SinkMs);
            double up = lift;
            if (typing) up += charPx * NodAmp * Math.Sin((nowMs - sinkStartMs) * 2 * Math.PI / NodPeriodMs);
            double v = Math.Max(0, sunk - up);
            if (riseStartMs >= 0) v *= 1 - Ease((nowMs - riseStartMs) / (double)RiseMs);
            return v;
        }

        /// <summary>A quick hop (px) when she reacts: up and back down within HopMs.</summary>
        public const int HopMs = 360;
        public static double Hop(long sinceMs, int charPx)
        {
            if (sinceMs < 0 || sinceMs >= HopMs) return 0;
            return charPx * 0.05 * Math.Sin(Math.PI * sinceMs / HopMs);
        }

        /// <summary>
        /// Moving along with the box when it grows or shrinks: eases <paramref name="cur"/> toward
        /// <paramref name="target"/> (about 90% of the way in 160 ms), snapping when under half a pixel.
        /// </summary>
        public static double Glide(double cur, double target, double dtMs)
        {
            double k = 1 - Math.Exp(-Math.Max(0, dtMs) / 70.0);
            double v = cur + (target - cur) * k;
            return Math.Abs(target - v) < 0.5 ? target : v;
        }

        /// <summary>Lift eases toward its target (typing: TypingLift·charPx, else 0) within ~200 ms.</summary>
        public static double StepLift(double lift, bool typing, int charPx, double dtMs)
        {
            double target = typing ? TypingLift * charPx : 0;
            double k = Math.Min(1, Math.Max(0, dtMs) / 200.0);
            return lift + (target - lift) * k;
        }
    }

    /// <summary>
    /// "Are you typing into her agent right now?" without reading anything you type and without a keyboard hook:
    /// her agent's window is in the foreground, and the system's last-input time moved while the mouse stayed put
    /// (so it was a key). Typing counts for <see cref="HoldMs"/> after the last such sample.
    /// </summary>
    public class TypingDetector
    {
        public const int HoldMs = 1500;
        private uint _lastInput;
        private int _lastX = int.MinValue, _lastY;
        private long _lastKeyMs = -1;
        private bool _primed;

        public bool Typing(long nowMs) { return _lastKeyMs >= 0 && nowMs - _lastKeyMs < HoldMs; }
        public long LastKeyMs { get { return _lastKeyMs; } }

        /// <param name="foreground">Her agent's window is the foreground window.</param>
        /// <param name="lastInputTick">GetLastInputInfo time (any key or mouse input, system-wide).</param>
        public bool Sample(long nowMs, bool foreground, uint lastInputTick, int cursorX, int cursorY)
        {
            bool mouseMoved = _primed && (cursorX != _lastX || cursorY != _lastY);
            bool inputChanged = _primed && lastInputTick != _lastInput;
            _lastInput = lastInputTick; _lastX = cursorX; _lastY = cursorY; _primed = true;
            if (foreground && inputChanged && !mouseMoved) _lastKeyMs = nowMs;
            if (!foreground) _lastKeyMs = -1;
            return Typing(nowMs);
        }
    }
}

namespace AgentPet.Core
{
    /// <summary>
    /// When she says something while you type: as soon as typing is seen, then every <see cref="EveryMs"/> for as
    /// long as new input keeps coming. A pause and restart doesn't make her talk faster than that.
    /// </summary>
    public class TypingReactions
    {
        public int EveryMs = 5000;
        private long _lastMs = long.MinValue / 2;

        public bool Due(long nowMs, bool typing)
        {
            if (!typing || nowMs - _lastMs < EveryMs) return false;
            _lastMs = nowMs;
            return true;
        }

        public void Reset() { _lastMs = long.MinValue / 2; }
    }
}

namespace AgentPet.Core
{
    /// <summary>
    /// "You just sent it": Enter goes down (without Shift, which is a new line) while her agent's window is in front.
    /// Only that one key's up/down state is looked at, never what was typed.
    /// </summary>
    public class SendKeyWatch
    {
        private bool _wasDown = true;   // a key already held when watching starts doesn't count

        public bool Update(bool enterDown, bool shiftDown, bool foreground)
        {
            bool pressed = enterDown && !_wasDown;
            _wasDown = enterDown;
            return pressed && !shiftDown && foreground;
        }

        public void Reset() { _wasDown = true; }
    }
}

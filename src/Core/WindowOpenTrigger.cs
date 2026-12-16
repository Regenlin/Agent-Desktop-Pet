using System;

namespace AgentPet.Core
{
    /// <summary>
    /// "You opened her agent's window and kept it open": the window is brought to the front, then stays open (not
    /// closed or minimised) for <see cref="DelayMs"/> — one roll at <see cref="Chance"/> for that opening. If the pet
    /// is busy at that moment, the visit waits for her to be free (up to <see cref="WaitMs"/>). Switching away and
    /// back while it stays open doesn't start a new opening; closing or minimising it does.
    /// </summary>
    public class WindowOpenTrigger
    {
        public int DelayMs = 20000, WaitMs = 120000;
        public double Chance = 0.6;

        private long _openSinceMs = -1;   // front-and-open since; -1 = not armed
        private bool _rolled, _pending;
        private long _pendingSinceMs;
        private bool _wasOpen;

        public bool Pending { get { return _pending; } }

        /// <param name="open">Her agent has a visible, not minimised window.</param>
        /// <param name="foreground">That window is in the front.</param>
        /// <param name="petFree">She could go right now (idle, wander mode…).</param>
        /// <param name="roll">0..1 random number, asked for once per opening.</param>
        /// <returns>True at the moment she should go.</returns>
        public bool Update(long nowMs, bool open, bool foreground, bool petFree, Func<double> roll)
        {
            if (!open)
            {
                _openSinceMs = -1; _rolled = false; _pending = false; _wasOpen = false;
                return false;
            }
            if (!_wasOpen) { _wasOpen = true; _rolled = false; }
            if (_openSinceMs < 0 && foreground && !_rolled) _openSinceMs = nowMs;
            if (_openSinceMs >= 0 && !_rolled && nowMs - _openSinceMs >= DelayMs)
            {
                _rolled = true;
                _pending = roll() < Chance;
                _pendingSinceMs = nowMs;
            }
            if (_pending)
            {
                if (nowMs - _pendingSinceMs > WaitMs) { _pending = false; return false; }
                if (petFree) { _pending = false; return true; }
            }
            return false;
        }
    }
}

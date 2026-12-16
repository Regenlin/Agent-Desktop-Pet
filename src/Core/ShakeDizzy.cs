using System;
using System.Collections.Generic;

namespace AgentPet.Core
{
    /// <summary>
    /// Counts left-right shakes while she is held (角色摇晕反馈_v1). Only horizontal reversals count: the first move
    /// just sets a direction; a reversal counts when the stretch before it moved at least <see cref="MinSegment256"/>.
    /// Dizzy when <see cref="Reversals"/> reversals fall within <see cref="WindowMs"/> and the movement in that window
    /// adds up to <see cref="MinTotal256"/>. Distances are in screen px scaled to a 256 px display size.
    /// </summary>
    public class ShakeDetector
    {
        public int WindowMs = 1200, Reversals = 3;
        public double MinTotal256 = 130, MinSegment256 = 16, Jitter256 = 2;

        private int _dir;               // -1 left, +1 right, 0 unknown
        private double _segment;        // px@256 moved in the current direction
        private double _pending;        // tiny moves not yet attributed (jitter filter)
        private bool _primed;
        private int _lastX;
        private readonly List<long> _reversalTimes = new List<long>();
        private readonly List<KeyValuePair<long, double>> _moves = new List<KeyValuePair<long, double>>();

        public int Direction { get { return _dir; } }
        public int RecentReversals { get { return _reversalTimes.Count; } }

        public void Reset()
        {
            _dir = 0; _segment = 0; _pending = 0; _primed = false;
            _reversalTimes.Clear(); _moves.Clear();
        }

        /// <summary>Feed the cursor's screen x. Returns true at the moment the shake counts as dizzy-making.</summary>
        public bool Update(long nowMs, int screenX, int charPx)
        {
            if (!_primed) { _primed = true; _lastX = screenX; return false; }
            double dx = (screenX - _lastX) * 256.0 / Math.Max(64, charPx);
            _lastX = screenX;
            Prune(nowMs);
            _pending += dx;
            if (Math.Abs(_pending) < Jitter256) return false;
            double step = _pending; _pending = 0;
            int d = step < 0 ? -1 : 1;
            _moves.Add(new KeyValuePair<long, double>(nowMs, Math.Abs(step)));
            if (_dir == 0) { _dir = d; _segment = Math.Abs(step); return false; }
            if (d == _dir) { _segment += Math.Abs(step); return false; }
            // Direction flipped.
            if (_segment >= MinSegment256) _reversalTimes.Add(nowMs);
            _dir = d; _segment = Math.Abs(step);
            if (_reversalTimes.Count < Reversals) return false;
            double total = 0;
            foreach (var m in _moves) total += m.Value;
            return total >= MinTotal256;
        }

        private void Prune(long nowMs)
        {
            _reversalTimes.RemoveAll(t => nowMs - t > WindowMs);
            _moves.RemoveAll(m => nowMs - m.Key > WindowMs);
        }
    }

    public enum DizzyPhase { None, Dizzy, Recover }

    /// <summary>
    /// One dizzy episode: stars ~2 s, then the recover animation once, then back to the normal held pose (or the
    /// release if she was let go). One trigger per shake, <see cref="CooldownMs"/> between episodes, never extended.
    /// </summary>
    public class DizzyEpisode
    {
        public int DizzyMs = 2000, CooldownMs = 6000;
        private long _startMs = -1, _lastTriggerMs = long.MinValue / 2;
        private int _recoverMs;

        public long StartMs { get { return _startMs; } }

        /// <returns>True if a new episode started (not in cooldown, none running).</returns>
        public bool Trigger(long nowMs, int recoverMs, bool gentle)
        {
            if (_startMs >= 0 || nowMs - _lastTriggerMs < CooldownMs) return false;
            _startMs = nowMs; _lastTriggerMs = nowMs;
            _recoverMs = Math.Max(0, recoverMs);
            DizzyMs = gentle ? 1200 : 2000;
            return true;
        }

        public DizzyPhase PhaseAt(long nowMs, out long phaseStartMs)
        {
            phaseStartMs = _startMs;
            if (_startMs < 0) return DizzyPhase.None;
            long t = nowMs - _startMs;
            if (t < DizzyMs) return DizzyPhase.Dizzy;
            phaseStartMs = _startMs + DizzyMs;
            if (t < DizzyMs + _recoverMs) return DizzyPhase.Recover;
            _startMs = -1;
            return DizzyPhase.None;
        }

        /// <summary>Let go / lost the mouse / closed: stop at once (cooldown still counts).</summary>
        public void End() { _startMs = -1; }
        public bool Active { get { return _startMs >= 0; } }
    }

    /// <summary>The shake_move frame for the way the mouse is going: 0 = moving left, 1 = moving right.</summary>
    public static class ShakeFrames
    {
        public const int RecentMs = 150;
        public const double MinSpeed256 = 350;

        public static int For(double vx256, long sinceLastMoveMs)
        {
            if (sinceLastMoveMs >= RecentMs || Math.Abs(vx256) <= MinSpeed256) return -1;
            return vx256 < 0 ? 0 : 1;
        }
    }
}

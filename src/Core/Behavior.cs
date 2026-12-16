using System;
using System.Collections.Generic;
using System.Linq;

namespace AgentPet.Core
{
    /// <summary>Picks the next idle variant by weight, avoiding immediate repeats where possible.</summary>
    public class IdleScheduler
    {
        private readonly Random _rng;
        private readonly List<KeyValuePair<string, double>> _weights;
        public string Last { get; private set; }

        private readonly HashSet<string> _turnStates;

        public IdleScheduler(IDictionary<string, double> weights, Random rng) : this(weights, rng, null) { }

        /// <param name="turnStates">Idles that turn the whole body on the spot. Null = the legacy set (idle_look).</param>
        public IdleScheduler(IDictionary<string, double> weights, Random rng, IEnumerable<string> turnStates)
        {
            _turnStates = turnStates == null ? new HashSet<string>(TurnInPlace) : new HashSet<string>(turnStates);
            _rng = rng ?? new Random();
            _weights = weights.Where(kv => kv.Value > 0).OrderBy(kv => kv.Key, StringComparer.Ordinal).ToList();
            if (_weights.Count == 0) _weights.Add(new KeyValuePair<string, double>("idle_breathe", 1));
        }

        /// <summary>
        /// Idles in which the character turns its whole body left and right on the spot (idle_look). Shown too
        /// often or for several loops in a row they read as "turning round instead of walking", so they play one
        /// loop at a time and need at least <see cref="TurnGap"/> other idles in between.
        /// </summary>
        public static readonly HashSet<string> TurnInPlace = new HashSet<string> { "idle_look" };
        public const int TurnGap = 2;
        private int _sinceTurn = TurnGap;

        public string Next()
        {
            bool turnAllowed = _sinceTurn >= TurnGap;
            var pick = Roll(null, turnAllowed);
            // "尽量避免连续重复": one re-roll that excludes the previous variant.
            if (pick == Last && _weights.Count > 1) pick = Roll(Last, turnAllowed);
            Last = pick;
            _sinceTurn = IsTurn(pick) ? 0 : _sinceTurn + 1;
            return pick;
        }

        private string Roll(string exclude) { return Roll(exclude, true); }

        private string Roll(string exclude, bool turnAllowed)
        {
            var pool = _weights.Where(kv => kv.Key != exclude && (turnAllowed || !IsTurn(kv.Key))).ToList();
            if (pool.Count == 0) pool = _weights.Where(kv => kv.Key != exclude).ToList();
            if (pool.Count == 0) pool = _weights;
            double total = pool.Sum(kv => kv.Value);
            double r = _rng.NextDouble() * total;
            foreach (var kv in pool)
            {
                r -= kv.Value;
                if (r < 0) return kv.Key;
            }
            return pool[pool.Count - 1].Key;
        }

        public bool IsTurn(string state) { return state != null && _turnStates.Contains(state); }

        public const string Sleep = "idle_sleep";

        /// <summary>Loops for the given idle: turning idles play once, sleep is a long one (4–7 loops), others 1–3.</summary>
        public int NextLoopCount(string state)
        {
            if (IsTurn(state)) return 1;
            if (state == Sleep) return 4 + _rng.Next(4);
            return NextLoopCount();
        }

        /// <summary>Each idle plays 1–3 full loops before rotating.</summary>
        public int NextLoopCount()
        {
            return 1 + _rng.Next(3);
        }
    }

    /// <summary>
    /// Idle weights for one character's pool. The shared idles (breathe / look / bounce) keep the proportions of the
    /// user's global weights (that is how the old global setting carries over), the character's own idles share
    /// most of the time, and sleep is a rare long idle that can be switched off.
    /// </summary>
    public static class IdlePools
    {
        public const double SharedShare = 0.40, OwnShare = 0.52, SleepShare = 0.08;

        public static Dictionary<string, double> Weights(IList<string> pool, IDictionary<string, double> global, bool sleepEnabled)
        {
            var r = new Dictionary<string, double>();
            if (pool == null || pool.Count == 0) return r;
            global = global ?? new Dictionary<string, double>();
            var shared = pool.Where(s => global.ContainsKey(s)).ToList();
            var own = pool.Where(s => !global.ContainsKey(s) && s != IdleScheduler.Sleep).ToList();
            bool sleep = pool.Contains(IdleScheduler.Sleep) && sleepEnabled;
            if (own.Count == 0 && !pool.Contains(IdleScheduler.Sleep))
            {
                foreach (var s in shared) r[s] = global[s];   // old asset set: exactly the global weights
                return r;
            }
            double sharedTotal = shared.Sum(s => Math.Max(0, global[s]));
            double ownShare = OwnShare, sharedShare = SharedShare, sleepShare = sleep ? SleepShare : 0;
            if (own.Count == 0) sharedShare += ownShare;
            if (sharedTotal <= 0) { ownShare += sharedShare; sharedShare = 0; }
            double norm = sharedShare + (own.Count > 0 ? ownShare : 0) + sleepShare;
            foreach (var s in shared) r[s] = sharedTotal > 0 ? sharedShare * Math.Max(0, global[s]) / sharedTotal / norm : 0;
            foreach (var s in own) r[s] = ownShare / own.Count / norm;
            if (pool.Contains(IdleScheduler.Sleep)) r[IdleScheduler.Sleep] = sleep ? sleepShare / norm : 0;
            return r;
        }
    }

    /// <summary>Generic per-instance display state. Stage 1 only knows "running" from process detection.</summary>
    public enum PetStatus
    {
        Running,   // process seen, no event interface wired yet
        Working,
        Thinking,
        Waiting,
        Done,
        Error
    }

    public static class Placement
    {
        /// <summary>
        /// Default spot for the n-th pet: along the bottom of the work area, from the right edge leftwards.
        /// </summary>
        public static IntRect DefaultSlot(IntRect workArea, int width, int height, int slotIndex)
        {
            int margin = Math.Max(8, width / 16);
            int step = (int)(width * 0.85);
            int perRow = Math.Max(1, (workArea.Width - margin) / Math.Max(1, step));
            int row = slotIndex / perRow;
            int col = slotIndex % perRow;
            int x = workArea.Right - margin - width - col * step;
            int y = workArea.Bottom - height - row * (int)(height * 0.9);
            return Clamp(new IntRect(x, y, width, height), workArea);
        }

        /// <summary>Keeps the window fully inside the given work area (if it fits).</summary>
        public static IntRect Clamp(IntRect r, IntRect area)
        {
            int x = r.X, y = r.Y;
            if (r.Width >= area.Width) x = area.X; else x = Math.Max(area.X, Math.Min(x, area.Right - r.Width));
            if (r.Height >= area.Height) y = area.Y; else y = Math.Max(area.Y, Math.Min(y, area.Bottom - r.Height));
            return new IntRect(x, y, r.Width, r.Height);
        }

        public static bool Intersects(IntRect a, IntRect b)
        {
            return a.X < b.Right && b.X < a.Right && a.Y < b.Bottom && b.Y < a.Bottom;
        }

        /// <summary>
        /// Returns the work area that contains most of the rect's centre, or null if the rect lies
        /// on no current monitor (e.g. a monitor was unplugged).
        /// </summary>
        public static IntRect FindArea(IntRect r, IList<IntRect> areas)
        {
            int cx = r.X + r.Width / 2, cy = r.Y + r.Height / 2;
            foreach (var a in areas)
                if (cx >= a.X && cx < a.Right && cy >= a.Y && cy < a.Bottom) return a;
            foreach (var a in areas)
                if (Intersects(r, a)) return a;
            return null;
        }

        /// <summary>Scales a 512px-frame length to display pixels.</summary>
        public static double FrameToDisplay(double frameValue, int frameSize, int displaySize)
        {
            return frameValue * displaySize / frameSize;
        }
    }
}

namespace AgentPet.Core
{
    /// <summary>
    /// Lasting bubbles over a pet, so its state can be read at a glance: shown for as long as the state lasts
    /// (short chat / cheer bubbles cover it briefly, then it comes back). Idle shows nothing.
    /// </summary>
    public static class StatusBubbles
    {
        public static string Lasting(PetStatus s)
        {
            switch (s)
            {
                case PetStatus.Working: return "敲代码中…";
                case PetStatus.Thinking: return "思考中…";
                case PetStatus.Waiting: return "等你确认";
                case PetStatus.Error: return "出错了";
                default: return null;   // Running (idle): no bubble; Done uses a random line
            }
        }
    }
}

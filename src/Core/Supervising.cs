using System;
using System.Collections.Generic;
using System.Linq;

namespace AgentPet.Core
{
    /// <summary>
    /// Antigravity's shared Gemini character and the model characters she summons (第二阶段增补):
    /// a newly summoned helper gets summon_model once; while helpers work she cheers or waves a soft ribbon now and then
    /// with “快点做快点做”. Pure timing / bookkeeping, no windows.
    /// </summary>
    public class Supervisor
    {
        public const string SummonAnim = "summon_model";
        public static readonly string[] SuperviseAnims = { "supervise_cheer", "supervise_whip" };
        public const string SuperviseLine = "快点做快点做";
        /// <summary>First cheer a little after the helper starts, then every MinGap..MaxGap.</summary>
        public int FirstDelayMs = 4000, MinGapMs = 10000, MaxGapMs = 16000;

        private readonly HashSet<string> _known = new HashSet<string>();
        private readonly Random _rng;
        private long _nextMs = -1;

        public Supervisor(Random rng) { _rng = rng ?? new Random(); }

        /// <summary>Delegations seen for the first time (summon now); ones that are gone are forgotten, so a later one summons again.</summary>
        public List<string> NewlySummoned(IEnumerable<string> activeDelegationKeys)
        {
            var now = new HashSet<string>(activeDelegationKeys ?? Enumerable.Empty<string>());
            var fresh = now.Where(k => !_known.Contains(k)).ToList();
            _known.IntersectWith(now);
            foreach (var k in fresh) _known.Add(k);
            return fresh;
        }

        /// <summary>True when it's time for one supervise move; anyWorking=false resets the timer.</summary>
        public bool Due(long nowMs, bool anyWorking)
        {
            if (!anyWorking) { _nextMs = -1; return false; }
            if (_nextMs < 0) { _nextMs = nowMs + FirstDelayMs; return false; }
            if (nowMs < _nextMs) return false;
            _nextMs = nowMs + MinGapMs + _rng.Next(Math.Max(1, MaxGapMs - MinGapMs + 1));
            return true;
        }

        public string PickMove(Func<string, bool> has)
        {
            var pool = SuperviseAnims.Where(a => has == null || has(a)).ToList();
            return pool.Count == 0 ? null : pool[_rng.Next(pool.Count)];
        }
    }
}

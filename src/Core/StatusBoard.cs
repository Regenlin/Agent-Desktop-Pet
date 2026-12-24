using System;
using System.Collections.Generic;
using System.Linq;

namespace AgentPet.Core
{
    /// <summary>
    /// Aggregated agent status of ONE instance. An instance (e.g. the Claude desktop app) may run several
    /// sessions; the character shows the most important one: error > waiting > working > thinking > done > idle.
    /// </summary>
    public class StatusBoard
    {
        private class SessionState
        {
            public EventKind Kind;
            public DateTime Last;
            public DateTime LastEventTime; // when the agent fired the event (for out-of-order drops)
            public DateTime Until; // for Done / Error
        }

        public TimeSpan DoneHold = TimeSpan.FromSeconds(8);
        public TimeSpan ErrorHold = TimeSpan.FromSeconds(30);
        public TimeSpan ActiveStale = TimeSpan.FromMinutes(10);  // working/thinking without events
        public TimeSpan WaitingStale = TimeSpan.FromMinutes(30);

        private readonly Dictionary<string, SessionState> _sessions = new Dictionary<string, SessionState>();
        private readonly Dictionary<string, DateTime> _ended = new Dictionary<string, DateTime>();
        public DateTime LastEventUtc { get; private set; }
        public bool HasRealEvents { get; private set; }

        public int SessionCount { get { return _sessions.Count; } }

        /// <summary>Short per-session summary for the log: "a1b2c3d4:Working 12s" (session id prefix, state, seconds since its last event).</summary>
        public string Describe(DateTime nowUtc)
        {
            var parts = new List<string>();
            foreach (var kv in _sessions)
            {
                var id = string.IsNullOrEmpty(kv.Key) ? "-" : (kv.Key.Length > 8 ? kv.Key.Substring(0, 8) : kv.Key);
                parts.Add(id + ":" + Current(kv.Value, nowUtc) + " " + (int)(nowUtc - kv.Value.Last).TotalSeconds + "s");
            }
            return string.Join(", ", parts.ToArray());
        }

        /// <summary>
        /// eventTimeUtc: when the agent fired the event. Hooks run as separate async processes, so a late
        /// arrival older than what this session already showed is dropped instead of rewinding the state.
        /// Returns false when dropped.
        /// </summary>
        public bool Apply(EventKind kind, string session, DateTime nowUtc, bool simulated, DateTime? eventTimeUtc = null)
        {
            var key = session ?? "";
            LastEventUtc = nowUtc;
            if (!simulated) HasRealEvents = true;
            var evTime = eventTimeUtc ?? nowUtc;
            DateTime endedAt;
            if (_ended.TryGetValue(key, out endedAt) && evTime <= endedAt) return false; // late event of a finished session
            if (kind == EventKind.SessionEnd)
            {
                _sessions.Remove(key);
                if (_ended.Count > 200) _ended.Clear();
                _ended[key] = evTime;
                return true;
            }
            SessionState s;
            if (!_sessions.TryGetValue(key, out s)) { s = new SessionState(); _sessions[key] = s; }
            if (kind != EventKind.SessionStart && evTime < s.LastEventTime) return false;
            s.LastEventTime = evTime;
            s.Last = nowUtc;
            switch (kind)
            {
                case EventKind.SessionStart:
                case EventKind.Idle:
                    s.Kind = EventKind.Idle; break;
                case EventKind.Done:
                    s.Kind = EventKind.Done; s.Until = nowUtc + DoneHold; break;
                case EventKind.Error:
                    s.Kind = EventKind.Error; s.Until = nowUtc + ErrorHold; break;
                default:
                    s.Kind = kind; break;
            }
            return true;
        }

        private EventKind Current(SessionState s, DateTime now)
        {
            switch (s.Kind)
            {
                case EventKind.Done:
                case EventKind.Error:
                    return now < s.Until ? s.Kind : EventKind.Idle;
                case EventKind.Working:
                case EventKind.Thinking:
                    return now - s.Last < ActiveStale ? s.Kind : EventKind.Idle;
                case EventKind.Waiting:
                    return now - s.Last < WaitingStale ? s.Kind : EventKind.Idle;
                default:
                    return EventKind.Idle;
            }
        }

        /// <summary>Some session other than <paramref name="exceptKey"/> is active, or had an event within <paramref name="grace"/>.</summary>
        public bool BusyOrRecent(string exceptKey, DateTime nowUtc, TimeSpan grace)
        {
            return _sessions.Any(kv => kv.Key != exceptKey && (Current(kv.Value, nowUtc) != EventKind.Idle || nowUtc - kv.Value.Last < grace));
        }

        public static int Priority(PetStatus s)
        {
            switch (s)
            {
                case PetStatus.Error: return 5;
                case PetStatus.Waiting: return 4;
                case PetStatus.Working: return 3;
                case PetStatus.Thinking: return 2;
                case PetStatus.Done: return 1;
                default: return 0;
            }
        }

        public static PetStatus ToStatus(EventKind k)
        {
            switch (k)
            {
                case EventKind.Error: return PetStatus.Error;
                case EventKind.Waiting: return PetStatus.Waiting;
                case EventKind.Working: return PetStatus.Working;
                case EventKind.Thinking: return PetStatus.Thinking;
                case EventKind.Done: return PetStatus.Done;
                default: return PetStatus.Running;
            }
        }

        public PetStatus Effective(DateTime nowUtc)
        {
            var best = PetStatus.Running;
            foreach (var s in _sessions.Values)
            {
                var st = ToStatus(Current(s, nowUtc));
                if (Priority(st) > Priority(best)) best = st;
            }
            return best;
        }
    }

    /// <summary>Decides which live instance (if any) an event belongs to. Never guesses across instances.</summary>
    public static class EventRouter
    {
        /// <summary>Tolerance between WMI CreationDate and GetProcessTimes for the same process.</summary>
        public static readonly TimeSpan StartTolerance = TimeSpan.FromSeconds(2);

        public static AgentInstance Match(AgentEvent e, IEnumerable<AgentInstance> live)
        {
            return Match(e, live, null);
        }

        /// <param name="sessions">Optional memory of "source/session" → instance key, filled from chain matches.</param>
        public static AgentInstance Match(AgentEvent e, IEnumerable<AgentInstance> live, IDictionary<string, string> sessions)
        {
            var candidates = live.Where(i => i.AgentType == e.Source).ToList();
            if (e.Simulated && e.TargetPid != 0)
                return candidates.FirstOrDefault(i => i.Pid == e.TargetPid);
            if (e.Simulated) return null; // simulated events must name their target
            foreach (var link in e.Chain)
            {
                foreach (var inst in candidates)
                {
                    if (inst.Simulated || inst.Pid != link.Pid) continue;
                    if (link.StartUtcTicks != 0 && inst.StartTime != DateTime.MinValue)
                    {
                        var diff = new DateTime(link.StartUtcTicks, DateTimeKind.Utc) - inst.StartTime.ToUniversalTime();
                        if (diff.Duration() > StartTolerance) continue; // recycled PID
                    }
                    if (sessions != null && !string.IsNullOrEmpty(e.Session)) sessions[e.Source + "/" + e.Session] = inst.Key;
                    return inst;
                }
            }
            var real = candidates.Where(i => !i.Simulated).ToList();
            // A session we already traced to an instance stays with it (same agent type only).
            string key;
            if (sessions != null && !string.IsNullOrEmpty(e.Session) && sessions.TryGetValue(e.Source + "/" + e.Session, out key))
            {
                var known = real.FirstOrDefault(i => i.Key == key);
                if (known != null) return known;
            }
            // Codex launches hooks through a helper that exits immediately, so the chain is cut off. Then the
            // event can only be this agent's if exactly one instance of it is running; with two, drop it.
            if (e.Orphaned && real.Count == 1)
            {
                if (sessions != null && !string.IsNullOrEmpty(e.Session)) sessions[e.Source + "/" + e.Session] = real[0].Key;
                return real[0];
            }
            return null;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;

namespace AgentPet.Core
{
    /// <summary>
    /// "Is this done a new finished turn?" Hooks carry no turn id, so a turn is: some activity (thinking / working /
    /// waiting) in an instance+session, then done. A repeated done without activity in between is the same turn and
    /// never re-celebrated. A session first seen at its done (app started mid-turn) counts once.
    /// </summary>
    public class DoneTurnTracker
    {
        private readonly Dictionary<string, bool> _armed = new Dictionary<string, bool>();

        private static string K(string instance, string session) { return instance + "|" + (session ?? ""); }

        public void Activity(string instance, string session) { _armed[K(instance, session)] = true; }

        public bool IsNewTurn(string instance, string session)
        {
            bool armed;
            var k = K(instance, session);
            if (_armed.TryGetValue(k, out armed) && !armed) return false;
            _armed[k] = false;
            return true;
        }

        public void Forget(string instance)
        {
            foreach (var k in _armed.Keys.Where(k => k.StartsWith(instance + "|", StringComparison.Ordinal)).ToList()) _armed.Remove(k);
        }
    }

    /// <summary>One pet as the group-celebration scheduler sees it.</summary>
    public class CelebrationMember
    {
        public string Key;
        public PetStatus Status;
        /// <summary>False while dragged, previewing, hidden or closing.</summary>
        public bool Available = true;
        public bool HasCelebrate = true, HasCheer = true;
    }

    public class CelebrationPlan
    {
        public string LeaderKey;
        public Dictionary<string, List<Beat>> Scripts = new Dictionary<string, List<Beat>>();
        /// <summary>True when this done was folded into a show that is already running.</summary>
        public bool Merged;
    }

    /// <summary>
    /// Someone finished → they play celebrate_self, every other eligible pet joins with interact_cheer ≈250 ms later,
    /// ≈3.2 s together. One show at a time, 10 s global cooldown; a done during a running show joins it, a done in
    /// the cooldown after it is folded in (no second show). Waiting / Error / unavailable pets keep their state.
    /// Working / Thinking pets cheer briefly as an overlay; their agent keeps running and the status returns.
    /// </summary>
    public class GroupCelebration
    {
        public int DurationMs = 3200, FollowerDelayMs = 250, CooldownMs = 10000;
        public bool Enabled = true;
        private DateTime? _start;
        private readonly HashSet<string> _inShow = new HashSet<string>();
        private readonly Random _rng;
        public static readonly string[] CheerLines = { "太棒了！", "辛苦啦～", "好厉害！", "完成啦，鼓掌！" };

        public GroupCelebration(Random rng) { _rng = rng ?? new Random(); }

        public static bool Eligible(CelebrationMember m)
        {
            return m.Available && m.Status != PetStatus.Waiting && m.Status != PetStatus.Error;
        }

        public bool Running(DateTime now) { return _start.HasValue && (now - _start.Value).TotalMilliseconds < DurationMs; }

        public CelebrationPlan OnDone(string leaderKey, IList<CelebrationMember> pets, DateTime now)
        {
            if (!Enabled) return null;
            var leader = pets.FirstOrDefault(p => p.Key == leaderKey);
            if (leader == null) return null;
            if (Running(now))
            {
                // Join the running show: the new finisher switches to celebrating for the rest of it.
                int left = DurationMs - (int)(now - _start.Value).TotalMilliseconds;
                var join = new CelebrationPlan { LeaderKey = leaderKey, Merged = true };
                if (Eligible(leader) && leader.HasCelebrate && left > 600)
                {
                    join.Scripts[leaderKey] = new List<Beat> { new Beat { AtMs = 0, DurationMs = left, Anim = "celebrate_self" } };
                    _inShow.Add(leaderKey);
                }
                return join;
            }
            if (_start.HasValue && (now - _start.Value).TotalMilliseconds < CooldownMs)
                return new CelebrationPlan { LeaderKey = leaderKey, Merged = true };   // folded into the last show

            var plan = new CelebrationPlan { LeaderKey = leaderKey };
            if (Eligible(leader) && leader.HasCelebrate)
                plan.Scripts[leaderKey] = new List<Beat> { new Beat { AtMs = 0, DurationMs = DurationMs, Anim = "celebrate_self" } };
            foreach (var p in pets)
            {
                if (p.Key == leaderKey || !Eligible(p) || !p.HasCheer) continue;
                plan.Scripts[p.Key] = new List<Beat>
                {
                    new Beat
                    {
                        AtMs = FollowerDelayMs, DurationMs = DurationMs - FollowerDelayMs, Anim = "interact_cheer",
                        Bubble = CheerLines[_rng.Next(CheerLines.Length)], BubbleMs = 2200
                    }
                };
            }
            if (plan.Scripts.Count == 0) return null;
            _start = now;
            _inShow.Clear();
            foreach (var k in plan.Scripts.Keys) _inShow.Add(k);
            return plan;
        }
    }

    /// <summary>Where a visitor stands to cheer a working companion on.</summary>
    public class EncourageVisit
    {
        public string VisitorKey, TargetKey;
        public double X, Y;      // visitor window position
        public bool Mirror;      // encourage_work faces right; mirrored when the target is on the visitor's left
    }

    /// <summary>A pet as the encourage planner sees it (window position, same display size for all pets).</summary>
    public class VisitPet
    {
        public string Key;
        public PetStatus Status;
        public bool StatusCapable = true;
        public bool Available = true;   // not dragged / previewing / closing
        public double X, Y;             // window top-left
        public int Width, Height;       // window size
        public int CharPx;
    }

    /// <summary>
    /// An idle pet walks up to a companion that is really working and cheers (encourage_work, ≈2.8 s); the worker
    /// keeps typing. At most one visitor per worker, 60 s cooldown per pair.
    /// </summary>
    public class EncouragePlanner
    {
        public int DurationMs = 2800, PairCooldownMs = 60000;
        public const double RadiusAt256 = 170;
        private readonly Dictionary<string, string> _visitorOf = new Dictionary<string, string>();   // target -> visitor
        private readonly Dictionary<string, DateTime> _last = new Dictionary<string, DateTime>();

        public static double Radius(int charPx) { return RadiusAt256 * charPx / 256.0; }

        public bool HasVisitor(string target) { return _visitorOf.ContainsKey(target); }
        public string VisitorOf(string target) { string v; return _visitorOf.TryGetValue(target, out v) ? v : null; }
        public IEnumerable<KeyValuePair<string, string>> Active { get { return _visitorOf.ToList(); } }

        public static bool IsWorkingTarget(VisitPet p) { return p.StatusCapable && p.Available && p.Status == PetStatus.Working; }

        public EncourageVisit Plan(VisitPet visitor, IList<VisitPet> pets, IntRect area, DateTime now)
        {
            if (visitor == null || visitor.Status != PetStatus.Running || !visitor.Available) return null;
            if (_visitorOf.ContainsValue(visitor.Key)) return null;
            double vx = visitor.X + visitor.Width / 2.0;
            foreach (var t in pets.Where(p => p.Key != visitor.Key && IsWorkingTarget(p))
                                  .OrderBy(p => Math.Abs(p.X + p.Width / 2.0 - vx) + Math.Abs(p.Y - visitor.Y)))
            {
                if (_visitorOf.ContainsKey(t.Key)) continue;
                DateTime last;
                if (_last.TryGetValue(InteractionCoordinator.PairKey(visitor.Key, t.Key), out last) && (now - last).TotalMilliseconds < PairCooldownMs) continue;
                double r = Radius(t.CharPx);
                double tx = t.X + t.Width / 2.0;
                int side = vx <= tx ? -1 : 1;   // stay on the side the visitor comes from
                for (int attempt = 0; attempt < 2; attempt++, side = -side)
                {
                    double x = t.X + side * r;
                    double y = t.Y;
                    if (area != null && (x < area.X || x + visitor.Width > area.Right || y < area.Y || y + visitor.Height > area.Bottom)) continue;
                    return new EncourageVisit { VisitorKey = visitor.Key, TargetKey = t.Key, X = x, Y = y, Mirror = side > 0 };
                }
            }
            return null;
        }

        public void Begin(EncourageVisit v, DateTime now)
        {
            _visitorOf[v.TargetKey] = v.VisitorKey;
            _last[InteractionCoordinator.PairKey(v.VisitorKey, v.TargetKey)] = now;
        }

        public void End(string targetKey) { _visitorOf.Remove(targetKey); }

        public static List<Beat> Script(bool mirror, string line)
        {
            return new List<Beat> { new Beat { AtMs = 0, DurationMs = 2800, Anim = "encourage_work", Mirror = mirror, Bubble = line, BubbleMs = 2000 } };
        }

        public static readonly string[] Lines = { "加油！", "你可以的！", "冲呀～", "我在旁边陪你～" };
    }
}

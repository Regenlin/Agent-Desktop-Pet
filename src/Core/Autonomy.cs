using System;
using System.Collections.Generic;
using System.Linq;

namespace AgentPet.Core
{
    /// <summary>In-place stepping + program-driven window movement (stage 3).</summary>
    public static class Walker
    {
        /// <summary>Largest time step applied at once, so a stall (sleep, debugger, busy UI) never teleports a pet.</summary>
        public const double MaxStepSeconds = 0.25;

        /// <summary>
        /// Speed in physical px/s for a character drawn <paramref name="charPx"/> wide. The asset speed is given in
        /// 512 px frame space (48 px/s), so a 256 px pet walks 24 px/s and a 320 px one 30 px/s.
        /// </summary>
        public static double SpeedPxPerSec(double frameSpeed, int frameSize, int charPx)
        {
            if (frameSpeed <= 0) frameSpeed = 48;
            if (frameSize <= 0) frameSize = 512;
            return frameSpeed * charPx / frameSize;
        }

        /// <summary>
        /// Moves a window of the given width horizontally by delta-time and turns around at the work-area edges,
        /// never leaving [areaLeft, areaRight]. Returns the new (sub-pixel) left edge; <paramref name="dir"/> flips on a turn.
        /// </summary>
        public static double Step(double x, int width, ref int dir, double speedPxPerSec, double dtSeconds, int areaLeft, int areaRight)
        {
            if (dir == 0) dir = 1;
            double dt = Math.Max(0, Math.Min(MaxStepSeconds, dtSeconds));
            int maxX = areaRight - width;
            if (maxX <= areaLeft) return areaLeft;   // area narrower than the pet: stay put
            double nx = x + dir * speedPxPerSec * dt;
            if (nx < areaLeft) { nx = areaLeft + (areaLeft - nx); dir = 1; }
            else if (nx > maxX) { nx = maxX - (nx - maxX); dir = -1; }
            return Math.Max(areaLeft, Math.Min(maxX, nx));
        }

        /// <summary>
        /// Moves the window's top-left (x, y) toward (tx, ty) at the given speed by delta-time, kept inside the work
        /// area. Returns true once the target is reached.
        /// </summary>
        public static bool StepToward(ref double x, ref double y, double tx, double ty, double speedPxPerSec, double dtSeconds,
                                      IntRect area, int width, int height)
        {
            double dt = Math.Max(0, Math.Min(MaxStepSeconds, dtSeconds));
            double dx = tx - x, dy = ty - y;
            double dist = Math.Sqrt(dx * dx + dy * dy);
            double step = speedPxPerSec * dt;
            bool arrived = dist <= step || dist < 0.5;
            if (arrived) { x = tx; y = ty; }
            else { x += dx / dist * step; y += dy / dist * step; }
            double maxX = Math.Max(area.X, area.Right - width), maxY = Math.Max(area.Y, area.Bottom - height);
            x = Math.Max(area.X, Math.Min(maxX, x));
            y = Math.Max(area.Y, Math.Min(maxY, y));
            return arrived;
        }

        /// <summary>Horizontal drift (px) small enough that a walk may keep its current facing.</summary>
        public const double FacingSlackPx = 8;

        /// <summary>
        /// Facing for a move of (dx, dy): the side the walk drifts to, so she never walks backwards (there are only
        /// left/right walk cycles, so an up/down walk shows one of them too). Only a drift under
        /// <see cref="FacingSlackPx"/> keeps the current facing.
        /// </summary>
        public static int Facing(double dx, double dy, int current)
        {
            if (Math.Abs(dx) < FacingSlackPx) return current == 0 ? 1 : current;
            return dx < 0 ? -1 : 1;
        }

        /// <summary>A walk turns to walk_up / walk_down once its vertical part is this many times the horizontal one…</summary>
        public const double VerticalEnter = 1.25;
        /// <summary>…and stays vertical (while re-aiming, e.g. following the mouse) down to this ratio, so it doesn't flicker.</summary>
        public const double VerticalStay = 0.8;

        /// <summary>
        /// Up/down heading for a move of (dx, dy): -1 = walk_up (back view), +1 = walk_down (front view), 0 = a side walk.
        /// Steep moves go vertical; moves within <see cref="FacingSlackPx"/> keep <paramref name="current"/>.
        /// </summary>
        public static int Vertical(double dx, double dy, int current)
        {
            if (Math.Abs(dx) < FacingSlackPx && Math.Abs(dy) < FacingSlackPx) return current;
            double ratio = current != 0 ? VerticalStay : VerticalEnter;
            if (Math.Abs(dy) > Math.Abs(dx) * ratio) return dy < 0 ? -1 : 1;
            return 0;
        }
    }

    /// <summary>How pets move on their own: stay put, wander around, or follow the mouse.</summary>
    public static class MoveModes
    {
        public const string Stay = "stay";
        public const string Wander = "wander";
        public const string Follow = "follow";
        public static readonly string[] All = { Stay, Wander, Follow };

        public static bool IsValid(string m) { return m == Stay || m == Wander || m == Follow; }

        public static string Label(string m)
        {
            switch (m)
            {
                case Stay: return "原地待命";
                case Follow: return "跟随鼠标";
                default: return "到处走动";
            }
        }
    }

    /// <summary>
    /// Follow-the-mouse targets. Each pet gets its own slot beside the cursor (left, right, further left, ...)
    /// so several pets gather around it instead of piling up on one spot. The cursor itself is never covered:
    /// the nearest slots keep the body about a body-width to the side.
    /// </summary>
    public class FollowGoal { public double X, Y; public IntRect Area; }

    public static class FollowPlanner
    {
        /// <summary>Horizontal offset of the body centre from the cursor, in body widths: -0.8, +0.8, -1.8, +1.8, ...</summary>
        public static double SlotOffset(int slot)
        {
            if (slot < 0) slot = 0;
            int ring = slot / 2;
            double mag = 0.8 + ring * 1.0;
            return slot % 2 == 0 ? -mag : mag;
        }

        /// <summary>
        /// Window position that puts the body centre at (cursor + slot offset), feet a little below the cursor,
        /// kept inside <paramref name="area"/> (the work area under the cursor).
        /// </summary>
        public static double[] Target(int cursorX, int cursorY, int slot, int charPx, int bubbleH, int winW, int winH, IntRect area)
        {
            var b = Collision.Body(0, 0, charPx, bubbleH);
            double cx = cursorX + SlotOffset(slot) * b.Width;
            double cy = cursorY;
            double x = cx - (b.X + b.Width / 2.0);
            double y = cy - (b.Y + b.Height / 2.0);
            if (area != null)
            {
                x = Math.Max(area.X, Math.Min(area.Right - winW, x));
                y = Math.Max(area.Y, Math.Min(area.Bottom - winH, y));
            }
            return new[] { x, y };
        }

        /// <summary>Start walking only when the target is clearly away (hysteresis: half a body width), so tiny mouse moves don't make pets twitch.</summary>
        public static bool ShouldStart(double x, double y, double tx, double ty, int charPx)
        {
            double dx = tx - x, dy = ty - y;
            return Math.Sqrt(dx * dx + dy * dy) > StartDistance(charPx);
        }

        public static double StartDistance(int charPx) { return Math.Max(24, charPx * 0.46 * 0.5); }

        /// <summary>
        /// Gives each pet a slot so that nobody has to walk through another pet: slots sorted left→right are
        /// handed to pets sorted by their current x (keys break ties, so the order is stable).
        /// </summary>
        public static Dictionary<string, int> AssignSlots(IList<KeyValuePair<string, double>> petCenterX)
        {
            int n = petCenterX.Count;
            var slots = Enumerable.Range(0, n).OrderBy(SlotOffset).ToList();
            var pets = petCenterX.OrderBy(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal).ToList();
            var r = new Dictionary<string, int>();
            for (int i = 0; i < n; i++) r[pets[i].Key] = slots[i];
            return r;
        }
        /// <summary>Following runs a bit faster than strolling so pets keep up.</summary>
        public const double SpeedFactor = 1.6;
    }
    /// <summary>When to start an idle walk: after 15–45 s of idling, with a low probability.</summary>
    public class WalkScheduler
    {
        private readonly Random _rng;
        public int MinIdleSeconds = 15, MaxIdleSeconds = 45;
        public double Probability = 0.3;
        public int MinWalkMs = 8000, MaxWalkMs = 16000;

        public WalkScheduler(Random rng) { _rng = rng ?? new Random(); }

        public int NextDelayMs()
        {
            int lo = Math.Max(1, MinIdleSeconds), hi = Math.Max(lo, MaxIdleSeconds);
            return (int)Math.Round((lo + _rng.NextDouble() * (hi - lo)) * 1000);
        }

        public bool Roll() { return _rng.NextDouble() < Probability; }

        public int NextWalkMs() { return MinWalkMs + (int)(_rng.NextDouble() * Math.Max(0, MaxWalkMs - MinWalkMs)); }

        /// <summary>Random direction, but never straight into an edge the pet is already touching.</summary>
        public int PickDirection(int x, int width, int areaLeft, int areaRight)
        {
            return PickDirection(x, width, areaLeft, areaRight, 0);
        }

        /// <summary>
        /// Left/right for the next walk: away from a near edge; otherwise favour the opposite of the last walk
        /// (65/35) so a pet doesn't keep drifting the same way.
        /// </summary>
        public int PickDirection(int x, int width, int areaLeft, int areaRight, int lastDir)
        {
            int margin = Math.Max(2, width / 2);
            if (x - areaLeft < margin) return 1;
            if (areaRight - (x + width) < margin) return -1;
            double pRight = lastDir > 0 ? 0.35 : lastDir < 0 ? 0.65 : 0.5;
            return _rng.NextDouble() < pRight ? 1 : -1;
        }

        /// <summary>Share of walks that go mostly up or down instead of mostly sideways.</summary>
        public double VerticalShare = 0.35;

        /// <summary>
        /// Picks where the next walk ends (window top-left), about <paramref name="travelPx"/> away: mostly sideways
        /// or mostly up/down, any direction, clipped to the work area. If the area blocks most of the way, the
        /// other horizontal direction is tried.
        /// </summary>
        public double[] PickTarget(double x, double y, int width, int height, IntRect area, int lastDir, double travelPx)
        {
            double maxX = Math.Max(area.X, area.Right - width), maxY = Math.Max(area.Y, area.Bottom - height);
            int dirX = PickDirection((int)x, width, area.X, area.Right, lastDir);
            bool vertical = _rng.NextDouble() < VerticalShare;
            // Angle from the horizontal: 50–85° for up/down walks, 0–35° for sideways ones.
            double deg = vertical ? 50 + _rng.NextDouble() * 35 : _rng.NextDouble() * 35;
            int dirY;
            double roomUp = y - area.Y, roomDown = maxY - y;
            if (roomUp < height / 4.0) dirY = 1;
            else if (roomDown < height / 4.0) dirY = -1;
            else dirY = _rng.NextDouble() < 0.5 ? -1 : 1;
            double best = -1; double[] pick = null;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                double a = deg * Math.PI / 180;
                double tx = Math.Max(area.X, Math.Min(maxX, x + dirX * travelPx * Math.Cos(a)));
                double ty = Math.Max(area.Y, Math.Min(maxY, y + dirY * travelPx * Math.Sin(a)));
                double d = Math.Sqrt((tx - x) * (tx - x) + (ty - y) * (ty - y));
                if (d > best) { best = d; pick = new[] { tx, ty }; }
                if (d >= travelPx * 0.4) break;
                dirX = -dirX; dirY = -dirY;
            }
            return pick;
        }
    }

    public enum PairRule { BothWorking, DoneWhileWorking, IdleGreeting, Bump }

    /// <summary>
    /// One timed piece of a pair interaction for one pet. During [AtMs, AtMs+DurationMs) the pet shows
    /// <see cref="Anim"/> (or turns toward the partner when <see cref="Face"/> != 0); <see cref="Bubble"/> pops at AtMs.
    /// Gaps show the pet's own status animation.
    /// </summary>
    public class Beat
    {
        public int AtMs, DurationMs;
        public string Anim;      // e.g. idle_look / idle_bounce
        public int Face;         // -1 left, +1 right: short turn (still side frame from walk_left / walk_right)
        /// <summary>Draw <see cref="Anim"/> mirrored (social gestures that face right, aimed at a partner on the left).</summary>
        public bool Mirror;
        public string Bubble;
        public int BubbleMs = 1800;

        public int EndMs { get { return AtMs + DurationMs; } }
    }

    public class InteractionPlan
    {
        public PairRule Rule;
        public string KeyA, KeyB;
        public List<Beat> BeatsA = new List<Beat>(), BeatsB = new List<Beat>();
    }

    /// <summary>What the coordinator needs to know about one pet; built by the app every evaluation.</summary>
    public class PetSnapshot
    {
        public string Key;
        public PetStatus Status;
        /// <summary>False for an agent without a status interface (Gemini desktop): it can't be a precise condition.</summary>
        public bool StatusCapable;
        /// <summary>Walking, already in an interaction, dragged, previewing, closing or hidden.</summary>
        public bool Busy;
        public double CenterX, Bottom;
        public int Width;
    }

    /// <summary>
    /// Local pair rules (no model calls): both working → glance and cheer; one just finished while the other works →
    /// finisher turns to the worker, worker answers; both idle and close → greeting. Each qualifying occurrence rolls
    /// <see cref="Probability"/> (default 20%); a pair triggers at most once per <see cref="CooldownSeconds"/> (60 s).
    /// Waiting / Error pets never take part.
    /// </summary>
    public class InteractionCoordinator
    {
        private readonly Random _rng;
        public bool Enabled = true;
        public double Probability = 0.2;
        public int CooldownSeconds = 60;
        /// <summary>Idle pets greet only when their centres are within this many pet widths.</summary>
        public double NearWidths = 2.5;
        /// <summary>Off when the group celebration handles finished tasks (one scheduler per character, not two).</summary>
        public bool DoneRuleEnabled = true;

        private readonly Dictionary<string, PetStatus> _lastStatus = new Dictionary<string, PetStatus>();
        private readonly Dictionary<string, DateTime> _lastTrigger = new Dictionary<string, DateTime>();
        private readonly Dictionary<string, DateTime> _lastRoll = new Dictionary<string, DateTime>();
        private HashSet<string> _activeConditions = new HashSet<string>();

        public InteractionCoordinator(Random rng) { _rng = rng ?? new Random(); }

        public static string PairKey(string a, string b)
        {
            return string.CompareOrdinal(a, b) <= 0 ? a + "|" + b : b + "|" + a;
        }

        public DateTime? LastTrigger(string a, string b)
        {
            DateTime t;
            return _lastTrigger.TryGetValue(PairKey(a, b), out t) ? (DateTime?)t : null;
        }

        private static bool IsWorking(PetStatus s) { return s == PetStatus.Working || s == PetStatus.Thinking; }
        private static bool IsImportant(PetStatus s) { return s == PetStatus.Waiting || s == PetStatus.Error; }

        public List<InteractionPlan> Evaluate(IList<PetSnapshot> pets, DateTime nowUtc)
        {
            var plans = new List<InteractionPlan>();
            // "Just finished" is an edge: evaluated once when Done first appears, never re-celebrated.
            var justDone = new HashSet<string>();
            foreach (var p in pets)
            {
                PetStatus last;
                bool seen = _lastStatus.TryGetValue(p.Key, out last);
                if (p.Status == PetStatus.Done && (!seen || last != PetStatus.Done)) justDone.Add(p.Key);
                _lastStatus[p.Key] = p.Status;
            }
            foreach (var k in _lastStatus.Keys.ToList())
                if (!pets.Any(p => p.Key == k)) _lastStatus.Remove(k);

            var active = new HashSet<string>();
            if (!Enabled || Probability <= 0) { _activeConditions = active; return plans; }

            var used = new HashSet<string>();
            var ordered = pets.OrderBy(p => p.Key, StringComparer.Ordinal).ToList();
            for (int i = 0; i < ordered.Count; i++)
            {
                for (int j = i + 1; j < ordered.Count; j++)
                {
                    var a = ordered[i];
                    var b = ordered[j];
                    if (!a.StatusCapable || !b.StatusCapable) continue;
                    if (IsImportant(a.Status) || IsImportant(b.Status)) continue;
                    var pair = PairKey(a.Key, b.Key);

                    PairRule rule;
                    bool edge;
                    PetSnapshot first = a, second = b;   // first = the one who starts (finisher / greeter)
                    if (DoneRuleEnabled && justDone.Contains(a.Key) && IsWorking(b.Status)) { rule = PairRule.DoneWhileWorking; edge = true; }
                    else if (DoneRuleEnabled && justDone.Contains(b.Key) && IsWorking(a.Status)) { rule = PairRule.DoneWhileWorking; edge = true; first = b; second = a; }
                    else if (IsWorking(a.Status) && IsWorking(b.Status)) { rule = PairRule.BothWorking; edge = false; }
                    else if (a.Status == PetStatus.Running && b.Status == PetStatus.Running && !a.Busy && !b.Busy && Near(a, b)) { rule = PairRule.IdleGreeting; edge = false; }
                    else continue;

                    var condKey = pair + "#" + rule;
                    bool shouldRoll;
                    if (edge) shouldRoll = true;
                    else
                    {
                        active.Add(condKey);
                        DateTime lr;
                        // Persistent combos roll when they first appear, then again once per cooldown while they hold.
                        shouldRoll = !_activeConditions.Contains(condKey)
                            || !_lastRoll.TryGetValue(condKey, out lr)
                            || (nowUtc - lr).TotalSeconds >= CooldownSeconds;
                    }
                    if (!shouldRoll) continue;
                    if (InCooldown(pair, nowUtc)) continue;
                    if (a.Busy || b.Busy || used.Contains(a.Key) || used.Contains(b.Key)) continue;

                    _lastRoll[condKey] = nowUtc;
                    if (_rng.NextDouble() >= Probability) continue;

                    _lastTrigger[pair] = nowUtc;
                    used.Add(a.Key); used.Add(b.Key);
                    plans.Add(BuildPlan(rule, first, second));
                }
            }
            _activeConditions = active;
            return plans;
        }

        private bool InCooldown(string pair, DateTime now)
        {
            DateTime t;
            return _lastTrigger.TryGetValue(pair, out t) && (now - t).TotalSeconds < CooldownSeconds;
        }

        private bool Near(PetSnapshot a, PetSnapshot b)
        {
            double w = Math.Max(a.Width, b.Width);
            return Math.Abs(a.CenterX - b.CenterX) <= NearWidths * w && Math.Abs(a.Bottom - b.Bottom) <= w;
        }

        /// <summary>
        /// Scripts from idle_bounce, a short turn, bubbles and, for a greeting, interact_wave toward each other
        /// (a character without the wave shows its own animation under the bubble). The app may turn a greeting
        /// into a high-five instead (<see cref="HighFive"/>).
        /// </summary>
        public static InteractionPlan BuildPlan(PairRule rule, PetSnapshot first, PetSnapshot second)
        {
            int toSecond = second.CenterX >= first.CenterX ? 1 : -1;
            var p = new InteractionPlan { Rule = rule, KeyA = first.Key, KeyB = second.Key };
            switch (rule)
            {
                case PairRule.BothWorking:
                    // Low-key: a quick glance each, then straight back to the working animation (≈2.4 s).
                    p.BeatsA.Add(new Beat { AtMs = 0, DurationMs = 1100, Face = toSecond, Bubble = "一起加油！", BubbleMs = 1800 });
                    p.BeatsB.Add(new Beat { AtMs = 700, DurationMs = 1100, Face = -toSecond, Bubble = "嗯！", BubbleMs = 1500 });
                    break;
                case PairRule.DoneWhileWorking:
                    // Finisher keeps its own "完成啦！" status bubble; turns to the worker, then bounces.
                    p.BeatsA.Add(new Beat { AtMs = 0, DurationMs = 900, Face = toSecond });
                    p.BeatsA.Add(new Beat { AtMs = 900, DurationMs = 1500, Anim = "idle_bounce" });
                    p.BeatsB.Add(new Beat { AtMs = 400, DurationMs = 1200, Face = -toSecond, Bubble = "辛苦啦～", BubbleMs = 2000 });
                    break;
                default: // IdleGreeting: A waves at B, B notices and waves back
                    p.BeatsA.Add(new Beat { AtMs = 0, DurationMs = 500, Face = toSecond });
                    p.BeatsA.Add(HighFive.Wave(500, toSecond, "嗨～"));
                    p.BeatsA.Add(new Beat { AtMs = 2600, DurationMs = 1000, Anim = "idle_bounce" });
                    p.BeatsB.Add(new Beat { AtMs = 600, DurationMs = 700, Face = -toSecond });
                    p.BeatsB.Add(HighFive.Wave(1300, -toSecond, "你好呀！"));
                    break;
            }
            return p;
        }

        /// <summary>
        /// A walker ran into another pet: the walker faces it and says sorry, the other turns around and answers.
        /// Not subject to the 20% roll (it's a physical reaction); the app rate-limits it per pair.
        /// </summary>
        public static InteractionPlan BuildBump(string walkerKey, double walkerCenterX, string otherKey, double otherCenterX, string walkerLine, string otherLine)
        {
            int toOther = otherCenterX >= walkerCenterX ? 1 : -1;
            var p = new InteractionPlan { Rule = PairRule.Bump, KeyA = walkerKey, KeyB = otherKey };
            p.BeatsA.Add(new Beat { AtMs = 0, DurationMs = 1300, Face = toOther, Bubble = walkerLine, BubbleMs = 2000 });
            p.BeatsA.Add(new Beat { AtMs = 1300, DurationMs = 900, Anim = "idle_bounce" });
            p.BeatsB.Add(new Beat { AtMs = 350, DurationMs = 1400, Face = -toOther, Bubble = otherLine, BubbleMs = 2000 });
            return p;
        }

        public static int ScriptLengthMs(IEnumerable<Beat> beats)
        {
            int end = 0;
            foreach (var b in beats) end = Math.Max(end, Math.Max(b.EndMs, b.Bubble != null ? b.AtMs + b.BubbleMs : 0));
            return end;
        }
    }
}

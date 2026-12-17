using System;
using System.Collections.Generic;
using System.Linq;

namespace AgentPet.Core
{
    /// <summary>
    /// 任务托管: the chat dialog's tasks run in AgentPetTaskHost.exe, a small background process that outlives the pet.
    /// The pet talks to it over a named pipe, one JSON object per line. If the pet closes (or restarts after a
    /// self-check), the task keeps running; the next pet connects, gets each target's current turn and replays it.
    /// </summary>
    public static class TaskWire
    {
        public const int Version = 1;
        public const string HostExe = "AgentPetTaskHost.exe";

        /// <summary>One host per settings file (the same key as the pet's single-instance lock), so a test pet never shares the real one.</summary>
        public static string KeyFor(string settingsPath)
        {
            return ((uint)(settingsPath ?? "").ToLowerInvariant().GetHashCode()).ToString("x8");
        }

        public static string PipeName(string key) { return "AgentDesktopPet.Tasks.v1." + key; }
        public static string MutexName(string key) { return "AgentDesktopPet.TaskHost." + key; }

        public static bool Ends(ConnKind k)
        {
            return k == ConnKind.Done || k == ConnKind.Error || k == ConnKind.AuthError || k == ConnKind.Cancelled;
        }

        public static Dictionary<string, object> EventObj(ConnEvent e)
        {
            var d = new Dictionary<string, object> { { "kind", e.Kind.ToString() } };
            if (e.Text != null) d["text"] = e.Text;
            if (e.Id != null) d["id"] = e.Id;
            return d;
        }

        public static ConnEvent ToEvent(Dictionary<string, object> d)
        {
            ConnKind k;
            if (d == null || !Enum.TryParse(Json.Str(d, "kind", ""), out k)) return null;
            return new ConnEvent(k, Json.Str(d, "text", null), Json.Str(d, "id", null));
        }

        public static string Line(Dictionary<string, object> msg)
        {
            return Json.CreateSerializer().Serialize(msg);
        }
    }

    /// <summary>One target's latest turn as the host saw it.</summary>
    public class TaskTurn
    {
        public string Target, TurnId, Session, Model;
        public bool Finished;
        public DateTime FinishedUtc;
        public readonly List<ConnEvent> Events = new List<ConnEvent>();
    }

    /// <summary>
    /// The host's memory of each target's latest turn: enough to replay it to a pet that connects later.
    /// Streamed text is merged as it comes, so a long reply is a handful of entries. Kept in memory only.
    /// </summary>
    public class TaskBook
    {
        public const int MaxEvents = 2000;
        private readonly object _lock = new object();
        private readonly Dictionary<string, TaskTurn> _turns = new Dictionary<string, TaskTurn>();

        public void Begin(string target, string turnId)
        {
            lock (_lock) _turns[target] = new TaskTurn { Target = target, TurnId = turnId };
        }

        /// <summary>Records an event of the target's current turn; returns that turn's id (null when no turn is open).</summary>
        public string Add(string target, ConnEvent e, DateTime nowUtc)
        {
            lock (_lock)
            {
                TaskTurn t;
                if (!_turns.TryGetValue(target, out t) || t.Finished) return null;
                if (e.Kind == ConnKind.Session && !string.IsNullOrEmpty(e.Text)) t.Session = e.Text;
                if (e.Kind == ConnKind.Model && !string.IsNullOrEmpty(e.Text)) t.Model = e.Text;
                var last = t.Events.Count > 0 ? t.Events[t.Events.Count - 1] : null;
                if (e.Kind == ConnKind.TextDelta && last != null && last.Kind == ConnKind.TextDelta && last.Id == e.Id)
                    last.Text = (last.Text ?? "") + (e.Text ?? "");
                else if ((e.Kind == ConnKind.Thinking || e.Kind == ConnKind.Working) && last != null && last.Kind == e.Kind && last.Text == e.Text) { }
                else if (t.Events.Count < MaxEvents || TaskWire.Ends(e.Kind) || e.Kind == ConnKind.Permission || e.Kind == ConnKind.PermissionResolved)
                    t.Events.Add(new ConnEvent(e.Kind, e.Text, e.Id));
                if (TaskWire.Ends(e.Kind)) { t.Finished = true; t.FinishedUtc = nowUtc; }
                return t.TurnId;
            }
        }

        /// <summary>The pet has shown the end of this turn: no need to keep it for a later pet.</summary>
        public void Ack(string target, string turnId)
        {
            lock (_lock)
            {
                TaskTurn t;
                if (_turns.TryGetValue(target, out t) && t.TurnId == turnId && t.Finished) _turns.Remove(target);
            }
        }

        /// <summary>Turns a newly connected pet should see: running ones, and finished ones nobody has shown yet.</summary>
        public List<TaskTurn> Snapshot()
        {
            lock (_lock)
                return _turns.Values.Select(t =>
                {
                    var c = new TaskTurn { Target = t.Target, TurnId = t.TurnId, Session = t.Session, Model = t.Model, Finished = t.Finished, FinishedUtc = t.FinishedUtc };
                    c.Events.AddRange(TaskReplay.Compact(t.Events));
                    return c;
                }).ToList();
        }

        public bool AnyRunning { get { lock (_lock) return _turns.Values.Any(t => !t.Finished); } }

        /// <summary>A finished turn no pet has shown yet, younger than keep: worth staying alive for.</summary>
        public bool AnyUnshown(DateTime nowUtc, TimeSpan keep)
        {
            lock (_lock) return _turns.Values.Any(t => t.Finished && nowUtc - t.FinishedUtc < keep);
        }
    }

    public static class TaskReplay
    {
        /// <summary>Events to replay: a confirmation that was already answered isn't asked again.</summary>
        public static List<ConnEvent> Compact(IEnumerable<ConnEvent> events)
        {
            var list = events.Select(e => new ConnEvent(e.Kind, e.Text, e.Id)).ToList();
            var resolved = new HashSet<string>(list.Where(e => e.Kind == ConnKind.PermissionResolved && e.Id != null).Select(e => e.Id));
            return list.Where(e => !(e.Kind == ConnKind.Permission && e.Id != null && resolved.Contains(e.Id))).ToList();
        }
    }
}

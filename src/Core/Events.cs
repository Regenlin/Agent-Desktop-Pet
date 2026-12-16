using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace AgentPet.Core
{
    /// <summary>Canonical, content-free event kinds. Nothing else about a session is ever transported.</summary>
    public enum EventKind
    {
        SessionStart,
        Thinking,
        Working,
        Waiting,
        Done,
        Error,
        Idle,
        SessionEnd,
        /// <summary>Short whitelisted reaction chosen by an agent's model through the pet_react MCP tool.</summary>
        React,
        /// <summary>Quota reading (DeepSeek plugin): wallet balances and/or a finished task's token count. Never drives a state.</summary>
        Usage
    }

    public class ProcRef
    {
        public int Pid;
        public long StartUtcTicks; // 0 = unknown
        public ProcRef() { }
        public ProcRef(int pid, long ticks) { Pid = pid; StartUtcTicks = ticks; }
    }

    /// <summary>
    /// One status event. Only: source, kind, the hook/event NAME (from an allow-list), a session id,
    /// the sender's process chain and a timestamp. Never prompts, messages, tool input, paths or keys.
    /// </summary>
    public class AgentEvent
    {
        public const int WireVersion = 1;
        public string Source;          // claude / codex / deepseek / gemini
        public EventKind Kind;
        public string RawName;         // e.g. "PreToolUse" or "turn/end"; allow-listed names only
        public string Session;         // may be empty
        public int SenderPid;
        public List<ProcRef> Chain = new List<ProcRef>();  // sender first, then parents
        public bool Simulated;
        /// <summary>The sender's parent had already exited, so the chain can't reach the agent process.</summary>
        public bool Orphaned;
        public int TargetPid;          // simulation only: address an instance directly
        public DateTime TimeUtc;
        /// <summary>Model id the agent reported (Antigravity modelName), sanitised; may be empty.</summary>
        public string Model;
        /// <summary>React only: a whitelisted action id (see PetReactions).</summary>
        public string Action;
        /// <summary>Usage only: wallets (null = not read this time) and tokens of the task that just ended.</summary>
        public List<UsageMoney> Balances, Bonus;
        public long Tokens;

        public static readonly string[] Sources = { "claude", "codex", "deepseek", "gemini", "antigravity" };

        public string ToWire()
        {
            var d = new Dictionary<string, object>();
            d["v"] = WireVersion;
            d["source"] = Source;
            d["kind"] = KindName(Kind);
            if (!string.IsNullOrEmpty(RawName)) d["hook"] = RawName;
            if (!string.IsNullOrEmpty(Session)) d["session"] = Session;
            d["pid"] = SenderPid;
            d["chain"] = Chain.Select(c => (object)new Dictionary<string, object> { { "pid", c.Pid }, { "start", c.StartUtcTicks.ToString(CultureInfo.InvariantCulture) } }).ToList();
            if (Simulated) d["sim"] = true;
            if (Orphaned) d["orphan"] = true;
            if (TargetPid != 0) d["target"] = TargetPid;
            if (!string.IsNullOrEmpty(Model)) d["model"] = Model;
            if (!string.IsNullOrEmpty(Action)) d["action"] = Action;
            if (Balances != null) d["balance"] = Balances.Select(m => (object)new Dictionary<string, object> { { "currency", m.Currency }, { "balance", m.Amount.ToString(CultureInfo.InvariantCulture) } }).ToList();
            if (Bonus != null) d["bonus"] = Bonus.Select(m => (object)new Dictionary<string, object> { { "currency", m.Currency }, { "balance", m.Amount.ToString(CultureInfo.InvariantCulture) } }).ToList();
            if (Tokens > 0) d["tokens"] = Tokens;
            d["ts"] = TimeUtc.ToString("o", CultureInfo.InvariantCulture);
            return Json.CreateSerializer().Serialize(d);
        }

        /// <summary>Parses one wire line. Returns null for anything malformed or unknown.</summary>
        public static AgentEvent FromWire(string line)
        {
            if (string.IsNullOrWhiteSpace(line) || line.Length > 16384) return null;
            Dictionary<string, object> d;
            try { d = Json.ParseObject(line); }
            catch (Exception) { return null; }
            if ((int)Json.Num(d, "v", 0) != WireVersion) return null;
            var e = new AgentEvent();
            e.Source = Json.Str(d, "source", "");
            if (!Sources.Contains(e.Source)) return null;
            EventKind k;
            if (!TryParseKind(Json.Str(d, "kind", ""), out k)) return null;
            e.Kind = k;
            e.RawName = Clip(Json.Str(d, "hook", null), 64);
            e.Session = Clip(Json.Str(d, "session", "") ?? "", 128);
            e.SenderPid = (int)Json.Num(d, "pid", 0);
            e.Simulated = Json.Bool(d, "sim", false);
            e.Orphaned = Json.Bool(d, "orphan", false);
            e.TargetPid = (int)Json.Num(d, "target", 0);
            e.Model = ModelNames.Sanitize(Json.Str(d, "model", null));
            if (e.Kind == EventKind.React)
            {
                e.Action = Json.Str(d, "action", null);
                if (!PetReactions.IsKnown(e.Action)) return null;   // never an arbitrary animation / command
            }
            if (e.Kind == EventKind.Usage)
            {
                e.Balances = UsageParse.Money(Json.Arr(d, "balance"), "balance");
                e.Bonus = UsageParse.Money(Json.Arr(d, "bonus"), "balance");
                var tok = UsageParse.Number(d, "tokens") ?? 0;
                e.Tokens = tok > 0 && tok < 1e13 ? (long)tok : 0;
                if (e.Balances == null && e.Tokens == 0) return null;
            }
            DateTime ts;
            e.TimeUtc = DateTime.TryParse(Json.Str(d, "ts", ""), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out ts) ? ts.ToUniversalTime() : DateTime.UtcNow;
            var chain = Json.Arr(d, "chain");
            if (chain != null)
            {
                foreach (var o in chain.Cast<object>().Take(64))
                {
                    var c = o as Dictionary<string, object>;
                    if (c == null) continue;
                    long ticks;
                    long.TryParse(Json.Str(c, "start", "0"), NumberStyles.Integer, CultureInfo.InvariantCulture, out ticks);
                    e.Chain.Add(new ProcRef((int)Json.Num(c, "pid", 0), ticks));
                }
            }
            return e;
        }

        private static string Clip(string s, int max) { return s == null || s.Length <= max ? s : s.Substring(0, max); }

        public static string KindName(EventKind k)
        {
            switch (k)
            {
                case EventKind.SessionStart: return "session_start";
                case EventKind.SessionEnd: return "session_end";
                default: return k.ToString().ToLowerInvariant();
            }
        }

        public static bool TryParseKind(string s, out EventKind k)
        {
            foreach (EventKind v in Enum.GetValues(typeof(EventKind)))
                if (KindName(v) == s) { k = v; return true; }
            k = EventKind.Idle;
            return false;
        }

        /// <summary>Short session id for logs.</summary>
        public string ShortSession { get { return string.IsNullOrEmpty(Session) ? "-" : (Session.Length > 8 ? Session.Substring(0, 8) : Session); } }
    }

    /// <summary>Maps each product's own hook/event names onto EventKind. Unknown names are ignored (null).</summary>
    public static class HookEventMapper
    {
        /// <summary>Claude Code hooks (code.claude.com/docs/en/hooks).</summary>
        public static EventKind? MapClaude(string hookEventName, string notificationType)
        {
            switch (hookEventName)
            {
                case "SessionStart": return EventKind.SessionStart;
                case "UserPromptSubmit": return EventKind.Thinking;
                case "PreToolUse": return EventKind.Working;
                case "PostToolUse": return EventKind.Working;
                case "PostToolUseFailure": return EventKind.Working; // a failed tool is not an agent error
                case "PermissionRequest": return EventKind.Waiting;
                case "Notification":
                    switch (notificationType)
                    {
                        case "permission_prompt":
                        case "elicitation_dialog":
                        case "elicitation_url_dialog":
                        case "agent_needs_input":
                            return EventKind.Waiting;
                        default: return null; // idle_prompt, auth_*, etc. carry no new state
                    }
                case "Stop": return EventKind.Done;
                case "StopFailure": return EventKind.Error;
                case "Interrupt": return EventKind.Idle;
                case "SessionEnd": return EventKind.SessionEnd;
                default: return null;
            }
        }

        /// <summary>Codex hooks (hooks.json). Codex has no error event.</summary>
        public static EventKind? MapCodex(string hookEventName)
        {
            switch (hookEventName)
            {
                case "SessionStart": return EventKind.SessionStart;
                case "UserPromptSubmit": return EventKind.Thinking;
                case "PreToolUse": return EventKind.Working;
                case "PostToolUse": return EventKind.Working;
                case "PermissionRequest": return EventKind.Waiting;
                case "Stop": return EventKind.Done;
                case "Interrupt": return EventKind.Idle;
                case "SessionEnd": return EventKind.SessionEnd;
                default: return null;
            }
        }

        public static readonly string[] ClaudeHookEvents =
        {
            "SessionStart", "UserPromptSubmit", "PreToolUse", "PostToolUse", "PostToolUseFailure",
            "PermissionRequest", "Notification", "Stop", "StopFailure", "Interrupt", "SessionEnd"
        };

        public static readonly string[] CodexHookEvents =
        {
            "SessionStart", "UserPromptSubmit", "PreToolUse", "PostToolUse", "PermissionRequest", "Stop", "Interrupt", "SessionEnd"
        };
    }
}

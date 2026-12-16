using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace AgentPet.Core
{
    /// <summary>
    /// Google Antigravity hooks (antigravity.google/docs/hooks). The hook payload carries far more than we need
    /// (lastUserInput, tool args/results, transcript path ...). Only the fields read here ever leave the hook process.
    /// </summary>
    public static class AntigravityHooks
    {
        public static readonly string[] Events = { "SessionStart", "PreInvocation", "PostInvocation", "PreToolUse", "PostToolUse", "Stop" };

        /// <summary>The few fields we keep. Everything else in the payload is dropped unread.</summary>
        public class Fields
        {
            public string HookEventName;
            public string ConversationId;
            public string RootConversationId;
            public string ModelName;
            public string ToolName;            // used locally to spot ask_question; never transported
            public string TerminationReason;
            public bool? FullyIdle;

            /// <summary>A subagent's own conversation: the root conversation already drives the character.</summary>
            public bool IsSubagent
            {
                get { return !string.IsNullOrEmpty(RootConversationId) && !string.IsNullOrEmpty(ConversationId) && RootConversationId != ConversationId; }
            }

            /// <summary>The id the character state is keyed on (the root conversation).</summary>
            public string SessionKey { get { return string.IsNullOrEmpty(RootConversationId) ? ConversationId : RootConversationId; } }
        }

        public static Fields Extract(Dictionary<string, object> payload)
        {
            var f = new Fields();
            f.HookEventName = Json.Str(payload, "hookEventName", null);
            f.ConversationId = Json.Str(payload, "conversationId", null);
            f.RootConversationId = Json.Str(payload, "rootConversationId", null);
            f.ModelName = Json.Str(payload, "modelName", null);
            var tc = Json.Obj(payload, "toolCall");
            f.ToolName = Json.Str(tc, "name", null);
            f.TerminationReason = Json.Str(payload, "terminationReason", null);
            object v;
            if (payload != null && payload.TryGetValue("fullyIdle", out v) && v is bool) f.FullyIdle = (bool)v;
            return f;
        }

        /// <summary>Maps one hook event onto the pet's states; null = nothing to show (or a subagent).</summary>
        public static EventKind? Map(Fields f)
        {
            if (f == null || f.IsSubagent) return null;
            switch (f.HookEventName)
            {
                case "SessionStart": return EventKind.SessionStart;
                case "PreInvocation":
                case "PostInvocation": return EventKind.Thinking;
                case "PreToolUse":
                    // ask_question pauses the agent until the user answers.
                    return f.ToolName == "ask_question" ? EventKind.Waiting : EventKind.Working;
                case "PostToolUse": return EventKind.Working;
                case "Stop":
                    switch (f.TerminationReason)
                    {
                        case "ERROR": return EventKind.Error;
                        case "USER_CANCELED": return EventKind.Idle;
                    }
                    // Background work (continuation) still running: not done yet.
                    if (f.FullyIdle == false) return EventKind.Working;
                    return EventKind.Done;
                default: return null;
            }
        }
    }

    /// <summary>Model ids are short identifiers; anything else is dropped rather than transported.</summary>
    public static class ModelNames
    {
        public static string Sanitize(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            s = s.Trim();
            if (s.Length == 0 || s.Length > 80) return null;
            // Display names are allowed too ("Claude Opus 4.6 (Thinking)"): spaces and brackets become '-'.
            var sb = new System.Text.StringBuilder();
            foreach (var c in s)
            {
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_' || c == '.' || c == ':' || c == '/' || c == '@';
                if (ok) sb.Append(c);
                else if (c == ' ' || c == '(' || c == ')' || c == '[' || c == ']') { if (sb.Length > 0 && sb[sb.Length - 1] != '-') sb.Append('-'); }
                else return null;
            }
            var r = sb.ToString().Trim('-');
            return r.Length == 0 ? null : r;
        }
    }

    /// <summary>One explicit row of the model → character table.</summary>
    public class ModelRoleRule
    {
        public string Prefix { get; set; }   // matched against the lower-case model id (after an optional "vendor/" part)
        public string Role { get; set; }     // claude / codex / deepseek / gemini
    }

    /// <summary>Which character a model belongs to. Unknown models return null (the host character keeps working).</summary>
    public static class ModelRoles
    {
        public static List<ModelRoleRule> Defaults()
        {
            return new List<ModelRoleRule>
            {
                new ModelRoleRule { Prefix = "gemini", Role = "gemini" },
                new ModelRoleRule { Prefix = "claude", Role = "claude" },
                new ModelRoleRule { Prefix = "anthropic", Role = "claude" },
                new ModelRoleRule { Prefix = "opus", Role = "claude" },
                new ModelRoleRule { Prefix = "sonnet", Role = "claude" },
                new ModelRoleRule { Prefix = "haiku", Role = "claude" },
                new ModelRoleRule { Prefix = "gpt", Role = "codex" },
                new ModelRoleRule { Prefix = "openai", Role = "codex" },
                new ModelRoleRule { Prefix = "codex", Role = "codex" },
                new ModelRoleRule { Prefix = "o1", Role = "codex" },
                new ModelRoleRule { Prefix = "o3", Role = "codex" },
                new ModelRoleRule { Prefix = "o4", Role = "codex" },
                new ModelRoleRule { Prefix = "deepseek", Role = "deepseek" },
            };
        }

        public static string Resolve(string model, IList<ModelRoleRule> rules)
        {
            model = ModelNames.Sanitize(model);
            if (model == null || rules == null) return null;
            var m = model.ToLowerInvariant();
            var candidates = new List<string> { m };
            int slash = m.LastIndexOf('/');
            if (slash >= 0 && slash < m.Length - 1) candidates.Add(m.Substring(slash + 1));
            foreach (var r in rules)
            {
                if (r == null || string.IsNullOrEmpty(r.Prefix) || string.IsNullOrEmpty(r.Role)) continue;
                var p = r.Prefix.ToLowerInvariant();
                foreach (var c in candidates)
                    if (c.StartsWith(p, StringComparison.Ordinal) && (c.Length == p.Length || !char.IsLetter(c[p.Length]))) return r.Role;
            }
            // Ids that put the family later ("models/MODEL_CLAUDE_4_OPUS", "antigravity-claude-opus-4-6"): a whole word
            // that is one of the table's names. Only whole words, so e.g. "gpt" inside another word doesn't count.
            var words = m.Split(new[] { '-', '_', '.', ':', '/', '@' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var r in rules)
            {
                if (r == null || string.IsNullOrEmpty(r.Prefix) || string.IsNullOrEmpty(r.Role) || r.Prefix.Length < 3) continue;
                var p = r.Prefix.ToLowerInvariant();
                foreach (var w in words) if (w == p) return r.Role;
            }
            return null;
        }
    }

    /// <summary>The ONLY reactions an agent model may ask for (pet_react). Each maps to an existing animation.</summary>
    public static class PetReactions
    {
        public class Reaction
        {
            public string Id;
            public string Anim;        // preferred animation
            public string Fallback;    // for asset sets without the preferred one (v2)
            public string Description;
            public int DurationMs;
        }

        public static readonly Reaction[] All =
        {
            new Reaction { Id = "wave", Anim = "interact_wave", Fallback = "idle_bounce", Description = "挥手打招呼 / wave hello", DurationMs = 2400 },
            new Reaction { Id = "cheer", Anim = "interact_cheer", Fallback = "idle_bounce", Description = "加油打气 / cheer", DurationMs = 2400 },
            new Reaction { Id = "celebrate", Anim = "celebrate_self", Fallback = "idle_bounce", Description = "庆祝小成功 / celebrate a small win", DurationMs = 2600 },
            new Reaction { Id = "bounce", Anim = "idle_bounce", Fallback = "idle_bounce", Description = "开心地跳一下 / happy hop", DurationMs = 1800 },
            new Reaction { Id = "look_around", Anim = "idle_look", Fallback = "idle_look", Description = "左右张望 / look around", DurationMs = 2200 },
            new Reaction { Id = "ponder", Anim = "thinking", Fallback = "thinking", Description = "认真想一想 / ponder", DurationMs = 2400 },
        };

        public static bool IsKnown(string id) { return id != null && All.Any(r => r.Id == id); }

        public static Reaction Get(string id) { return All.FirstOrDefault(r => r.Id == id); }
    }

    /// <summary>
    /// Rate limit / dedupe for model-triggered reactions, per session. Reactions are decoration: they never
    /// replace waiting / error, a flood is dropped, and each one ends by itself (the pet restores its state).
    /// </summary>
    public class ReactionGate
    {
        public TimeSpan MinInterval = TimeSpan.FromSeconds(6);
        public TimeSpan SameActionInterval = TimeSpan.FromSeconds(20);
        public int MaxPerMinute = 4;
        public TimeSpan SessionFresh = TimeSpan.FromMinutes(5);

        private class Track { public DateTime Last = DateTime.MinValue; public Dictionary<string, DateTime> ByAction = new Dictionary<string, DateTime>(); public List<DateTime> Recent = new List<DateTime>(); }
        private readonly Dictionary<string, Track> _tracks = new Dictionary<string, Track>();

        public enum Verdict { Play, UnknownAction, NoSession, StaleSession, Blocked, TooSoon, Duplicate, TooMany }

        /// <param name="sessionKey">Session the reaction belongs to (may be empty when the tool got no id).</param>
        /// <param name="sessionLastEvent">When that session last had a real hook event; null = unknown session.</param>
        /// <param name="status">What the character currently shows.</param>
        public Verdict Check(string action, string sessionKey, DateTime? sessionLastEvent, PetStatus status, DateTime nowUtc)
        {
            if (!PetReactions.IsKnown(action)) return Verdict.UnknownAction;
            if (sessionLastEvent == null) return Verdict.NoSession;
            if (nowUtc - sessionLastEvent.Value > SessionFresh) return Verdict.StaleSession;
            if (status == PetStatus.Waiting || status == PetStatus.Error) return Verdict.Blocked;
            var key = sessionKey ?? "";
            Track t;
            if (!_tracks.TryGetValue(key, out t)) { t = new Track(); _tracks[key] = t; }
            if (nowUtc - t.Last < MinInterval) return Verdict.TooSoon;
            DateTime lastSame;
            if (t.ByAction.TryGetValue(action, out lastSame) && nowUtc - lastSame < SameActionInterval) return Verdict.Duplicate;
            t.Recent.RemoveAll(x => nowUtc - x > TimeSpan.FromMinutes(1));
            if (t.Recent.Count >= MaxPerMinute) return Verdict.TooMany;
            t.Last = nowUtc;
            t.ByAction[action] = nowUtc;
            t.Recent.Add(nowUtc);
            if (_tracks.Count > 200) { foreach (var k in _tracks.Where(kv => nowUtc - kv.Value.Last > TimeSpan.FromMinutes(10)).Select(kv => kv.Key).ToList()) _tracks.Remove(k); }
            return Verdict.Play;
        }
    }
}

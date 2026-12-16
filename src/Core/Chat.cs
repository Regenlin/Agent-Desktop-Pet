using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace AgentPet.Core
{
    /// <summary>An agent the chat window can address. Id is the routing identity; Role is only the character shown.</summary>
    public class ChatTarget
    {
        public string Id;            // claude / codex / deepseek / gemini / antigravity
        public string Display;       // what the user types after @ (canonical)
        public string[] Aliases;     // lower-case alternatives
        public string Role;          // character role
    }

    public class ParsedMessage
    {
        public ChatTarget Target;
        public string Body;
        public string Error;        // null when ok
        public bool Ok { get { return Error == null; } }
    }

    /// <summary>"@角色 消息" parsing and completion. Never guesses a target.</summary>
    public static class ChatTargets
    {
        public static readonly ChatTarget[] All =
        {
            new ChatTarget { Id = "claude", Display = "Claude", Aliases = new[] { "claude", "claudecode", "claude-code", "克劳德" }, Role = "claude" },
            new ChatTarget { Id = "codex", Display = "Codex", Aliases = new[] { "codex", "gpt", "gptcodex", "chatgpt" }, Role = "codex" },
            new ChatTarget { Id = "deepseek", Display = "DeepSeek", Aliases = new[] { "deepseek", "dsh", "深度求索" }, Role = "deepseek" },
            new ChatTarget { Id = "gemini", Display = "Gemini", Aliases = new[] { "gemini" }, Role = "gemini" },
            new ChatTarget { Id = "antigravity", Display = "Antigravity", Aliases = new[] { "antigravity", "agy", "反重力" }, Role = "gemini" },
        };

        public static ChatTarget Find(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            var n = name.Trim().ToLowerInvariant();
            return All.FirstOrDefault(t => t.Id == n || t.Display.ToLowerInvariant() == n || t.Aliases.Contains(n));
        }

        public static ParsedMessage Parse(string text)
        {
            var r = new ParsedMessage();
            text = (text ?? "").Trim();
            if (text.Length == 0) { r.Error = "消息是空的"; return r; }
            if (text[0] != '@' && text[0] != '＠')
            {
                r.Error = "请用“@角色 消息”指定发给谁，例如 @Claude 帮我看看这个项目。可选：" + Names();
                return r;
            }
            int i = 1;
            while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] != '，' && text[i] != ',' && text[i] != '：' && text[i] != ':') i++;
            var name = text.Substring(1, i - 1);
            var target = Find(name);
            if (target == null)
            {
                r.Error = name.Length == 0 ? "@ 后面要写角色名。可选：" + Names() : "不认识“@" + name + "”。可选：" + Names();
                return r;
            }
            var body = i < text.Length ? text.Substring(i).TrimStart(' ', '\t', '\r', '\n', '，', ',', '：', ':') : "";
            if (body.Trim().Length == 0) { r.Error = "@" + target.Display + " 后面还没写内容"; return r; }
            r.Target = target;
            r.Body = body;
            return r;
        }

        /// <summary>The target named at the start once its name is finished ("@Codex "), for the character's reaction; else null.</summary>
        public static ChatTarget LeadingTarget(string text)
        {
            text = (text ?? "").TrimStart();
            if (text.Length < 2 || (text[0] != '@' && text[0] != '＠')) return null;
            int i = 1;
            while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] != '，' && text[i] != ',' && text[i] != '：' && text[i] != ':') i++;
            if (i >= text.Length) return null;   // still typing the name
            return Find(text.Substring(1, i - 1));
        }

        public static string Names() { return string.Join(" / ", All.Select(t => "@" + t.Display).ToArray()); }

        /// <summary>Completion candidates for a partial name typed after '@'.</summary>
        public static List<ChatTarget> Complete(string partial)
        {
            var p = (partial ?? "").ToLowerInvariant();
            return All.Where(t => t.Display.ToLowerInvariant().StartsWith(p) || t.Aliases.Any(a => a.StartsWith(p))).ToList();
        }

        /// <summary>If the caret sits right after "@xyz" (no space yet), returns "xyz" and where the '@' is; else null.</summary>
        public static string MentionAt(string text, int caret, out int atIndex)
        {
            atIndex = -1;
            if (text == null || caret <= 0 || caret > text.Length) return null;
            int i = caret - 1;
            while (i >= 0 && !char.IsWhiteSpace(text[i]) && text[i] != '@' && text[i] != '＠') i--;
            if (i < 0 || (text[i] != '@' && text[i] != '＠')) return null;
            if (i > 0 && !char.IsWhiteSpace(text[i - 1])) return null;
            atIndex = i;
            return text.Substring(i + 1, caret - i - 1);
        }
    }

    // ---------------------------------------------------------------- connector events

    public enum ConnKind
    {
        Session,     // Text = session / thread id
        Model,       // Text = model id
        TextDelta,   // streamed reply text
        Text,        // a complete reply block
        Thinking,
        Working,     // Text = short tool label (shown in the chat only)
        Permission,  // Id = request id, Text = what it wants to do
        PermissionResolved,
        Done,
        Cancelled,
        Error,       // Text = message
        AuthError,   // Text = how to fix
    }

    public class ConnEvent
    {
        public ConnKind Kind;
        public string Text;
        public string Id;
        public ConnEvent(ConnKind k, string text = null, string id = null) { Kind = k; Text = text; Id = id; }
        public override string ToString() { return Kind + (Text != null ? ":" + Text : ""); }

        /// <summary>The pet state this event stands for (null = none).</summary>
        public EventKind? PetKind
        {
            get
            {
                switch (Kind)
                {
                    case ConnKind.Thinking: case ConnKind.TextDelta: case ConnKind.Text: return EventKind.Thinking;
                    case ConnKind.Working: case ConnKind.PermissionResolved: return EventKind.Working;
                    case ConnKind.Permission: return EventKind.Waiting;
                    case ConnKind.Done: return EventKind.Done;
                    case ConnKind.Cancelled: return EventKind.Idle;
                    case ConnKind.Error: case ConnKind.AuthError: return EventKind.Error;
                    default: return null;
                }
            }
        }
    }

    /// <summary>Claude Code `-p --output-format stream-json --verbose` lines.</summary>
    public static class ClaudeStream
    {
        public static List<ConnEvent> Parse(string line)
        {
            var list = new List<ConnEvent>();
            Dictionary<string, object> m;
            try { m = Json.ParseObject(line); } catch (Exception) { return list; }
            var type = Json.Str(m, "type", "");
            switch (type)
            {
                case "system":
                    if (Json.Str(m, "subtype", "") == "init")
                    {
                        list.Add(new ConnEvent(ConnKind.Session, Json.Str(m, "session_id", null)));
                        var model = Json.Str(m, "model", null);
                        if (model != null) list.Add(new ConnEvent(ConnKind.Model, model));
                        list.Add(new ConnEvent(ConnKind.Thinking));
                    }
                    break;
                case "assistant":
                    var msg = Json.Obj(m, "message");
                    if (Json.Str(m, "error", null) == "authentication_failed" || Json.Str(m, "api_error", null) == "no_credential")
                    {
                        list.Add(new ConnEvent(ConnKind.AuthError, "Claude Code CLI 还没登录"));
                        break;
                    }
                    var content = Json.Arr(msg, "content");
                    if (content == null) break;
                    foreach (var o in content)
                    {
                        var c = o as Dictionary<string, object>;
                        var ct = Json.Str(c, "type", "");
                        if (ct == "text") { var t = Json.Str(c, "text", ""); if (t.Length > 0) list.Add(new ConnEvent(ConnKind.Text, t)); }
                        else if (ct == "tool_use") list.Add(new ConnEvent(ConnKind.Working, Json.Str(c, "name", "tool")));
                        else if (ct == "thinking") list.Add(new ConnEvent(ConnKind.Thinking));
                    }
                    break;
                case "result":
                    bool isError = Json.Bool(m, "is_error", false);
                    var sub = Json.Str(m, "subtype", "");
                    if (Json.Str(m, "api_error", null) == "no_credential") list.Add(new ConnEvent(ConnKind.AuthError, "Claude Code CLI 还没登录"));
                    else if (isError || sub.StartsWith("error")) list.Add(new ConnEvent(ConnKind.Error, Json.Str(m, "result", null) ?? sub));
                    else list.Add(new ConnEvent(ConnKind.Done));
                    break;
            }
            return list;
        }
    }

    /// <summary>DeepSeek Harness `dsh --profile headless --json` events.</summary>
    public static class DshStream
    {
        public static List<ConnEvent> Parse(string line)
        {
            var list = new List<ConnEvent>();
            Dictionary<string, object> m;
            try { m = Json.ParseObject(line); } catch (Exception) { return list; }
            switch (Json.Str(m, "type", ""))
            {
                case "session": list.Add(new ConnEvent(ConnKind.Session, Json.Str(m, "sessionId", null))); break;
                case "status":
                    var phase = Json.Str(m, "phase", "");
                    if (phase == "turn_start") list.Add(new ConnEvent(ConnKind.Thinking));
                    else if (phase == "turn_end")
                    {
                        var reason = Json.Obj(m, "reason");
                        var kind = Json.Str(reason, "kind", "");
                        if (kind == "error")
                        {
                            var err = Json.Obj(reason, "error");
                            var code = Json.Str(err, "code", "");
                            var msg = Json.Str(err, "message", "出错了");
                            if (code == "ACCOUNT_SIGN_IN_REQUIRED") list.Add(new ConnEvent(ConnKind.AuthError, "DeepSeek 账号没登录：请在 DeepSeek Harness 桌面版里登录 DeepSeek 账号后再发。"));
                            else if (code == "MISSING_CREDENTIAL" || code.Contains("AUTH")) list.Add(new ConnEvent(ConnKind.AuthError, "DeepSeek Harness 的 headless 模式没有可用的 API key：" + msg));
                            else list.Add(new ConnEvent(ConnKind.Error, msg));
                        }
                        else if (kind == "cancelled" || kind == "aborted" || kind == "interrupted") list.Add(new ConnEvent(ConnKind.Cancelled));
                        // completed: the reply ("final") still follows; Done comes when the dsh process exits.
                    }
                    break;
                case "tool":
                case "tool_call":
                case "tool_start":
                    list.Add(new ConnEvent(ConnKind.Working, Json.Str(m, "name", Json.Str(m, "tool", "tool")))); break;
                case "delta":
                case "text_delta":
                case "message_delta":
                    var d = Json.Str(m, "text", Json.Str(m, "delta", ""));
                    if (d.Length > 0) list.Add(new ConnEvent(ConnKind.TextDelta, d));
                    break;
                case "message":
                case "final":
                    var t = Json.Str(m, "text", "");
                    if (t.Length > 0) list.Add(new ConnEvent(ConnKind.Text, t));
                    break;
            }
            return list;
        }
    }

    /// <summary>ACP (Agent Client Protocol) session/update notifications.</summary>
    public static class AcpUpdates
    {
        public static List<ConnEvent> Parse(Dictionary<string, object> update)
        {
            var list = new List<ConnEvent>();
            switch (Json.Str(update, "sessionUpdate", ""))
            {
                case "agent_message_chunk":
                    var content = Json.Obj(update, "content");
                    if (Json.Str(content, "type", "") == "text") list.Add(new ConnEvent(ConnKind.TextDelta, Json.Str(content, "text", ""), Json.Str(update, "messageId", null)));
                    break;
                case "agent_thought_chunk": list.Add(new ConnEvent(ConnKind.Thinking)); break;
                case "tool_call":
                    list.Add(new ConnEvent(ConnKind.Working, Json.Str(update, "title", Json.Str(update, "kind", "tool")))); break;
                case "tool_call_update":
                    var st = Json.Str(update, "status", "");
                    if (st == "in_progress" || st == "pending") list.Add(new ConnEvent(ConnKind.Working, Json.Str(update, "title", null)));
                    break;
                case "current_model_update":
                    var mid = Json.Str(update, "currentModelId", Json.Str(update, "modelId", null));
                    if (mid != null) list.Add(new ConnEvent(ConnKind.Model, mid));
                    break;
            }
            return list;
        }

        public static ConnEvent FromStopReason(string reason)
        {
            switch (reason)
            {
                case "cancelled": return new ConnEvent(ConnKind.Cancelled);
                case "refusal": return new ConnEvent(ConnKind.Error, "Agent 拒绝了这个请求");
                default: return new ConnEvent(ConnKind.Done);   // end_turn, max_tokens, max_turn_requests
            }
        }

        /// <summary>Picks the option ids for allow-once / reject-once from a session/request_permission request.</summary>
        public static void PermissionOptions(Dictionary<string, object> prms, out string allowId, out string rejectId)
        {
            allowId = null; rejectId = null;
            var opts = Json.Arr(prms, "options");
            if (opts == null) return;
            var items = opts.Cast<object>().Select(o => o as Dictionary<string, object>).Where(d => d != null).ToList();
            Func<string, string> idOf = k => items.Where(d => Json.Str(d, "kind", "") == k).Select(d => Json.Str(d, "optionId", null)).FirstOrDefault();
            // Only one-time choices: the chat never grants a standing permission on the user's behalf.
            allowId = idOf("allow_once");
            rejectId = idOf("reject_once") ?? idOf("reject_always");
        }
    }

    // ---------------------------------------------------------------- local history

    public class ChatEntry
    {
        public string Kind { get; set; }        // user / agent / note / error
        public string Target { get; set; }      // chat target id
        public string Text { get; set; }
        public string State { get; set; }       // for user entries: sent / running / waiting / done / error / cancelled
        public DateTime Time { get; set; }
        public string TurnId { get; set; }
    }

    public class ChatSessionRef
    {
        public string SessionId { get; set; }
        public string WorkDir { get; set; }
        public DateTime Updated { get; set; }
    }

    public class ChatLog
    {
        public int Version { get; set; }
        public List<ChatEntry> Entries { get; set; }
        public Dictionary<string, ChatSessionRef> Sessions { get; set; }
        public ChatLog() { Version = 1; Entries = new List<ChatEntry>(); Sessions = new Dictionary<string, ChatSessionRef>(); }
    }

    /// <summary>
    /// Conversation log kept ONLY in %APPDATA%\AgentDesktopPet\chat\history.json (when enabled), capped at
    /// MaxEntries; "清除记录" deletes the file. Never written to pet.log or the event pipe.
    /// </summary>
    public class ChatStore
    {
        public const int MaxEntries = 400;
        public readonly string Path;
        public ChatLog Log { get; private set; }

        public ChatStore(string path) { Path = path; Log = new ChatLog(); }

        public static string DefaultPath()
        {
            return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AgentDesktopPet", "chat", "history.json");
        }

        public void Load()
        {
            try
            {
                if (!File.Exists(Path)) { Log = new ChatLog(); return; }
                var l = Json.CreateSerializer().Deserialize<ChatLog>(File.ReadAllText(Path, Encoding.UTF8));
                Log = l ?? new ChatLog();
                if (Log.Entries == null) Log.Entries = new List<ChatEntry>();
                if (Log.Sessions == null) Log.Sessions = new Dictionary<string, ChatSessionRef>();
                // JavaScriptSerializer hands dates back in UTC: show them in local time again.
                foreach (var en in Log.Entries) if (en != null) en.Time = ToLocal(en.Time);
                foreach (var s in Log.Sessions.Values) if (s != null) s.Updated = ToLocal(s.Updated);
            }
            catch (Exception) { Log = new ChatLog(); }
        }

        internal static DateTime ToLocal(DateTime t)
        {
            return t.Kind == DateTimeKind.Utc ? t.ToLocalTime() : t;
        }

        public void Save()
        {
            if (Log.Entries.Count > MaxEntries) Log.Entries.RemoveRange(0, Log.Entries.Count - MaxEntries);
            HookConfig.WriteAtomic(Path, Json.CreateSerializer().Serialize(Log));
        }

        /// <summary>Forgets everything: the file is deleted and all sessions start fresh.</summary>
        public void Clear()
        {
            Log = new ChatLog();
            try { if (File.Exists(Path)) File.Delete(Path); } catch (Exception) { }
        }
    }

    /// <summary>Codex app-server helpers: recover when the configured model is not available to the account.</summary>
    public static class CodexModels
    {
        public static bool IsModelUnsupported(string msg)
        {
            return msg != null && msg.IndexOf("model", StringComparison.OrdinalIgnoreCase) >= 0
                && msg.IndexOf("not supported", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>Picks the model to fall back to from a model/list reply: the default one, else the first visible one.</summary>
        public static string PickDefault(Dictionary<string, object> listReply)
        {
            object data;
            if (listReply == null || !listReply.TryGetValue("data", out data)) return null;
            var items = data as object[] ?? (data as System.Collections.ArrayList != null ? ((System.Collections.ArrayList)data).ToArray() : null);
            if (items == null) return null;
            string first = null;
            foreach (var o in items)
            {
                var m = o as Dictionary<string, object>;
                if (m == null || Json.Bool(m, "hidden", false)) continue;
                var id = Json.Str(m, "model", null) ?? Json.Str(m, "id", null);
                if (id == null) continue;
                if (Json.Bool(m, "isDefault", false)) return id;
                if (first == null) first = id;
            }
            return first;
        }
    }

    /// <summary>Turns an agent reply into what fits a speech bubble over the character's head.</summary>
    public static class SpeechText
    {
        public const string CodeNote = "（代码在对话框里）";

        /// <summary>Plain text for the bubble: code blocks replaced by a note, markdown marks dropped, blank lines squeezed.</summary>
        public static string Clean(string reply)
        {
            if (string.IsNullOrEmpty(reply)) return "";
            var sb = new StringBuilder();
            bool inCode = false, notedThisBlock = false;
            foreach (var raw in reply.Replace("\r\n", "\n").Split('\n'))
            {
                var line = raw.TrimEnd();
                if (line.TrimStart().StartsWith("```"))
                {
                    inCode = !inCode;
                    if (inCode && !notedThisBlock) { sb.Append(CodeNote).Append('\n'); notedThisBlock = true; }
                    if (!inCode) notedThisBlock = false;
                    continue;
                }
                if (inCode) continue;
                var t = line.TrimStart();
                while (t.StartsWith("#")) t = t.Substring(1);
                if (t.StartsWith("> ")) t = t.Substring(2);
                t = t.Replace("**", "").Replace("__", "").Replace("`", "");
                if (t.StartsWith("- ") || t.StartsWith("* ")) t = "· " + t.Substring(2);
                sb.Append(t.Trim()).Append('\n');
            }
            var s = sb.ToString();
            while (s.Contains("\n\n\n")) s = s.Replace("\n\n\n", "\n\n");
            return s.Trim();
        }

        /// <summary>How long a finished reply stays over her head: longer replies stay longer, within limits.</summary>
        public static int StayMs(string shown)
        {
            int n = string.IsNullOrEmpty(shown) ? 0 : shown.Length;
            return Math.Max(6000, Math.Min(25000, 4000 + n * 80));
        }
    }
}

namespace AgentPet.Core
{
    /// <summary>
    /// DeepSeek Harness's shipped headless profile only knows the API-key route (deepseek-official) and has its
    /// credentials / authorization / account plugins disabled. The desktop app signs in with the DeepSeek account
    /// instead. The chat passes headless an extra --patch overlay (our own file; the user's profiles stay untouched)
    /// that turns those plugins on and uses the same provider and model as the desktop profile. No key is read or
    /// stored by us: DSH's own credentials service supplies the sign-in.
    /// </summary>
    public static class DshAccount
    {
        public const string DefaultProvider = "deepseek-account", DefaultModel = "deepseek-flash";

        /// <summary>provider / model of the desktop profile's agent-default-model entry (its cordis.patch.yml), or the defaults.</summary>
        public static void DesktopModel(string desktopPatchYml, out string provider, out string model)
        {
            provider = DefaultProvider; model = DefaultModel;
            if (string.IsNullOrEmpty(desktopPatchYml)) return;
            bool inEntry = false;
            foreach (var raw in desktopPatchYml.Replace("\r", "").Split('\n'))
            {
                var line = raw.TrimEnd();
                var t = line.Trim();
                if (t.StartsWith("- id:")) { inEntry = t.Substring(5).Trim().Trim('"', '\'') == "agent-default-model"; continue; }
                if (!inEntry) continue;
                if (t.StartsWith("provider:")) provider = Clean(t.Substring(9), provider);
                else if (t.StartsWith("model:")) model = Clean(t.Substring(6), model);
            }
        }

        private static string Clean(string v, string fallback)
        {
            v = v.Trim().Trim('"', '\'');
            // Only plain ids: nothing that YAML or the loader would evaluate.
            foreach (var ch in v) if (!(char.IsLetterOrDigit(ch) || ch == '-' || ch == '_' || ch == '.')) return fallback;
            return v.Length == 0 ? fallback : v;
        }

        public static string Patch(string provider, string model)
        {
            return "# Written by Agent 桌宠 for its chat dialog: headless DSH uses the desktop app's DeepSeek sign-in.\n" +
                   "- id: credentials\n  name: '@deepseek-ai/dsh-credentials-local'\n  disabled: false\n" +
                   "- id: authorization\n  name: '@deepseek-ai/dsh-authorization'\n  disabled: false\n" +
                   "- id: deepseek-account\n  name: '@deepseek-ai/dsh-deepseek-account-platform'\n  disabled: false\n  config:\n    desktopPlatform: win32\n" +
                   "- id: agent-default-model\n  name: '@deepseek-ai/dsh-agent-default-model'\n  config:\n    provider: " + Clean(provider, DefaultProvider) + "\n    model: " + Clean(model, DefaultModel) + "\n";
        }
    }
}

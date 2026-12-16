using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;

namespace AgentPet.Core
{
    /// <summary>
    /// Minimal MCP server logic (JSON-RPC 2.0, newline-delimited over stdio) exposing ONE tool, pet_react.
    /// It accepts only a whitelisted action id plus an optional conversation id. No shell, no files, no free text.
    /// </summary>
    public class McpPetServer
    {
        public const string ToolName = "pet_react";
        public const string ServerName = "agent-desktop-pet";
        public const string Version = "2.0.0";

        /// <summary>(action, conversationId) → true when the pet received it.</summary>
        private readonly Func<string, string, bool> _send;

        public McpPetServer(Func<string, string, bool> send) { _send = send; }

        public static Dictionary<string, object> ToolDefinition()
        {
            var actionProp = new Dictionary<string, object>
            {
                { "type", "string" },
                { "enum", PetReactions.All.Select(r => (object)r.Id).ToList() },
                { "description", string.Join("; ", PetReactions.All.Select(r => r.Id + " = " + r.Description).ToArray()) }
            };
            var convProp = new Dictionary<string, object>
            {
                { "type", "string" }, { "maxLength", 128 },
                { "description", "Optional: your current conversation id, if you know it. Never put message text here." }
            };
            return new Dictionary<string, object>
            {
                { "name", ToolName },
                { "title", "Desktop pet reaction" },
                { "description", "Make the user's desktop pet character briefly play one predefined reaction that fits the moment " +
                                 "of the current conversation (e.g. celebrate a fixed bug, wave when greeting). Purely cosmetic, " +
                                 "use sparingly (at most a few times per task); it cannot run commands or read anything." },
                { "inputSchema", new Dictionary<string, object>
                    {
                        { "type", "object" },
                        { "properties", new Dictionary<string, object> { { "action", actionProp }, { "conversation_id", convProp } } },
                        { "required", new List<object> { "action" } },
                        { "additionalProperties", false }
                    } },
                { "annotations", new Dictionary<string, object> { { "readOnlyHint", false }, { "destructiveHint", false }, { "idempotentHint", true }, { "openWorldHint", false } } }
            };
        }

        /// <summary>Handles one incoming line; returns the response line, or null for notifications / garbage.</summary>
        public string Handle(string line)
        {
            if (string.IsNullOrWhiteSpace(line) || line.Length > 65536) return null;
            Dictionary<string, object> msg;
            try { msg = Json.ParseObject(line); }
            catch (Exception) { return Error(null, -32700, "parse error"); }
            object id;
            bool hasId = msg.TryGetValue("id", out id) && id != null;
            var method = Json.Str(msg, "method", null);
            if (method == null || !hasId) return null;   // notifications (initialized, cancelled...) and responses
            var prms = Json.Obj(msg, "params");
            switch (method)
            {
                case "initialize":
                    var requested = Json.Str(prms, "protocolVersion", null);
                    return Result(id, new Dictionary<string, object>
                    {
                        { "protocolVersion", string.IsNullOrEmpty(requested) ? "2025-06-18" : requested },
                        { "capabilities", new Dictionary<string, object> { { "tools", new Dictionary<string, object> { { "listChanged", false } } } } },
                        { "serverInfo", new Dictionary<string, object> { { "name", ServerName }, { "version", Version } } },
                        { "instructions", "pet_react lets you show a short, predefined reaction on the user's desktop pet. Optional and cosmetic." }
                    });
                case "ping":
                    return Result(id, new Dictionary<string, object>());
                case "tools/list":
                    return Result(id, new Dictionary<string, object> { { "tools", new List<object> { ToolDefinition() } } });
                case "tools/call":
                    return Result(id, Call(prms));
                default:
                    return Error(id, -32601, "method not found");
            }
        }

        private Dictionary<string, object> Call(Dictionary<string, object> prms)
        {
            var name = Json.Str(prms, "name", null);
            if (name != ToolName) return ToolText("unknown tool", true);
            var args = Json.Obj(prms, "arguments") ?? new Dictionary<string, object>();
            var action = Json.Str(args, "action", null);
            if (!PetReactions.IsKnown(action))
                return ToolText("unknown action; allowed: " + string.Join(", ", PetReactions.All.Select(r => r.Id).ToArray()), true);
            if (args.Keys.Any(k => k != "action" && k != "conversation_id")) return ToolText("unexpected arguments", true);
            var conv = Json.Str(args, "conversation_id", null);
            if (conv != null && (conv.Length > 128 || conv.Any(c => !(char.IsLetterOrDigit(c) || c == '-' || c == '_')))) conv = null;
            bool delivered = false;
            try { delivered = _send(action, conv); } catch (Exception) { }
            // The pet may still drop it (rate limit, waiting / error state): that is by design and not the model's concern.
            return ToolText(delivered ? "ok" : "pet not running (ignored)", false);
        }

        internal static Dictionary<string, object> ToolText(string text, bool isError)
        {
            return new Dictionary<string, object>
            {
                { "content", new List<object> { new Dictionary<string, object> { { "type", "text" }, { "text", text } } } },
                { "isError", isError }
            };
        }

        internal static string Result(object id, object result)
        {
            return Json.CreateSerializer().Serialize(new Dictionary<string, object> { { "jsonrpc", "2.0" }, { "id", id }, { "result", result } });
        }

        internal static string Error(object id, int code, string message)
        {
            return Json.CreateSerializer().Serialize(new Dictionary<string, object>
            {
                { "jsonrpc", "2.0" }, { "id", id }, { "error", new Dictionary<string, object> { { "code", code }, { "message", message } } }
            });
        }
    }
}

namespace AgentPet.Core
{
    /// <summary>
    /// Claude Code `--permission-prompt-tool` for chats started from the pet's window: one MCP tool, "approve".
    /// Claude asks it before a tool that needs permission; the question goes to the chat window (local pipe) and
    /// the user's Allow / Deny comes back. Nothing is decided here and nothing is logged.
    /// </summary>
    public class McpApproveServer
    {
        public const string ToolName = "approve";
        /// <summary>(tool name, short description) → true = allow. Blocks until the user answers.</summary>
        private readonly Func<string, string, bool> _ask;

        public McpApproveServer(Func<string, string, bool> ask) { _ask = ask; }

        public string Handle(string line)
        {
            if (string.IsNullOrWhiteSpace(line) || line.Length > 4 * 1024 * 1024) return null;
            Dictionary<string, object> msg;
            try { msg = Json.ParseObject(line); }
            catch (Exception) { return McpPetServer.Error(null, -32700, "parse error"); }
            object id;
            if (!msg.TryGetValue("id", out id) || id == null) return null;
            var method = Json.Str(msg, "method", null);
            if (method == null) return null;
            var prms = Json.Obj(msg, "params");
            switch (method)
            {
                case "initialize":
                    return McpPetServer.Result(id, new Dictionary<string, object>
                    {
                        { "protocolVersion", Json.Str(prms, "protocolVersion", null) ?? "2025-06-18" },
                        { "capabilities", new Dictionary<string, object> { { "tools", new Dictionary<string, object>() } } },
                        { "serverInfo", new Dictionary<string, object> { { "name", "agentpet-approve" }, { "version", McpPetServer.Version } } }
                    });
                case "ping": return McpPetServer.Result(id, new Dictionary<string, object>());
                case "tools/list":
                    return McpPetServer.Result(id, new Dictionary<string, object> { { "tools", new List<object> { new Dictionary<string, object>
                    {
                        { "name", ToolName },
                        { "description", "Asks the user in the desktop pet chat window whether a tool may run." },
                        { "inputSchema", new Dictionary<string, object> { { "type", "object" }, { "properties", new Dictionary<string, object>
                            {
                                { "tool_name", new Dictionary<string, object> { { "type", "string" } } },
                                { "input", new Dictionary<string, object> { { "type", "object" } } },
                                { "tool_use_id", new Dictionary<string, object> { { "type", "string" } } }
                            } } } }
                    } } } });
                case "tools/call":
                    if (Json.Str(prms, "name", null) != ToolName) return McpPetServer.Result(id, McpPetServer.ToolText("unknown tool", true));
                    var args = Json.Obj(prms, "arguments") ?? new Dictionary<string, object>();
                    var tool = Json.Str(args, "tool_name", "tool");
                    var input = Json.Obj(args, "input") ?? new Dictionary<string, object>();
                    bool allow = false;
                    try { allow = _ask(tool, Describe(tool, input)); } catch (Exception) { allow = false; }
                    var decision = allow
                        ? new Dictionary<string, object> { { "behavior", "allow" }, { "updatedInput", input } }
                        : new Dictionary<string, object> { { "behavior", "deny" }, { "message", "用户在桌宠对话框里拒绝了这个操作" } };
                    return McpPetServer.Result(id, McpPetServer.ToolText(Json.CreateSerializer().Serialize(decision), false));
                default:
                    return McpPetServer.Error(id, -32601, "method not found");
            }
        }

        /// <summary>A one-line description for the user (shown only in their chat window).</summary>
        public static string Describe(string tool, Dictionary<string, object> input)
        {
            string detail = Json.Str(input, "command", null) ?? Json.Str(input, "file_path", null) ?? Json.Str(input, "path", null)
                         ?? Json.Str(input, "url", null) ?? Json.Str(input, "pattern", null);
            if (detail != null && detail.Length > 300) detail = detail.Substring(0, 300) + "…";
            return detail == null ? tool : tool + "：" + detail;
        }
    }
}

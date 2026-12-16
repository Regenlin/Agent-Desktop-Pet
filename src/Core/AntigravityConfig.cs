using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AgentPet.Core
{
    /// <summary>
    /// Edits Antigravity's GLOBAL config (~/.gemini/config): hooks.json and mcp_config.json.
    /// hooks.json maps a hook NAME to its events, so ours lives entirely under one key ("agent-desktop-pet");
    /// mcp_config.json gets one entry under mcpServers. Nothing else in either file is touched.
    /// </summary>
    public static class AntigravityConfig
    {
        public const string EntryName = "agent-desktop-pet";
        public const int HookTimeoutSeconds = 5;

        public static string ConfigDir()
        {
            var o = Environment.GetEnvironmentVariable("AGENTPET_GEMINI_CONFIG_DIR");
            if (!string.IsNullOrEmpty(o)) return o;
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "config");
        }

        public static string HooksPath(string dir) { return Path.Combine(dir, "hooks.json"); }
        public static string McpPath(string dir) { return Path.Combine(dir, "mcp_config.json"); }

        /// <summary>cmd.exe runs the command on Windows: backslashes, quoted only when needed.</summary>
        public static string Quote(string exe) { return exe.Contains(" ") ? "\"" + exe + "\"" : exe; }

        public static string InstallHooks(string existingText, string hookExe)
        {
            var root = HookConfig.ParseOrEmpty(existingText);
            var command = Quote(hookExe) + " hook --source antigravity";
            var entry = new Dictionary<string, object>();
            entry["enabled"] = true;
            foreach (var ev in AntigravityHooks.Events)
            {
                var handler = new Dictionary<string, object> { { "type", "command" }, { "command", command }, { "timeout", HookTimeoutSeconds } };
                if (ev == "PreToolUse" || ev == "PostToolUse")
                    entry[ev] = new List<object> { new Dictionary<string, object> { { "matcher", "*" }, { "hooks", new List<object> { handler } } } };
                else
                    entry[ev] = new List<object> { handler };
            }
            root[EntryName] = entry;
            return Serialize(root);
        }

        public static string UninstallHooks(string existingText)
        {
            var root = HookConfig.ParseOrEmpty(existingText);
            root.Remove(EntryName);
            return Serialize(root);
        }

        public static bool HooksInstalled(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            var e = Json.Obj(Json.ParseObject(text), EntryName);
            return e != null && Json.Str(e, "enabled", "True") != "False";
        }

        public static string InstallMcp(string existingText, string mcpExe)
        {
            var root = HookConfig.ParseOrEmpty(existingText);
            var servers = Json.Obj(root, "mcpServers");
            if (servers == null) { servers = new Dictionary<string, object>(); root["mcpServers"] = servers; }
            servers[EntryName] = new Dictionary<string, object>
            {
                { "command", mcpExe },
                { "args", new List<object> { "--source", "antigravity" } },
                { "enabledTools", new List<object> { McpPetServer.ToolName } }
            };
            return Serialize(root);
        }

        public static string UninstallMcp(string existingText)
        {
            var root = HookConfig.ParseOrEmpty(existingText);
            var servers = Json.Obj(root, "mcpServers");
            if (servers != null) servers.Remove(EntryName);
            return Serialize(root);
        }

        public static bool McpInstalled(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            var servers = Json.Obj(Json.ParseObject(text), "mcpServers");
            return servers != null && servers.ContainsKey(EntryName);
        }

        private static string Serialize(Dictionary<string, object> root)
        {
            return SettingsStore.PrettyJson(Json.CreateSerializer().Serialize(root)) + "\r\n";
        }
    }
}

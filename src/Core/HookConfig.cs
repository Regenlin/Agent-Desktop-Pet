using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace AgentPet.Core
{
    /// <summary>
    /// Adds/removes OUR command hooks in Claude Code settings.json or Codex hooks.json while keeping every other
    /// entry untouched. Our handlers are recognised by the marker in their command string.
    /// Both products use: { "hooks": { "Event": [ { "matcher": "...", "hooks": [ { "type": "command", ... } ] } ] } }
    /// </summary>
    public static class HookConfig
    {
        public const string Marker = "AgentPetHook.exe";

        public static Dictionary<string, object> ParseOrEmpty(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return new Dictionary<string, object>();
            return Json.ParseObject(text); // throws on invalid JSON: never overwrite a file we cannot read
        }

        /// <summary>Returns the new document text with our hooks installed for the given events.</summary>
        public static string Install(string existingText, IEnumerable<string> events, string command, bool claudeStyle)
        {
            var root = ParseOrEmpty(existingText);
            RemoveOurs(root);
            object hv;
            Dictionary<string, object> hooks;
            if (root.TryGetValue("hooks", out hv) && hv is Dictionary<string, object>) hooks = (Dictionary<string, object>)hv;
            else { hooks = new Dictionary<string, object>(); root["hooks"] = hooks; }

            foreach (var ev in events)
            {
                var handler = new Dictionary<string, object>();
                handler["type"] = "command";
                handler["command"] = command;
                int timeout; bool async;
                Options(ev, claudeStyle, out timeout, out async);
                handler["timeout"] = timeout;
                if (async) handler["async"] = true;   // fire-and-forget: never delay the agent
                if (!claudeStyle) handler["commandWindows"] = command;
                var group = new Dictionary<string, object>();
                // No "matcher": omitted means "all tools" in both products (Codex treats matchers as regex, so "*" is avoided).
                group["hooks"] = new List<object> { handler };

                object existing;
                List<object> list;
                if (hooks.TryGetValue(ev, out existing) && existing is IList) list = ((IList)existing).Cast<object>().ToList();
                else list = new List<object>();
                list.Add(group);
                hooks[ev] = list;
            }
            return SettingsStore.PrettyJson(Json.CreateSerializer().Serialize(root)) + "\r\n";
        }

        /// <summary>
        /// Timeout / async per event. Codex caps SessionEnd and Interrupt hooks at 3 s and runs SessionEnd
        /// synchronously (it warns about anything else), so those get exactly what Codex will run. Our hook
        /// finishes in well under a second either way.
        /// </summary>
        public static void Options(string ev, bool claudeStyle, out int timeoutSeconds, out bool async)
        {
            timeoutSeconds = 10; async = true;
            if (claudeStyle) return;
            if (ev == "SessionEnd" || ev == "Interrupt") timeoutSeconds = 3;
            if (ev == "SessionEnd") async = false;
        }

        /// <summary>Returns the document text with our hooks removed (other hooks stay).</summary>
        public static string Uninstall(string existingText)
        {
            var root = ParseOrEmpty(existingText);
            RemoveOurs(root);
            return SettingsStore.PrettyJson(Json.CreateSerializer().Serialize(root)) + "\r\n";
        }

        public static int CountOurs(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return 0;
            var root = Json.ParseObject(text);
            var hooks = Json.Obj(root, "hooks");
            if (hooks == null) return 0;
            int n = 0;
            foreach (var kv in hooks)
            {
                var groups = kv.Value as IList;
                if (groups == null) continue;
                foreach (var g in groups.Cast<object>())
                {
                    var hs = Json.Arr(g as Dictionary<string, object>, "hooks");
                    if (hs != null) n += hs.Cast<object>().Count(IsOurs);
                }
            }
            return n;
        }

        private static bool IsOurs(object handler)
        {
            var h = handler as Dictionary<string, object>;
            var cmd = Json.Str(h, "command", "");
            return cmd.IndexOf(Marker, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static void RemoveOurs(Dictionary<string, object> root)
        {
            object hv;
            if (!root.TryGetValue("hooks", out hv)) return;
            var hooks = hv as Dictionary<string, object>;
            if (hooks == null) return;
            foreach (var ev in hooks.Keys.ToList())
            {
                var groups = hooks[ev] as IList;
                if (groups == null) continue;
                var keptGroups = new List<object>();
                foreach (var go in groups.Cast<object>())
                {
                    var g = go as Dictionary<string, object>;
                    var hs = Json.Arr(g, "hooks");
                    if (g == null || hs == null) { keptGroups.Add(go); continue; }
                    var kept = hs.Cast<object>().Where(h => !IsOurs(h)).ToList();
                    if (kept.Count == hs.Count) { keptGroups.Add(go); continue; }
                    if (kept.Count > 0) { g["hooks"] = kept; keptGroups.Add(g); }
                }
                if (keptGroups.Count > 0) hooks[ev] = keptGroups;
                else hooks.Remove(ev);
            }
            if (hooks.Count == 0) root.Remove("hooks");
        }

        /// <summary>
        /// Claude Code status line (it carries the rate limits). Only set when there is none or it is already ours:
        /// a status line you configured yourself is never replaced. Returns the text unchanged in that case.
        /// </summary>
        public static string InstallStatusLine(string existingText, string command, out bool foreign)
        {
            var root = ParseOrEmpty(existingText);
            var cur = Json.Obj(root, "statusLine");
            foreign = cur != null && Json.Str(cur, "command", "").IndexOf(Marker, StringComparison.OrdinalIgnoreCase) < 0;
            if (foreign || (root.ContainsKey("statusLine") && cur == null)) { foreign = true; return existingText; }
            root["statusLine"] = new Dictionary<string, object> { { "type", "command" }, { "command", command }, { "padding", 0 } };
            return SettingsStore.PrettyJson(Json.CreateSerializer().Serialize(root)) + "\r\n";
        }

        public static string UninstallStatusLine(string existingText)
        {
            var root = ParseOrEmpty(existingText);
            if (!HasOurStatusLine(root)) return existingText;
            root.Remove("statusLine");
            return SettingsStore.PrettyJson(Json.CreateSerializer().Serialize(root)) + "\r\n";
        }

        public static bool HasOurStatusLine(Dictionary<string, object> root)
        {
            var cur = Json.Obj(root, "statusLine");
            return cur != null && Json.Str(cur, "command", "").IndexOf(Marker, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>Copies the file aside (timestamped) before we change it. Returns the backup path or null.</summary>
        public static string Backup(string path)
        {
            if (!File.Exists(path)) return null;
            var backup = path + ".agentpet-backup-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
            File.Copy(path, backup, false);
            return backup;
        }

        public static void WriteAtomic(string path, string text)
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = path + ".agentpet.tmp";
            File.WriteAllText(tmp, text, new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(tmp, path, null);
            else File.Move(tmp, path);
        }
    }
}

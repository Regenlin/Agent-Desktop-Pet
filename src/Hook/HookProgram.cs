using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using AgentPet.Core;

namespace AgentPet.Hook
{
    /// <summary>
    /// AgentPetHook.exe (no window): called by Claude Code / Codex hooks.
    ///   hook --source claude|codex      reads the hook JSON from stdin, forwards ONLY event name + session id.
    /// Always exits 0 and prints nothing, so it can never block or inject text into an agent.
    /// </summary>
    public static class HookMain
    {
        public static int Main(string[] args)
        {
            // A banter run of the pet itself (AutoTalkRunner): never report it as agent work.
            if (Environment.GetEnvironmentVariable("AGENTPET_AUTOTALK") == "1") return 0;
            try
            {
                if (args.Length > 0 && args[0] == "hook") RunHook(Arg(args, "--source"));
                else if (args.Length > 0 && args[0] == "send") SetupMain.Send(args, false);
                else if (args.Length > 0 && args[0] == "statusline") RunStatusLine();
            }
            catch (Exception) { /* never disturb the agent */ }
            return 0;
        }

        internal static string Arg(string[] args, string name)
        {
            for (int i = 0; i < args.Length - 1; i++) if (args[i] == name) return args[i + 1];
            return null;
        }

        private static void RunHook(string source)
        {
            if (source == "antigravity") { RunAntigravityHook(); return; }
            if (source != "claude" && source != "codex") return;
            // Capture who launched us before anything else: Codex starts hooks through a helper that exits at once.
            bool orphaned;
            int self = Process.GetCurrentProcess().Id;
            var chain = ProcessTree.Chain(self, 32, out orphaned);
            string input = ReadStdin(3000);
            if (string.IsNullOrEmpty(input) || input.Length > 4 * 1024 * 1024) return;
            Dictionary<string, object> j;
            try { j = Json.ParseObject(input); }
            catch (Exception) { return; }
            // Only these three fields are read; the rest of the payload (prompts, tool input...) is discarded.
            var hookName = Json.Str(j, "hook_event_name", null);
            var session = Json.Str(j, "session_id", "");
            var notif = Json.Str(j, "notification_type", null);
            // StopFailure says why the turn failed; only the rate-limit case is kept (as a flag, nothing else).
            bool rateLimited = source == "claude" && hookName == "StopFailure" && IsRateLimit(Json.Str(j, "error", null) ?? Json.Str(j, "error_type", null));
            input = null; j = null;
            if (rateLimited) { try { UsageFiles.MarkClaudeLimitReached(DateTime.UtcNow); } catch (Exception) { } }

            EventKind? kind = source == "claude" ? HookEventMapper.MapClaude(hookName, notif) : HookEventMapper.MapCodex(hookName);
            if (kind == null) return;
            var e = new AgentEvent
            {
                Source = source,
                Kind = kind.Value,
                RawName = hookName,
                Session = session,
                SenderPid = Process.GetCurrentProcess().Id,
                TimeUtc = Process.GetCurrentProcess().StartTime.ToUniversalTime() // ~ when the agent fired the hook
            };
            e.Chain = chain;
            e.Orphaned = orphaned;
            EventPipe.Send(e.ToWire(), 300);
        }

        /// <summary>
        /// Antigravity runs hooks synchronously through cmd and reads a JSON decision from stdout. We answer
        /// "{}" (= no opinion, normal flow) on every event, so a slow or absent pet never changes what it does.
        /// </summary>
        private static void RunAntigravityHook()
        {
            bool orphaned;
            int self = Process.GetCurrentProcess().Id;
            var chain = ProcessTree.Chain(self, 32, out orphaned);
            string input = ReadStdin(3000);
            try { var o = Console.OpenStandardOutput(); var b = Encoding.ASCII.GetBytes("{}"); o.Write(b, 0, b.Length); o.Flush(); }
            catch (Exception) { }
            if (string.IsNullOrEmpty(input) || input.Length > 16 * 1024 * 1024) return;
            AntigravityHooks.Fields f;
            try { f = AntigravityHooks.Extract(Json.ParseObject(input)); }
            catch (Exception) { return; }
            input = null;   // prompt, tool args/results, paths: dropped here
            var kind = AntigravityHooks.Map(f);
            if (kind == null) return;
            var e = new AgentEvent
            {
                Source = "antigravity",
                Kind = kind.Value,
                RawName = f.HookEventName,
                Session = f.SessionKey ?? "",
                Model = ModelNames.Sanitize(f.ModelName),
                SenderPid = self,
                TimeUtc = Process.GetCurrentProcess().StartTime.ToUniversalTime()
            };
            e.Chain = chain;
            e.Orphaned = orphaned;
            EventPipe.Send(e.ToWire(), 300);
        }

        internal static bool IsRateLimit(string error)
        {
            return error != null && (error == "rate_limit" || error == "rate_limit_error" || error == "usage_limit");
        }

        /// <summary>
        /// Claude Code status line command. Claude Code pipes its session JSON in; only rate_limits
        /// (used percentages and reset times) is kept, written for the pet, and a short "5h 34% · 7d 12%" is printed.
        /// </summary>
        private static void RunStatusLine()
        {
            string input = ReadStdin(2000);
            string text = "";
            try
            {
                if (!string.IsNullOrEmpty(input) && input.Length < 4 * 1024 * 1024)
                {
                    var now = DateTime.UtcNow;
                    var snap = ClaudeUsage.FromStatusLine(Json.ParseObject(input), now);
                    input = null;
                    if (snap != null)
                    {
                        UsageFiles.Write(UsageFiles.ClaudePath, snap);
                        text = ClaudeUsage.StatusText(snap, now);
                    }
                }
            }
            catch (Exception) { }
            try
            {
                var o = Console.OpenStandardOutput();
                var b = new UTF8Encoding(false).GetBytes(text + "\n");
                o.Write(b, 0, b.Length);
                o.Flush();
            }
            catch (Exception) { }
        }

        private static string ReadStdin(int timeoutMs)
        {
            string result = null;
            var t = new Thread(() =>
            {
                try
                {
                    using (var r = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false)))
                        result = r.ReadToEnd();
                }
                catch (IOException) { }
            }) { IsBackground = true };
            t.Start();
            return t.Join(timeoutMs) ? result : null;
        }
    }
}

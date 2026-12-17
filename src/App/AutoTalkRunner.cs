using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using AgentPet.Core;

namespace AgentPet.App
{
    /// <summary>
    /// One model call for idle banter, completely apart from any chat / agent work: a fresh one-shot CLI process
    /// (no session kept, no tools, an empty temporary working folder, the pet's hooks muted), the fixed prompt plus the
    /// minimal state JSON on stdin, the reply read back as text. Nothing of it is logged.
    /// </summary>
    internal static class AutoTalkRunner
    {
        public class Result
        {
            public string Raw;
            /// <summary>ok / timeout / auth / offline / error / notinstalled</summary>
            public string Kind;
            public string Detail;    // short, for the log (never the reply text)
        }

        /// <summary>Development only: run this exe instead of the real CLI (prints a reply on stdout).</summary>
        public const string FakeExeVar = "AGENTPET_TALK_EXE";

        public static Result Run(string provider, string model, TalkRequest req, int timeoutSec)
        {
            var dir = Path.Combine(Path.GetTempPath(), "agentpet-autotalk");
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);   // always empty: nothing to read in there
                Directory.CreateDirectory(dir);
            }
            catch (Exception) { }
            var prompt = AutoTalk.Prompt(req);
            string exe, args, outFile = null;
            var fake = Environment.GetEnvironmentVariable(FakeExeVar);
            if (!string.IsNullOrEmpty(fake))
            {
                exe = fake; args = provider;
            }
            else if (provider == "claude")
            {
                exe = new ClaudeConnector().Exe;
                if (exe == null) return new Result { Kind = "notinstalled", Detail = "claude cli not found" };
                // -p one-shot, JSON result; no built-in tools, no MCP servers, no session saved, no user settings
                // (so no user hooks / status line), no slash commands.
                args = "-p --output-format json --tools \"\" --strict-mcp-config --no-session-persistence --disable-slash-commands --setting-sources project,local"
                    + " --model " + Quote(string.IsNullOrEmpty(model) ? AutoTalk.DefaultModel("claude") : model);
            }
            else if (provider == "codex")
            {
                exe = new CodexConnector().Exe;
                if (exe == null) return new Result { Kind = "notinstalled", Detail = "codex.exe not found" };
                var schema = Path.Combine(dir, "schema.json");
                File.WriteAllText(schema, AutoTalk.Schema(req), new UTF8Encoding(false));
                outFile = Path.Combine(Path.GetTempPath(), "agentpet-autotalk-" + Guid.NewGuid().ToString("N") + ".txt");
                // Ephemeral (no session kept), user config / rules not loaded, read-only sandbox in the empty folder,
                // reply forced into the schema.
                args = "exec --ephemeral --skip-git-repo-check --ignore-user-config --ignore-rules -s read-only --color never"
                    + " -C " + Quote(dir) + " --output-schema " + Quote(schema) + " -o " + Quote(outFile)
                    + (string.IsNullOrEmpty(model) ? "" : " -m " + Quote(model)) + " -";
            }
            else return new Result { Kind = "error", Detail = "no provider" };

            var psi = new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = dir,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false), StandardErrorEncoding = new UTF8Encoding(false),
            };
            // Hooks / plugins of the agent would report this run as work: point them at a pipe nobody listens on.
            psi.EnvironmentVariables["AGENTPET_PIPE"] = "AgentDesktopPet.Muted.v1";
            psi.EnvironmentVariables["AGENTPET_AUTOTALK"] = "1";
            try
            {
                using (var p = Process.Start(psi))
                {
                    var w = new StreamWriter(p.StandardInput.BaseStream, new UTF8Encoding(false));
                    w.Write(prompt);
                    w.Close();
                    var stdout = p.StandardOutput.ReadToEndAsync();
                    var stderr = p.StandardError.ReadToEndAsync();
                    if (!p.WaitForExit(timeoutSec * 1000))
                    {
                        KillTree(p);
                        return new Result { Kind = "timeout", Detail = "no reply in " + timeoutSec + " s" };
                    }
                    string o = stdout.Result, e = stderr.Result;
                    if (outFile != null && File.Exists(outFile)) { try { o = File.ReadAllText(outFile, Encoding.UTF8); } catch (Exception) { } }
                    var kind = Classify(provider, p.ExitCode, o, e);
                    if (kind != "ok") return new Result { Kind = kind, Detail = "exit " + p.ExitCode };
                    return new Result { Kind = "ok", Raw = provider == "claude" && string.IsNullOrEmpty(fake) ? ClaudeResultText(o) : o };
                }
            }
            catch (Exception ex) { return new Result { Kind = "error", Detail = ex.GetType().Name }; }
            finally
            {
                if (outFile != null) { try { File.Delete(outFile); } catch (Exception) { } }
            }
        }

        /// <summary>Error class from the exit code and output; the text itself is not kept.</summary>
        public static string Classify(string provider, int exit, string stdout, string stderr)
        {
            var all = ((stdout ?? "") + "\n" + (stderr ?? "")).ToLowerInvariant();
            bool auth = all.Contains("not logged in") || all.Contains("please run /login") || all.Contains("login") && all.Contains("required")
                || all.Contains("401") || all.Contains("unauthorized") || all.Contains("authentication");
            bool limit = all.Contains("rate limit") || all.Contains("usage limit") || all.Contains("429") || all.Contains("quota");
            bool offline = all.Contains("could not resolve") || all.Contains("network") || all.Contains("econnrefused") || all.Contains("enotfound") || all.Contains("timed out");
            if (provider == "claude" && exit == 0)
            {
                try
                {
                    var j = Json.ParseObject(stdout.Substring(stdout.IndexOf('{')));
                    if (!Json.Bool(j, "is_error", false)) return "ok";
                }
                catch (Exception) { return "error"; }
            }
            else if (exit == 0) return "ok";
            if (auth) return "auth";
            if (limit) return "limit";
            if (offline) return "offline";
            return "error";
        }

        private static string ClaudeResultText(string stdout)
        {
            try { return Json.Str(Json.ParseObject(stdout.Substring(stdout.IndexOf('{'))), "result", null); }
            catch (Exception) { return null; }
        }

        private static string Quote(string s) { return "\"" + (s ?? "").Replace("\"", "\\\"") + "\""; }

        private static void KillTree(Process p)
        {
            try
            {
                if (p.HasExited) return;
                using (var k = Process.Start(new ProcessStartInfo("taskkill", "/T /F /PID " + p.Id) { UseShellExecute = false, CreateNoWindow = true })) k.WaitForExit(5000);
            }
            catch (Exception) { try { p.Kill(); } catch (Exception) { } }
        }
    }
}

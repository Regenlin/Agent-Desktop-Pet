using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using AgentPet.Core;

namespace AgentPet.Hook
{
    /// <summary>
    /// AgentPetSetup.exe (console):
    ///   install claude|codex|deepseek     back up the config, add our entries, keep everything else
    ///   uninstall claude|codex|deepseek   remove only our entries (backup first)
    ///   status                            show what is installed and whether the pet is listening
    ///   send --source X --event working [--session S] --target-pid N    simulated event (marked as simulated)
    /// </summary>
    public static class SetupMain
    {
        public const string DshPluginName = "agent-desktop-pet";

        public static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            if (args.Length == 0) { Usage(); return 1; }
            try
            {
                switch (args[0])
                {
                    case "install": return Install(args.Skip(1).ToArray(), true);
                    case "uninstall": return Install(args.Skip(1).ToArray(), false);
                    case "status": return Status();
                    case "send": return Send(args, true) ? 0 : 2;
                    default: Usage(); return 1;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("失败：" + ex.Message);
                return 3;
            }
        }

        private static void Usage()
        {
            Console.WriteLine("用法: AgentPetSetup install|uninstall claude|codex|deepseek|antigravity  |  status  |  send --source claude --event working --target-pid <pid> [--model M] [--action A]");
        }

        // ---------- paths ----------
        public static string Home { get { return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile); } }
        /// <summary>AGENTPET_HOME overrides where the hook/MCP programs are installed (tests only).</summary>
        public static string AgentPetDir { get { var o = Environment.GetEnvironmentVariable("AGENTPET_HOME"); return string.IsNullOrEmpty(o) ? Path.Combine(Home, ".agentpet") : o; } }
        public static string InstalledHookExe { get { return Path.Combine(AgentPetDir, "bin", "AgentPetHook.exe"); } }
        public static string InstalledMcpExe { get { return Path.Combine(AgentPetDir, "bin", "AgentPetMcp.exe"); } }

        public static string ClaudeSettingsPath()
        {
            var dir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
            if (string.IsNullOrEmpty(dir)) dir = Path.Combine(Home, ".claude");
            return Path.Combine(dir, "settings.json");
        }

        public static string CodexHooksPath()
        {
            var dir = Environment.GetEnvironmentVariable("CODEX_HOME");
            if (string.IsNullOrEmpty(dir)) dir = Path.Combine(Home, ".codex");
            return Path.Combine(dir, "hooks.json");
        }

        public static string DshProfileDir() { return Path.Combine(Home, ".dsh", "profiles", "desktop"); }

        /// <summary>Hook command: forward slashes and no quotes when possible, so bash, cmd and PowerShell all run it.</summary>
        public static string HookCommand(string source)
        {
            var exe = InstalledHookExe.Replace('\\', '/');
            if (exe.Contains(" ")) exe = "\"" + exe + "\"";
            return exe + " hook --source " + source;
        }

        // ---------- install / uninstall ----------
        private static int Install(string[] targets, bool install)
        {
            if (targets.Length == 0) { Usage(); return 1; }
            if (install) CopyHookExe();
            foreach (var t in targets)
            {
                switch (t)
                {
                    case "claude":
                        EditJson("Claude Code", ClaudeSettingsPath(), install, HookEventMapper.ClaudeHookEvents, HookCommand("claude"), true);
                        EditStatusLine(install);
                        break;
                    case "codex":
                        EditJson("Codex", CodexHooksPath(), install, HookEventMapper.CodexHookEvents, HookCommand("codex"), false);
                        if (install) Console.WriteLine("  ⚠ Codex 需要你审核信任：Codex 桌面应用 → 设置 → Hooks（或输入框旁的 Review hooks）→ 信任 AgentPetHook。审核前不会触发。");
                        break;
                    case "deepseek": if (install) InstallDsh(); else UninstallDsh(); break;
                    case "antigravity": EditAntigravity(install); break;
                    default: Console.WriteLine("未知目标: " + t); return 1;
                }
            }
            return 0;
        }

        private static void CopyHookExe()
        {
            CopyExe("AgentPetHook.exe", InstalledHookExe);
            // Antigravity keeps the MCP server running: an older copy still works, so this is only a warning.
            try { CopyExe("AgentPetMcp.exe", InstalledMcpExe); }
            catch (IOException ex) { if (!File.Exists(InstalledMcpExe)) throw; Console.WriteLine("  ⚠ AgentPetMcp.exe 正在被使用，没有更新（关掉 Antigravity 后再运行 install antigravity）：" + ex.Message); }
        }

        private static void CopyExe(string name, string InstalledHookExe)
        {
            var src = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, name);
            if (!File.Exists(src)) throw new FileNotFoundException("找不到 " + name + "（应与 AgentPetSetup.exe 在同一目录）", src);
            Directory.CreateDirectory(Path.GetDirectoryName(InstalledHookExe));
            if (File.Exists(InstalledHookExe) && File.ReadAllBytes(InstalledHookExe).SequenceEqual(File.ReadAllBytes(src)))
            {
                Console.WriteLine(name + " 已是最新 → " + InstalledHookExe);
                return;
            }
            // A hook may be running right now (the exe is short-lived); retry briefly.
            for (int attempt = 0; ; attempt++)
            {
                try { File.Copy(src, InstalledHookExe, true); break; }
                catch (IOException)
                {
                    if (attempt >= 20) throw;
                    System.Threading.Thread.Sleep(150);
                }
            }
            Console.WriteLine("已复制 " + name + " → " + InstalledHookExe);
        }

        private static void EditJson(string label, string path, bool install, string[] events, string command, bool claudeStyle)
        {
            string text = File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : "";
            string next = install ? HookConfig.Install(text, events, command, claudeStyle) : HookConfig.Uninstall(text);
            if (!install && !File.Exists(path)) { Console.WriteLine(label + "：没有配置文件，无需移除"); return; }
            var backup = HookConfig.Backup(path);
            HookConfig.WriteAtomic(path, next);
            Console.WriteLine(string.Format("{0}：{1} {2}（{3} 个桌宠 hook）", label, install ? "已写入" : "已移除", path, HookConfig.CountOurs(next)));
            Console.WriteLine(backup != null ? "  原文件备份：" + backup : "  原来没有这个文件（恢复方法：运行 uninstall，或直接删除该文件）");
        }

        /// <summary>Claude Code status line → rate limits (5-hour / weekly) for the pet. Never replaces your own status line.</summary>
        private static void EditStatusLine(bool install)
        {
            var path = ClaudeSettingsPath();
            if (!File.Exists(path) && !install) return;
            string text = File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : "";
            bool foreign = false;
            string next = install ? HookConfig.InstallStatusLine(text, StatusLineCommand(), out foreign) : HookConfig.UninstallStatusLine(text);
            if (foreign) { Console.WriteLine("  Claude Code 已有你自己的状态栏（statusLine），没有改动；桌宠读不到 Claude 的 5 小时/每周额度。"); return; }
            if (next == text) return;
            HookConfig.WriteAtomic(path, next);
            Console.WriteLine(install ? "  已设置 Claude Code 状态栏（显示并记录 5 小时 / 每周额度）" : "  已移除桌宠的 Claude Code 状态栏");
        }

        public static string StatusLineCommand()
        {
            var exe = InstalledHookExe.Replace('\\', '/');
            if (exe.Contains(" ")) exe = "\"" + exe + "\"";
            return exe + " statusline";
        }

        // ---------- Google Antigravity (global hooks.json + mcp_config.json) ----------
        private static void EditAntigravity(bool install)
        {
            var dir = AntigravityConfig.ConfigDir();
            var hooks = AntigravityConfig.HooksPath(dir);
            var mcp = AntigravityConfig.McpPath(dir);
            EditFile("Antigravity hooks", hooks, install,
                t => install ? AntigravityConfig.InstallHooks(t, InstalledHookExe) : AntigravityConfig.UninstallHooks(t));
            EditFile("Antigravity MCP（pet_react）", mcp, install,
                t => install ? AntigravityConfig.InstallMcp(t, InstalledMcpExe) : AntigravityConfig.UninstallMcp(t));
            if (install) Console.WriteLine("  ⚠ 需要重启 Antigravity 才会加载新的 hooks 和 MCP 工具。");
        }

        private static void EditFile(string label, string path, bool install, Func<string, string> edit)
        {
            if (!install && !File.Exists(path)) { Console.WriteLine(label + "：没有配置文件，无需移除"); return; }
            string text = File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : "";
            string next = edit(text);   // throws on unreadable JSON: the file is never overwritten then
            if (next == text) { Console.WriteLine(label + "：无需改动 " + path); return; }
            var backup = HookConfig.Backup(path);
            HookConfig.WriteAtomic(path, next);
            Console.WriteLine(label + "：" + (install ? "已写入 " : "已移除 ") + path);
            Console.WriteLine(backup != null ? "  原文件备份：" + backup : "  原来没有这个文件（恢复方法：运行 uninstall，或直接删除该文件）");
        }

        // ---------- DeepSeek Harness plugin ----------
        public static string FindDshCli()
        {
            foreach (var p in Process.GetProcessesByName("DeepSeek Harness"))
            {
                try
                {
                    var exe = p.MainModule.FileName;
                    var cli = Path.Combine(Path.GetDirectoryName(exe), "resources", "runtime", "cli", "bin", "dsh.cmd");
                    if (File.Exists(cli)) return cli;
                }
                catch (Exception) { }
                finally { p.Dispose(); }
            }
            foreach (var guess in new[] { @"D:\dafeiyu", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "DeepSeek Harness") })
            {
                var cli = Path.Combine(guess, "resources", "runtime", "cli", "bin", "dsh.cmd");
                if (File.Exists(cli)) return cli;
            }
            return null;
        }

        private static string PluginSourceDir()
        {
            var d = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            while (d != null)
            {
                var c = Path.Combine(d.FullName, "integrations", "dsh-plugin");
                if (File.Exists(Path.Combine(c, "package.json"))) return c;
                d = d.Parent;
            }
            throw new DirectoryNotFoundException("找不到 integrations\\dsh-plugin");
        }

        private static void InstallDsh()
        {
            var cli = FindDshCli();
            if (cli == null) throw new FileNotFoundException("找不到 DeepSeek Harness 自带的 dsh 命令");
            var profile = DshProfileDir();
            var pkg = Path.Combine(profile, "package.json");
            var backup = HookConfig.Backup(pkg);
            var target = Path.Combine(AgentPetDir, "dsh-plugin");
            CopyDir(PluginSourceDir(), target);
            Console.WriteLine("已复制 DSH 插件 → " + target);
            RunDsh(cli, "add link:" + target.Replace('\\', '/'));
            EnsureBundle(pkg, true);
            Console.WriteLine("DeepSeek Harness：已安装插件 " + DshPluginName + "，profile=desktop");
            if (backup != null) Console.WriteLine("  原 package.json 备份：" + backup);
            Console.WriteLine("  ⚠ 需要重启 DeepSeek Harness 才会加载插件。");
        }

        private static void UninstallDsh()
        {
            var cli = FindDshCli();
            var pkg = Path.Combine(DshProfileDir(), "package.json");
            var backup = HookConfig.Backup(pkg);
            EnsureBundle(pkg, false);
            if (cli != null) RunDsh(cli, "remove " + DshPluginName);
            Console.WriteLine("DeepSeek Harness：已移除插件（重启 DSH 后生效）" + (backup != null ? "；备份：" + backup : ""));
        }

        private static void RunDsh(string cli, string pnpmArgs)
        {
            var psi = new ProcessStartInfo("cmd.exe", "/d /c \"\"" + cli + "\" plugin --profile desktop " + pnpmArgs + "\"")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            using (var p = Process.Start(psi))
            {
                var outText = p.StandardOutput.ReadToEnd();
                var errText = p.StandardError.ReadToEnd();
                p.WaitForExit();
                if (p.ExitCode != 0) throw new Exception("dsh plugin " + pnpmArgs + " 失败：" + errText + outText);
            }
        }

        /// <summary>Adds/removes our package in dsh.profile.bundles, keeping all other bundles.</summary>
        public static string EditBundles(string packageJson, bool add)
        {
            var root = Json.ParseObject(packageJson);
            var dsh = Json.Obj(root, "dsh");
            if (dsh == null) { dsh = new Dictionary<string, object>(); root["dsh"] = dsh; }
            var prof = Json.Obj(dsh, "profile");
            if (prof == null) { prof = new Dictionary<string, object>(); dsh["profile"] = prof; }
            var list = (Json.Arr(prof, "bundles") ?? new List<object>()).Cast<object>().Select(o => Convert.ToString(o)).ToList();
            list.RemoveAll(s => s == DshPluginName);
            if (add) list.Add(DshPluginName);
            prof["bundles"] = list;
            if (!add)
            {
                var deps = Json.Obj(root, "dependencies");
                if (deps != null) deps.Remove(DshPluginName);
            }
            return SettingsStore.PrettyJson(Json.CreateSerializer().Serialize(root)) + "\n";
        }

        private static void EnsureBundle(string pkg, bool add)
        {
            if (!File.Exists(pkg)) return;
            var text = File.ReadAllText(pkg, Encoding.UTF8);
            var next = EditBundles(text, add);
            if (next != text) HookConfig.WriteAtomic(pkg, next);
        }

        private static void CopyDir(string src, string dst)
        {
            Directory.CreateDirectory(dst);
            foreach (var f in Directory.GetFiles(src, "*", SearchOption.AllDirectories))
            {
                var rel = f.Substring(src.Length).TrimStart('\\');
                var to = Path.Combine(dst, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(to));
                File.Copy(f, to, true);
            }
        }

        // ---------- status / simulated send ----------
        private static int Status()
        {
            Func<string, int> count = p => File.Exists(p) ? HookConfig.CountOurs(File.ReadAllText(p, Encoding.UTF8)) : 0;
            Console.WriteLine("hook 程序:        " + (File.Exists(InstalledHookExe) ? InstalledHookExe : "未安装"));
            Console.WriteLine("Claude Code hooks: " + count(ClaudeSettingsPath()) + " 个  (" + ClaudeSettingsPath() + ")");
            Console.WriteLine("Codex hooks:       " + count(CodexHooksPath()) + " 个  (" + CodexHooksPath() + ")");
            var pkg = Path.Combine(DshProfileDir(), "package.json");
            bool dsh = File.Exists(pkg) && File.ReadAllText(pkg).Contains("\"" + DshPluginName + "\"");
            Console.WriteLine("DSH 插件:          " + (dsh ? "已登记" : "未安装"));
            var agDir = AntigravityConfig.ConfigDir();
            Func<string, string> read = p => File.Exists(p) ? File.ReadAllText(p, Encoding.UTF8) : "";
            bool agHooks = false, agMcp = false;
            try { agHooks = AntigravityConfig.HooksInstalled(read(AntigravityConfig.HooksPath(agDir))); } catch (Exception) { }
            try { agMcp = AntigravityConfig.McpInstalled(read(AntigravityConfig.McpPath(agDir))); } catch (Exception) { }
            Console.WriteLine("Antigravity hooks: " + (agHooks ? "已安装" : "未安装") + "  (" + AntigravityConfig.HooksPath(agDir) + ")");
            Console.WriteLine("Antigravity MCP:   " + (agMcp ? "已安装" : "未安装") + "  (" + AntigravityConfig.McpPath(agDir) + ")");
            Console.WriteLine("桌宠事件管道:      " + (EventPipe.Send("", 300) ? "在监听" : "桌宠未运行"));
            return 0;
        }

        /// <summary>Simulated event, explicitly flagged; must name the instance PID it targets.</summary>
        public static bool Send(string[] args, bool verbose)
        {
            var source = HookMain.Arg(args, "--source");
            EventKind kind;
            if (!AgentEvent.Sources.Contains(source) || !AgentEvent.TryParseKind(HookMain.Arg(args, "--event") ?? "", out kind))
            {
                if (verbose) Console.WriteLine("需要 --source claude|codex|deepseek|gemini|antigravity 和 --event session_start|thinking|working|waiting|done|error|idle|session_end|react [--model M] [--action A]");
                return false;
            }
            int target;
            int.TryParse(HookMain.Arg(args, "--target-pid") ?? "0", out target);
            var e = new AgentEvent
            {
                Source = source, Kind = kind, RawName = "simulated", Session = HookMain.Arg(args, "--session") ?? "sim",
                SenderPid = Process.GetCurrentProcess().Id, Simulated = true, TargetPid = target, TimeUtc = DateTime.UtcNow,
                Model = ModelNames.Sanitize(HookMain.Arg(args, "--model")), Action = HookMain.Arg(args, "--action")
            };
            if (kind == EventKind.React && !PetReactions.IsKnown(e.Action))
            {
                if (verbose) Console.WriteLine("--action 只能是: " + string.Join(", ", PetReactions.All.Select(r => r.Id).ToArray()));
                return false;
            }
            bool ok = EventPipe.Send(e.ToWire(), 500);
            if (verbose) Console.WriteLine(ok ? "已发送模拟事件" : "桌宠未运行");
            return ok;
        }
    }
}

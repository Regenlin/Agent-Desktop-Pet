using System;
using System.Collections.Generic;
using System.Linq;

namespace AgentPet.Core
{
    public class ProcessInfo
    {
        public int Pid;
        public int ParentPid;
        public string Name;         // e.g. "Claude.exe"
        public string ExePath;      // may be null when access is denied
        public string CommandLine;  // may be null; never stored or logged
        public DateTime StartTime;

        public ProcessInfo() { }
        public ProcessInfo(int pid, int ppid, string name, string path, string cmd, DateTime start)
        {
            Pid = pid; ParentPid = ppid; Name = name; ExePath = path; CommandLine = cmd; StartTime = start;
        }
    }

    /// <summary>One configurable rule recognising the MAIN process of an agent product.</summary>
    public class AgentRule
    {
        public string RuleId { get; set; }
        public string AgentType { get; set; }        // claude / codex / deepseek / gemini
        public string DisplayName { get; set; }
        public bool Enabled { get; set; }
        public List<string> ExeNames { get; set; }    // case-insensitive, with .exe
        public List<string> PathContains { get; set; } // any-of, case-insensitive; empty = any path
        public List<string> ExcludeArgs { get; set; }  // helper markers, e.g. "--type="
        public string Note { get; set; }

        public AgentRule()
        {
            ExeNames = new List<string>();
            PathContains = new List<string>();
            ExcludeArgs = new List<string>();
            Enabled = true;
        }

        /// <summary>Identity match: exe name + install path. Ignores helper arguments.</summary>
        public bool MatchesBinary(ProcessInfo p)
        {
            if (p == null || p.Name == null) return false;
            bool nameOk = false;
            foreach (var n in ExeNames)
                if (string.Equals(n, p.Name, StringComparison.OrdinalIgnoreCase)) { nameOk = true; break; }
            if (!nameOk) return false;
            if (PathContains == null || PathContains.Count == 0) return true;
            if (string.IsNullOrEmpty(p.ExePath)) return false;
            foreach (var frag in PathContains)
                if (p.ExePath.IndexOf(frag, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        public bool IsHelperByArgs(ProcessInfo p)
        {
            if (p.CommandLine == null || ExcludeArgs == null) return false;
            foreach (var a in ExcludeArgs)
                if (!string.IsNullOrEmpty(a) && p.CommandLine.IndexOf(a, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }
    }

    public class AgentInstance
    {
        public string AgentType;
        public string RuleId;
        public int Pid;
        public DateTime StartTime;
        public bool Simulated;

        /// <summary>PID + start time, so a recycled PID is never treated as the same instance.</summary>
        public string Key
        {
            get
            {
                if (Simulated) return "sim:" + AgentType + ":" + Pid;
                return AgentType + ":" + Pid + ":" + StartTime.ToUniversalTime().Ticks;
            }
        }
    }

    public static class DefaultRules
    {
        /// <summary>Rules verified on this machine on 2026-12-13 (see docs/agent-capabilities.md).</summary>
        public static List<AgentRule> Create()
        {
            var helpers = new List<string> { "--type=" };
            return new List<AgentRule>
            {
                new AgentRule {
                    RuleId = "claude-desktop", AgentType = "claude", DisplayName = "Claude Code（Claude 桌面应用）",
                    ExeNames = new List<string> { "claude.exe" },
                    PathContains = new List<string> { "\\WindowsApps\\Claude_", "\\AnthropicClaude\\" },
                    ExcludeArgs = new List<string>(helpers), Enabled = true,
                    Note = "Electron 主进程；Code 标签内嵌的 claude-code CLI 是其子进程，会被归并" },
                new AgentRule {
                    RuleId = "claude-cli", AgentType = "claude", DisplayName = "Claude Code CLI（终端独立运行）",
                    ExeNames = new List<string> { "claude.exe" },
                    PathContains = new List<string>(),
                    ExcludeArgs = new List<string>(helpers), Enabled = false,
                    Note = "默认关闭：本机未发现独立终端 CLI，待验证" },
                new AgentRule {
                    RuleId = "codex-desktop", AgentType = "codex", DisplayName = "GPT Codex 桌面应用",
                    ExeNames = new List<string> { "ChatGPT.exe" },
                    PathContains = new List<string> { "\\OpenAI.Codex_" },
                    ExcludeArgs = new List<string>(helpers), Enabled = true,
                    Note = "MSIX 包 OpenAI.Codex，主程序名为 ChatGPT.exe；codex.exe app-server 是子进程" },
                new AgentRule {
                    RuleId = "codex-cli", AgentType = "codex", DisplayName = "Codex CLI（终端独立运行）",
                    ExeNames = new List<string> { "codex.exe" },
                    PathContains = new List<string>(),
                    ExcludeArgs = new List<string>(helpers), Enabled = false,
                    Note = "默认关闭：本机未安装独立 Codex CLI，待验证" },
                new AgentRule {
                    RuleId = "deepseek-desktop", AgentType = "deepseek", DisplayName = "DeepSeek Harness 桌面应用",
                    ExeNames = new List<string> { "DeepSeek Harness.exe" },
                    PathContains = new List<string>(),
                    ExcludeArgs = new List<string>(helpers), Enabled = true,
                    Note = "Electron；host/runner/插件子进程同名且无 --type，靠父进程链归并" },
                new AgentRule {
                    RuleId = "gemini-desktop", AgentType = "gemini", DisplayName = "Gemini Windows 桌面应用",
                    ExeNames = new List<string> { "Gemini.exe" },
                    PathContains = new List<string> { "\\Google\\Gemini\\" },
                    ExcludeArgs = new List<string>(helpers), Enabled = true,
                    Note = "GeminiAppLauncher.exe 不计为实例" },
                new AgentRule {
                    RuleId = "antigravity-app", AgentType = "antigravity", DisplayName = "Google Antigravity 桌面应用",
                    ExeNames = new List<string> { "Antigravity.exe", "Antigravity IDE.exe" },
                    PathContains = new List<string> { "\\Programs\\antigravity", "\\Antigravity" },
                    ExcludeArgs = new List<string>(helpers), Enabled = true,
                    Note = "与 Gemini 桌面端分别识别，但共用 Gemini 角色；language_server.exe 等是子进程" },
            };
        }
    }

    /// <summary>Pure logic: picks verified main processes out of a process snapshot.</summary>
    public static class ProcessMatcher
    {
        public static List<AgentInstance> FindMainInstances(IList<ProcessInfo> snapshot, IList<AgentRule> rules)
        {
            var result = new List<AgentInstance>();
            if (snapshot == null || rules == null) return result;
            var enabled = rules.Where(r => r != null && r.Enabled).ToList();
            var byPid = new Dictionary<int, ProcessInfo>();
            foreach (var p in snapshot) byPid[p.Pid] = p;
            var seen = new HashSet<int>();

            foreach (var p in snapshot)
            {
                foreach (var rule in enabled)
                {
                    if (!rule.MatchesBinary(p)) continue;
                    if (rule.IsHelperByArgs(p)) break;
                    if (HasAncestorOfSameAgent(p, byPid, enabled, rule.AgentType)) break;
                    if (seen.Add(p.Pid))
                    {
                        result.Add(new AgentInstance { AgentType = rule.AgentType, RuleId = rule.RuleId, Pid = p.Pid, StartTime = p.StartTime });
                    }
                    break;
                }
            }
            result.Sort((a, b) =>
            {
                int c = string.CompareOrdinal(a.AgentType, b.AgentType);
                return c != 0 ? c : a.StartTime.CompareTo(b.StartTime);
            });
            return result;
        }

        /// <summary>
        /// Walks the parent chain. A parent only counts if it started no later than the child
        /// (guards against a recycled parent PID).
        /// </summary>
        public static bool HasAncestorOfSameAgent(ProcessInfo p, Dictionary<int, ProcessInfo> byPid, IList<AgentRule> rules, string agentType)
        {
            var visited = new HashSet<int> { p.Pid };
            var cur = p;
            for (int depth = 0; depth < 64; depth++)
            {
                ProcessInfo parent;
                if (cur.ParentPid <= 0 || !byPid.TryGetValue(cur.ParentPid, out parent)) return false;
                if (!visited.Add(parent.Pid)) return false;
                if (parent.StartTime > cur.StartTime) return false;
                foreach (var r in rules)
                    if (r.AgentType == agentType && r.MatchesBinary(parent)) return true;
                cur = parent;
            }
            return false;
        }

        public static HashSet<string> ExeNamesOf(IEnumerable<AgentRule> rules)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in rules) if (r.Enabled) foreach (var n in r.ExeNames) set.Add(n);
            return set;
        }
    }

    public class InstanceDiff
    {
        public List<AgentInstance> Appeared = new List<AgentInstance>();
        public List<AgentInstance> Exited = new List<AgentInstance>();
        public bool IsEmpty { get { return Appeared.Count == 0 && Exited.Count == 0; } }
    }

    /// <summary>Tracks live instances between scans and reports what appeared / exited.</summary>
    public class InstanceTracker
    {
        private readonly Dictionary<string, AgentInstance> _live = new Dictionary<string, AgentInstance>();

        public IEnumerable<AgentInstance> Live { get { return _live.Values; } }

        public InstanceDiff Update(IEnumerable<AgentInstance> current)
        {
            var diff = new InstanceDiff();
            var now = new Dictionary<string, AgentInstance>();
            foreach (var i in current) now[i.Key] = i;
            foreach (var kv in now)
                if (!_live.ContainsKey(kv.Key)) diff.Appeared.Add(kv.Value);
            foreach (var kv in _live)
                if (!now.ContainsKey(kv.Key)) diff.Exited.Add(kv.Value);
            foreach (var e in diff.Exited) _live.Remove(e.Key);
            foreach (var a in diff.Appeared) _live[a.Key] = a;
            return diff;
        }
    }
}

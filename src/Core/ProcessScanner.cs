using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Management;
using System.Text;

namespace AgentPet.Core
{
    /// <summary>
    /// Reads process snapshots. Only processes whose image name is in the configured list are queried
    /// in detail (WMI), so unrelated programs are neither inspected nor recorded.
    /// </summary>
    public class ProcessScanner
    {
        private string _lastSignature;
        private List<ProcessInfo> _lastSnapshot = new List<ProcessInfo>();
        private DateTime _lastFull = DateTime.MinValue;
        public TimeSpan ForceRefreshEvery = TimeSpan.FromSeconds(30);

        /// <summary>Cheap pre-check with Process.GetProcesses(); WMI only runs when candidate PIDs change.</summary>
        public List<ProcessInfo> Scan(ICollection<string> exeNames, out bool changed)
        {
            var sig = CandidateSignature(exeNames);
            bool force = DateTime.UtcNow - _lastFull > ForceRefreshEvery;
            if (!force && sig == _lastSignature)
            {
                changed = false;
                return _lastSnapshot;
            }
            _lastSnapshot = QueryWmi(exeNames);
            _lastSignature = sig;
            _lastFull = DateTime.UtcNow;
            changed = true;
            return _lastSnapshot;
        }

        public static string CandidateSignature(ICollection<string> exeNames)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var n in exeNames) names.Add(StripExe(n));
            var pids = new List<int>();
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    if (names.Contains(p.ProcessName)) pids.Add(p.Id);
                }
                catch (InvalidOperationException) { }
                finally { p.Dispose(); }
            }
            pids.Sort();
            return string.Join(",", pids);
        }

        private static string StripExe(string n)
        {
            return n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? n.Substring(0, n.Length - 4) : n;
        }

        public static List<ProcessInfo> QueryWmi(ICollection<string> exeNames)
        {
            var list = new List<ProcessInfo>();
            if (exeNames == null || exeNames.Count == 0) return list;
            var where = new StringBuilder();
            foreach (var n in exeNames)
            {
                if (where.Length > 0) where.Append(" OR ");
                where.Append("Name='").Append(n.Replace("\\", "\\\\").Replace("'", "\\'")).Append("'");
            }
            var q = "SELECT ProcessId, ParentProcessId, Name, ExecutablePath, CommandLine, CreationDate FROM Win32_Process WHERE " + where;
            using (var searcher = new ManagementObjectSearcher(q))
            using (var results = searcher.Get())
            {
                foreach (ManagementObject mo in results)
                {
                    using (mo)
                    {
                        var p = new ProcessInfo();
                        p.Pid = Convert.ToInt32(mo["ProcessId"]);
                        p.ParentPid = Convert.ToInt32(mo["ParentProcessId"]);
                        p.Name = mo["Name"] as string;
                        p.ExePath = mo["ExecutablePath"] as string;
                        p.CommandLine = mo["CommandLine"] as string;
                        var cd = mo["CreationDate"] as string;
                        p.StartTime = string.IsNullOrEmpty(cd) ? DateTime.MinValue : ManagementDateTimeConverter.ToDateTime(cd);
                        list.Add(p);
                    }
                }
            }
            return list;
        }
    }
}

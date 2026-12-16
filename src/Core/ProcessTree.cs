using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace AgentPet.Core
{
    /// <summary>Walks a live process's parent chain (Toolhelp snapshot + creation times).</summary>
    public static class ProcessTree
    {
        private const uint TH32CS_SNAPPROCESS = 0x00000002;
        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        private static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PROCESSENTRY32W
        {
            public uint dwSize, cntUsage, th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID, cntThreads, th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32FirstW(IntPtr snap, ref PROCESSENTRY32W e);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32NextW(IntPtr snap, ref PROCESSENTRY32W e);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll")] private static extern bool GetProcessTimes(IntPtr h, out long creation, out long exit, out long kernel, out long user);

        public static Dictionary<int, int> ParentMap()
        {
            var map = new Dictionary<int, int>();
            var snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
            if (snap == INVALID_HANDLE_VALUE || snap == IntPtr.Zero) return map;
            try
            {
                var e = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32W)) };
                if (!Process32FirstW(snap, ref e)) return map;
                do { map[(int)e.th32ProcessID] = (int)e.th32ParentProcessID; }
                while (Process32NextW(snap, ref e));
            }
            finally { CloseHandle(snap); }
            return map;
        }

        /// <summary>UTC ticks of the process creation time, or 0 if it cannot be read.</summary>
        public static long StartTicks(int pid)
        {
            var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return 0;
            try
            {
                long c, x, k, u;
                if (!GetProcessTimes(h, out c, out x, out k, out u) || c == 0) return 0;
                return DateTime.FromFileTimeUtc(c).Ticks;
            }
            finally { CloseHandle(h); }
        }

        /// <summary>
        /// The process itself followed by its ancestors. Stops when a parent started after its child
        /// (the recorded parent PID was recycled) or after maxDepth links.
        /// </summary>
        public static List<ProcRef> Chain(int pid, int maxDepth)
        {
            bool orphaned;
            return Chain(pid, maxDepth, out orphaned);
        }

        /// <summary>
        /// Same, and reports whether the chain ends because the recorded parent has already exited (the process
        /// was orphaned), as opposed to reaching a system process or the depth limit.
        /// </summary>
        public static List<ProcRef> Chain(int pid, int maxDepth, out bool orphaned)
        {
            orphaned = false;
            var parents = ParentMap();
            var chain = new List<ProcRef>();
            var seen = new HashSet<int>();
            int cur = pid;
            long curStart = StartTicks(cur);
            chain.Add(new ProcRef(cur, curStart));
            seen.Add(cur);
            for (int i = 0; i < maxDepth; i++)
            {
                int parent;
                if (!parents.TryGetValue(cur, out parent) || parent <= 4 || !seen.Add(parent)) break;
                if (!parents.ContainsKey(parent)) { orphaned = true; break; }   // parent already exited
                long ps = StartTicks(parent);
                if (ps != 0 && curStart != 0 && ps > curStart) break;
                chain.Add(new ProcRef(parent, ps));
                cur = parent;
                curStart = ps;
            }
            return chain;
        }
    }
}

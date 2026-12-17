using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using AgentPet.Core;

namespace AgentPet.App
{
    /// <summary>
    /// The pet's side of 任务托管: starts AgentPetTaskHost.exe when needed (outside the pet's job, so it survives
    /// the pet), connects over the named pipe and passes events on. Callbacks come on a background thread.
    /// </summary>
    internal class TaskHostClient : IDisposable
    {
        public class TurnSnapshot
        {
            public string Target, TurnId, Session, Model;
            public bool Finished;
            public List<ConnEvent> Events = new List<ConnEvent>();
        }

        private readonly string _key, _logDir;
        private readonly object _lock = new object();
        private NamedPipeClientStream _pipe;
        private StreamWriter _writer;
        private volatile bool _disposed;
        private List<TurnSnapshot> _pending;
        private ManualResetEvent _ready;

        public event Action<string, string, ConnEvent> Event;          // target, turnId, event
        public event Action<List<TurnSnapshot>> Snapshot;               // after (re)connecting: turns to hand back
        public event Action Disconnected;

        public static volatile int HostPid;
        public bool Connected { get { var p = _pipe; return p != null && p.IsConnected; } }

        public TaskHostClient(string key, string logDir) { _key = key; _logDir = logDir; }

        public static string HostExePath { get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, TaskWire.HostExe); } }
        public static bool Available { get { return File.Exists(HostExePath); } }

        /// <summary>Connected (starting the host if needed) within timeoutMs. Blocks; fine off the UI thread, short on it.</summary>
        public bool EnsureConnected(int timeoutMs)
        {
            if (_disposed || !Available) return false;
            lock (_lock)
            {
                if (Connected) return true;
                var until = Environment.TickCount + timeoutMs;
                if (TryConnect(300)) return Greet(until);
                if (!Launch()) return false;
                while (Environment.TickCount - until < 0)
                {
                    if (TryConnect(300)) return Greet(until);
                    Thread.Sleep(100);
                }
                Log.Error("task host: no connection");
                return false;
            }
        }

        private bool TryConnect(int ms)
        {
            var p = new NamedPipeClientStream(".", TaskWire.PipeName(_key), PipeDirection.InOut, PipeOptions.Asynchronous);
            try { p.Connect(ms); }
            catch (Exception) { p.Dispose(); return false; }
            _pipe = p;
            _writer = new StreamWriter(p, new UTF8Encoding(false)) { NewLine = "\n", AutoFlush = true };
            return true;
        }

        private bool Greet(int until)
        {
            _ready = new ManualResetEvent(false);
            _pending = new List<TurnSnapshot>();
            var pipe = _pipe;
            new Thread(() => ReadLoop(pipe)) { IsBackground = true, Name = "taskhost-reader" }.Start();
            Write(new Dictionary<string, object> { { "op", "hello" }, { "pid", Process.GetCurrentProcess().Id } });
            if (!_ready.WaitOne(Math.Max(500, until - Environment.TickCount))) { Log.Error("task host: no hello"); Close(); return false; }
            return true;
        }

        private void ReadLoop(NamedPipeClientStream pipe)
        {
            try
            {
                var r = new StreamReader(pipe, new UTF8Encoding(false));
                string line;
                while ((line = r.ReadLine()) != null)
                {
                    Dictionary<string, object> m;
                    try { m = Json.ParseObject(line); } catch (Exception) { continue; }
                    switch (Json.Str(m, "op", ""))
                    {
                        case "hello":
                            HostPid = (int)Json.Num(m, "hostPid", 0);
                            break;
                        case "turn":
                            var t = new TurnSnapshot
                            {
                                Target = Json.Str(m, "target", null), TurnId = Json.Str(m, "turnId", null),
                                Session = Json.Str(m, "session", null), Model = Json.Str(m, "model", null), Finished = Json.Bool(m, "finished", false)
                            };
                            var list = Json.Arr(m, "events");
                            if (list != null) foreach (var o in list) { var e = TaskWire.ToEvent(o as Dictionary<string, object>); if (e != null) t.Events.Add(e); }
                            if (t.Target != null && t.TurnId != null) _pending.Add(t);
                            break;
                        case "ready":
                            var snap = _pending;
                            _pending = new List<TurnSnapshot>();
                            Log.Info("task host connected pid=" + HostPid + ", " + snap.Count + " turn(s) handed back");
                            var sh = Snapshot;
                            if (sh != null) try { sh(snap); } catch (Exception ex) { Log.Error("task host snapshot: " + ex.Message); }
                            _ready.Set();
                            break;
                        case "event":
                            var ev = TaskWire.ToEvent(Json.Obj(m, "event"));
                            var h = Event;
                            if (ev != null && h != null) try { h(Json.Str(m, "target", null), Json.Str(m, "turnId", null), ev); } catch (Exception ex) { Log.Error("task host event: " + ex.Message); }
                            break;
                    }
                }
            }
            catch (Exception) { }
            bool mine;
            lock (_lock) mine = _pipe == pipe;
            if (!mine || _disposed) return;
            Close();
            Log.Info("task host disconnected");
            var d = Disconnected;
            if (d != null) try { d(); } catch (Exception) { }
        }

        public bool Write(Dictionary<string, object> msg)
        {
            var w = _writer;
            if (w == null) return false;
            try { lock (w) w.WriteLine(TaskWire.Line(msg)); return true; }
            catch (Exception) { return false; }
        }

        private void Close()
        {
            var p = _pipe;
            _pipe = null;
            _writer = null;
            if (p != null) try { p.Dispose(); } catch (Exception) { }
        }

        public void Dispose() { _disposed = true; Close(); }

        // ---------------- starting the host ----------------
        private bool Launch()
        {
            var exe = HostExePath;
            var args = "\"" + exe + "\" --key " + _key + " --log-dir \"" + _logDir + "\"";
            // Out of the pet's job object when allowed, so closing the pet (or whatever started it) doesn't take the host along.
            if (Create(args, CREATE_BREAKAWAY_FROM_JOB | CREATE_NO_WINDOW | DETACHED_PROCESS) || Create(args, CREATE_NO_WINDOW | DETACHED_PROCESS))
            {
                Log.Info("task host started");
                return true;
            }
            Log.Error("task host: start failed (" + Marshal.GetLastWin32Error() + ")");
            return false;
        }

        private const uint CREATE_BREAKAWAY_FROM_JOB = 0x01000000, CREATE_NO_WINDOW = 0x08000000, DETACHED_PROCESS = 0x00000008;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct STARTUPINFO
        {
            public int cb; public string lpReserved, lpDesktop, lpTitle;
            public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
            public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CreateProcess(string app, StringBuilder cmd, IntPtr pa, IntPtr ta, bool inherit, uint flags, IntPtr env, string dir, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);

        private static bool Create(string cmdLine, uint flags)
        {
            var si = new STARTUPINFO { cb = Marshal.SizeOf(typeof(STARTUPINFO)) };
            PROCESS_INFORMATION pi;
            if (!CreateProcess(null, new StringBuilder(cmdLine), IntPtr.Zero, IntPtr.Zero, false, flags, IntPtr.Zero, AppDomain.CurrentDomain.BaseDirectory, ref si, out pi)) return false;
            HostPid = pi.dwProcessId;
            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
            return true;
        }

        // ---------------- telling its processes apart (hooks, process scan) ----------------
        private static int[] _hostPids = new int[0];
        private static int _hostPidsAt;

        /// <summary>Pids of running task hosts (any pet's), refreshed every few seconds.</summary>
        public static bool IsHost(int pid)
        {
            if (pid <= 0) return false;
            if (pid == HostPid) return true;
            if (Environment.TickCount - _hostPidsAt > 5000 || Environment.TickCount - _hostPidsAt < 0)
            {
                try { _hostPids = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(TaskWire.HostExe)).Select(p => { var id = p.Id; p.Dispose(); return id; }).ToArray(); }
                catch (Exception) { }
                _hostPidsAt = Environment.TickCount;
            }
            return Array.IndexOf(_hostPids, pid) >= 0;
        }
    }

    /// <summary>
    /// What the dialog talks to: forwards a task to the host (so it survives the pet), or, when the host can't be
    /// reached, runs it here as before. Status checks and sign-in always use the local connector.
    /// </summary>
    internal class HostedConnector : AgentConnector
    {
        public readonly AgentConnector Local;
        private readonly TaskHostClient _host;
        private volatile bool _local;
        public string TurnId;

        public HostedConnector(AgentConnector local, TaskHostClient host) : base(local.Target)
        {
            Local = local;
            _host = host;
            local.Event += (c, e) => { if (_local) Raise(e); };
        }

        /// <summary>The current task runs in this pet (no host): closing the pet stops it.</summary>
        public bool RunningHere { get { return Busy && _local; } }

        public override ConnStatus Probe() { return Local.Probe(); }
        public override string[] LoginCommand() { return Local.LoginCommand(); }

        public override void Send(string text, string workDir)
        {
            if (TurnId == null) TurnId = Guid.NewGuid().ToString("N");
            if (_host != null && _host.EnsureConnected(5000))
            {
                _local = false;
                BeginTurn();
                if (_host.Write(new Dictionary<string, object>
                    { { "op", "send" }, { "target", Target.Id }, { "turnId", TurnId }, { "text", text }, { "dir", workDir }, { "session", SessionId } }))
                    return;
            }
            Log.Info("task for " + Target.Id + " runs inside the pet (task host not available)");
            _local = true;
            Local.SessionId = SessionId;
            if (string.IsNullOrEmpty(SessionId)) Local.ResetSession();
            BeginTurn();
            Local.Send(text, workDir);
        }

        public override void Answer(string permissionId, bool allow)
        {
            if (_local) { Local.Answer(permissionId, allow); return; }
            // The host's connector reports PermissionResolved back.
            _host.Write(new Dictionary<string, object> { { "op", "answer" }, { "target", Target.Id }, { "id", permissionId }, { "allow", allow } });
        }

        public override void Cancel()
        {
            if (_local) { Local.Cancel(); return; }
            if (!_host.Write(new Dictionary<string, object> { { "op", "cancel" }, { "target", Target.Id } }))
                Raise(new ConnEvent(ConnKind.Cancelled));
        }

        public override void ResetSession()
        {
            base.ResetSession();
            Local.ResetSession();
            if (_host != null && _host.Connected) _host.Write(new Dictionary<string, object> { { "op", "reset" }, { "target", Target.Id } });
        }

        /// <summary>An event of a task running in the host.</summary>
        public void FromHost(string turnId, ConnEvent e)
        {
            if (_local || turnId != TurnId) return;
            Raise(e);
            if (TaskWire.Ends(e.Kind)) Ack();
        }

        /// <summary>Picks up a turn handed back by the host (this pet started after it began).</summary>
        public void Resume(TaskHostClient.TurnSnapshot t)
        {
            _local = false;
            TurnId = t.TurnId;
            if (!string.IsNullOrEmpty(t.Model)) Model = t.Model;
            BeginTurn();
            foreach (var e in t.Events) FromHost(t.TurnId, e);
        }

        /// <summary>The host went away while this task was running there.</summary>
        public void HostLost()
        {
            if (Busy && !_local) Raise(new ConnEvent(ConnKind.Error, "后台任务程序断开了，这一轮的结果没能接回来"));
        }

        private void Ack()
        {
            if (_host != null) _host.Write(new Dictionary<string, object> { { "op", "ack" }, { "target", Target.Id }, { "turnId", TurnId } });
        }

        /// <summary>Closing the dialog or the pet: tasks in the host keep going; only one running here stops.</summary>
        public override void Dispose() { Local.Dispose(); }
    }
}

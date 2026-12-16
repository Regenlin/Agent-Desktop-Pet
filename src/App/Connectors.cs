using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Threading;
using AgentPet.Core;

namespace AgentPet.App
{
    internal enum ConnAvailability { Ready, NeedsLogin, NotInstalled, NotSupported }

    internal class ConnStatus
    {
        public ConnAvailability Availability;
        public string Note;
        public ConnStatus(ConnAvailability a, string note) { Availability = a; Note = note; }
        public string Label
        {
            get
            {
                switch (Availability)
                {
                    case ConnAvailability.Ready: return "可用";
                    case ConnAvailability.NeedsLogin: return "未登录";
                    case ConnAvailability.NotInstalled: return "未安装";
                    default: return "暂不支持";
                }
            }
        }
    }

    /// <summary>
    /// One official, local connection to an agent (CLI / app-server / ACP). Events are raised on background
    /// threads. Message text goes only to the agent's own process; nothing here is logged.
    /// </summary>
    internal abstract class AgentConnector : IDisposable
    {
        public readonly ChatTarget Target;
        public string SessionId;
        public string Model;
        public volatile bool Busy;
        public event Action<AgentConnector, ConnEvent> Event;
        protected bool TurnEnded;

        protected AgentConnector(ChatTarget target) { Target = target; }

        /// <summary>Slow (may run a short command); call off the UI thread.</summary>
        public abstract ConnStatus Probe();
        public abstract void Send(string text, string workDir);
        public abstract void Cancel();
        public virtual void Answer(string permissionId, bool allow) { }
        public virtual void ResetSession() { SessionId = null; Model = null; }

        /// <summary>The agent's own sign-in command (exe, arguments), run in a console window the user sees; null if none.</summary>
        public virtual string[] LoginCommand() { return null; }

        /// <summary>Opens a console window running the agent's official sign-in; the user finishes it in the browser.</summary>
        public bool StartLogin()
        {
            var cmd = LoginCommand();
            if (cmd == null) return false;
            try
            {
                var title = Target.Display + " 登录";
                var line = "/k title " + title + " & \"" + cmd[0] + "\" " + cmd[1] + " & echo. & echo 登录完成后关掉这个窗口，回到桌宠对话框就能用了。";
                Process.Start(new ProcessStartInfo("cmd.exe", line) { UseShellExecute = true });
                return true;
            }
            catch (Exception) { return false; }
        }
        public virtual void Dispose() { }

        protected void BeginTurn() { Busy = true; TurnEnded = false; }

        protected void Raise(ConnEvent e)
        {
            if (e.Kind == ConnKind.Session && !string.IsNullOrEmpty(e.Text)) SessionId = e.Text;
            if (e.Kind == ConnKind.Model && !string.IsNullOrEmpty(e.Text)) Model = e.Text;
            bool ends = e.Kind == ConnKind.Done || e.Kind == ConnKind.Error || e.Kind == ConnKind.AuthError || e.Kind == ConnKind.Cancelled;
            if (ends)
            {
                if (TurnEnded) return;   // only the first end of a turn counts
                TurnEnded = true;
                Busy = false;
            }
            var h = Event;
            if (h != null) try { h(this, e); } catch (Exception ex) { Log.Error("chat event: " + ex.Message); }
        }

        // ---------- helpers ----------
        protected static ProcessStartInfo Psi(string exe, string args, string workDir)
        {
            var psi = new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false), StandardErrorEncoding = new UTF8Encoding(false),
                WorkingDirectory = Directory.Exists(workDir) ? workDir : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            };
            return psi;
        }

        protected static void KillTree(Process p)
        {
            if (p == null) return;
            try
            {
                if (p.HasExited) return;
                using (var k = Process.Start(new ProcessStartInfo("taskkill", "/T /F /PID " + p.Id) { UseShellExecute = false, CreateNoWindow = true }))
                    k.WaitForExit(5000);
            }
            catch (Exception) { try { p.Kill(); } catch (Exception) { } }
        }

        protected static string Run(string exe, string args, int timeoutMs, out int exitCode)
        {
            exitCode = -1;
            try
            {
                var psi = Psi(exe, args, null);
                psi.RedirectStandardInput = false;
                using (var p = Process.Start(psi))
                {
                    var err = p.StandardError.ReadToEndAsync();
                    var output = p.StandardOutput.ReadToEndAsync();
                    if (!p.WaitForExit(timeoutMs)) { KillTree(p); return null; }
                    exitCode = p.ExitCode;
                    return output.Result + err.Result;
                }
            }
            catch (Exception) { return null; }
        }

        protected static void ReadLines(StreamReader r, Action<string> onLine, Action onEnd)
        {
            var t = new Thread(() =>
            {
                try
                {
                    string line;
                    while ((line = r.ReadLine()) != null) { if (line.Length > 0) onLine(line); }
                }
                catch (Exception) { }
                if (onEnd != null) onEnd();
            }) { IsBackground = true, Name = "chat-reader" };
            t.Start();
        }

        protected static string Tail(StringBuilder sb)
        {
            lock (sb) { var s = sb.ToString().Trim(); return s.Length > 400 ? "…" + s.Substring(s.Length - 400) : s; }
        }

        public static string FindOnPath(string name)
        {
            var path = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var dir in path.Split(';'))
            {
                try
                {
                    var f = Path.Combine(dir.Trim(), name);
                    if (dir.Trim().Length > 0 && File.Exists(f)) return f;
                }
                catch (Exception) { }
            }
            return null;
        }
    }

    // =====================================================================================
    /// <summary>Claude Code: `claude -p --output-format stream-json`, one process per message, --resume for the session.</summary>
    internal class ClaudeConnector : AgentConnector
    {
        private Process _proc;
        private readonly Dictionary<string, ManualResetEvent> _waits = new Dictionary<string, ManualResetEvent>();
        private readonly Dictionary<string, bool> _answers = new Dictionary<string, bool>();
        private NamedPipeServerStream _approvePipe;
        private volatile bool _cancelled;

        public ClaudeConnector() : base(ChatTargets.Find("claude")) { }

        public string Exe
        {
            get
            {

                var onPath = FindOnPath("claude.exe");
                if (onPath != null) return onPath;
                // The Claude desktop app ships the CLI: %LOCALAPPDATA%\Claude-Data\<pkg>\claude-code\<version>\<build>\claude.exe
                try
                {
                    var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Claude-Data");
                    if (!Directory.Exists(root)) return null;
                    var all = Directory.GetFiles(root, "claude.exe", SearchOption.AllDirectories)
                        .Where(f => f.IndexOf("\\claude-code\\", StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                    return all.OrderByDescending(f => VersionOf(f)).ThenByDescending(f => File.GetLastWriteTimeUtc(f)).FirstOrDefault();
                }
                catch (Exception) { return null; }
            }
        }

        private static Version VersionOf(string path)
        {
            foreach (var part in path.Split('\\'))
            {
                Version v;
                if (part.Count(c => c == '.') >= 1 && Version.TryParse(part, out v)) return v;
            }
            return new Version(0, 0);
        }

        public override ConnStatus Probe()
        {
            var exe = Exe;
            if (exe == null) return new ConnStatus(ConnAvailability.NotInstalled, "没找到 Claude Code CLI（Claude 桌面应用自带的也没有）");
            int code;
            var o = Run(exe, "auth status", 15000, out code);
            if (o == null) return new ConnStatus(ConnAvailability.Ready, "无法读取登录状态，先试着发送");
            try
            {
                var j = Json.ParseObject(o.Substring(o.IndexOf('{')));
                if (!Json.Bool(j, "loggedIn", false))
                    return new ConnStatus(ConnAvailability.NeedsLogin, "Claude Code CLI 没有登录（桌面应用的登录不会共享给 CLI）。点“登录”，在弹出的窗口里按提示用浏览器登录一次");
            }
            catch (Exception) { }
            return new ConnStatus(ConnAvailability.Ready, "Claude Code CLI，权限按你自己的 Claude 设置");
        }

        public override string[] LoginCommand() { var e = Exe; return e == null ? null : new[] { e, "auth login" }; }

        public override void Send(string text, string workDir)
        {
            var exe = Exe;
            if (exe == null) { BeginTurn(); Raise(new ConnEvent(ConnKind.Error, "没找到 Claude Code CLI")); return; }
            BeginTurn();
            _cancelled = false;
            var pipeName = "AgentPet.Approve." + Guid.NewGuid().ToString("N");
            var mcpExe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "AgentPetMcp.exe");
            var mcpFile = Path.Combine(Path.GetTempPath(), "agentpet-claude-mcp-" + Guid.NewGuid().ToString("N") + ".json");
            var cfg = new Dictionary<string, object> { { "mcpServers", new Dictionary<string, object> { { "agentpet", new Dictionary<string, object>
                { { "type", "stdio" }, { "command", mcpExe }, { "args", new List<object> { "--approve-pipe", pipeName } } } } } } };
            File.WriteAllText(mcpFile, Json.CreateSerializer().Serialize(cfg), new UTF8Encoding(false));
            StartApprovals(pipeName);

            var args = "-p --output-format stream-json --verbose --mcp-config \"" + mcpFile + "\" --permission-prompt-tool mcp__agentpet__approve";
            if (!string.IsNullOrEmpty(SessionId)) args += " --resume " + SessionId;
            var psi = Psi(exe, args, workDir);
            var err = new StringBuilder();
            try { _proc = Process.Start(psi); }
            catch (Exception ex) { StopApprovals(); TryDelete(mcpFile); Raise(new ConnEvent(ConnKind.Error, "启动 Claude 失败：" + ex.Message)); return; }
            var proc = _proc;
            ReadLines(proc.StandardError, l => { lock (err) { if (err.Length < 8000) err.AppendLine(l); } }, null);
            ReadLines(proc.StandardOutput, l => { foreach (var e in ClaudeStream.Parse(l)) Raise(e); }, () =>
            {
                try { proc.WaitForExit(5000); } catch (Exception) { }
                StopApprovals();
                TryDelete(mcpFile);
                if (_cancelled) Raise(new ConnEvent(ConnKind.Cancelled));
                else
                {
                    var tail = Tail(err);
                    if (tail.IndexOf("--resume", StringComparison.OrdinalIgnoreCase) >= 0 || tail.IndexOf("No conversation found", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        SessionId = null;
                        Raise(new ConnEvent(ConnKind.Error, "找不到之前的 Claude 会话，已改为新会话，请再发一次"));
                    }
                    else Raise(new ConnEvent(ConnKind.Error, "Claude 进程结束了，但没有给出结果" + (tail.Length > 0 ? "：" + tail : "")));
                }
            });
            try { var w = new StreamWriter(proc.StandardInput.BaseStream, new UTF8Encoding(false)); w.Write(text); w.Close(); } catch (Exception) { }
        }

        private void StartApprovals(string pipeName)
        {
            var t = new Thread(() =>
            {
                while (true)
                {
                    NamedPipeServerStream s;
                    try
                    {
                        s = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 4, PipeTransmissionMode.Byte, PipeOptions.None);
                        lock (_waits) _approvePipe = s;
                        s.WaitForConnection();
                    }
                    catch (Exception) { return; }
                    var conn = s;
                    ThreadPool.QueueUserWorkItem(_ => ServeApproval(conn));
                }
            }) { IsBackground = true, Name = "claude-approve" };
            t.Start();
        }

        private void ServeApproval(NamedPipeServerStream s)
        {
            using (s)
            {
                try
                {
                    var r = new StreamReader(s, new UTF8Encoding(false));
                    var w = new StreamWriter(s, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
                    var line = r.ReadLine();
                    if (line == null) return;
                    var j = Json.ParseObject(line);
                    var id = Guid.NewGuid().ToString("N");
                    var wait = new ManualResetEvent(false);
                    lock (_waits) _waits[id] = wait;
                    Raise(new ConnEvent(ConnKind.Permission, Json.Str(j, "summary", Json.Str(j, "tool", "操作")), id));
                    wait.WaitOne();
                    bool allow;
                    lock (_waits) { _answers.TryGetValue(id, out allow); _waits.Remove(id); _answers.Remove(id); }
                    w.WriteLine(allow ? "allow" : "deny");
                    Raise(new ConnEvent(ConnKind.PermissionResolved, allow ? "允许" : "拒绝", id));
                }
                catch (Exception) { }
            }
        }

        private void StopApprovals()
        {
            lock (_waits)
            {
                foreach (var w in _waits.Values) w.Set();   // unanswered → deny
                if (_approvePipe != null) { try { _approvePipe.Dispose(); } catch (Exception) { } _approvePipe = null; }
            }
        }

        public override void Answer(string permissionId, bool allow)
        {
            lock (_waits)
            {
                ManualResetEvent w;
                if (!_waits.TryGetValue(permissionId, out w)) return;
                _answers[permissionId] = allow;
                w.Set();
            }
        }

        public override void Cancel()
        {
            _cancelled = true;
            StopApprovals();
            KillTree(_proc);
        }

        private static void TryDelete(string f) { try { File.Delete(f); } catch (Exception) { } }
        public override void Dispose() { Cancel(); }
    }

    // =====================================================================================
    /// <summary>Line-delimited JSON-RPC 2.0 over a child process's stdio (Codex app-server, ACP).</summary>
    internal class JsonRpcProcess
    {
        private readonly Process _p;
        private int _nextId;
        private readonly Dictionary<long, Action<Dictionary<string, object>, Dictionary<string, object>>> _pending = new Dictionary<long, Action<Dictionary<string, object>, Dictionary<string, object>>>();
        public Action<string, Dictionary<string, object>> OnNotification;
        public Action<object, string, Dictionary<string, object>> OnRequest;   // id, method, params
        public Action OnExit;
        public readonly StringBuilder Stderr = new StringBuilder();
        private readonly object _writeLock = new object();
        private StreamWriter _in;   // UTF-8 without BOM: .NET Framework would otherwise use the console/ANSI code page

        public JsonRpcProcess(ProcessStartInfo psi)
        {
            _p = Process.Start(psi);
            var errReader = _p.StandardError;
            var t = new Thread(() =>
            {
                try { string l; while ((l = errReader.ReadLine()) != null) lock (Stderr) if (Stderr.Length < 16000) Stderr.AppendLine(l); } catch (Exception) { }
            }) { IsBackground = true };
            t.Start();
            var outT = new Thread(ReadLoop) { IsBackground = true, Name = "jsonrpc" };
            outT.Start();
        }

        public Process Process { get { return _p; } }
        public bool Alive { get { try { return !_p.HasExited; } catch (Exception) { return false; } } }

        private void ReadLoop()
        {
            try
            {
                string line;
                while ((line = _p.StandardOutput.ReadLine()) != null)
                {
                    if (line.Length == 0 || line[0] != '{') continue;
                    Dictionary<string, object> m;
                    try { m = Json.ParseObject(line); } catch (Exception) { continue; }
                    var method = Json.Str(m, "method", null);
                    object id;
                    bool hasId = m.TryGetValue("id", out id) && id != null;
                    if (method != null && hasId) { var h = OnRequest; if (h != null) h(id, method, Json.Obj(m, "params")); }
                    else if (method != null) { var h = OnNotification; if (h != null) h(method, Json.Obj(m, "params")); }
                    else if (hasId)
                    {
                        long key;
                        try { key = Convert.ToInt64(id); } catch (Exception) { continue; }
                        Action<Dictionary<string, object>, Dictionary<string, object>> cb;
                        lock (_pending) { if (_pending.TryGetValue(key, out cb)) _pending.Remove(key); }
                        if (cb != null) cb(Json.Obj(m, "result") ?? new Dictionary<string, object>(), Json.Obj(m, "error"));
                    }
                }
            }
            catch (Exception) { }
            List<Action<Dictionary<string, object>, Dictionary<string, object>>> left;
            lock (_pending) { left = _pending.Values.ToList(); _pending.Clear(); }
            var gone = new Dictionary<string, object> { { "code", -1 }, { "message", "进程已退出" } };
            foreach (var cb in left) try { cb(null, gone); } catch (Exception) { }
            var ex = OnExit; if (ex != null) ex();
        }

        public void Request(string method, object prms, Action<Dictionary<string, object>, Dictionary<string, object>> onReply)
        {
            long id = Interlocked.Increment(ref _nextId);
            lock (_pending) _pending[id] = onReply;
            Write(new Dictionary<string, object> { { "jsonrpc", "2.0" }, { "id", id }, { "method", method }, { "params", prms } });
        }

        public void Notify(string method, object prms)
        {
            Write(new Dictionary<string, object> { { "jsonrpc", "2.0" }, { "method", method }, { "params", prms } });
        }

        public void Respond(object id, object result)
        {
            Write(new Dictionary<string, object> { { "jsonrpc", "2.0" }, { "id", id }, { "result", result } });
        }

        public void RespondError(object id, int code, string message)
        {
            Write(new Dictionary<string, object> { { "jsonrpc", "2.0" }, { "id", id }, { "error", new Dictionary<string, object> { { "code", code }, { "message", message } } } });
        }

        private void Write(Dictionary<string, object> msg)
        {
            var s = Json.CreateSerializer().Serialize(msg);
            lock (_writeLock)
            {
                try { if (_in == null) _in = new StreamWriter(_p.StandardInput.BaseStream, new UTF8Encoding(false)); _in.Write(s + "\n"); _in.Flush(); } catch (Exception) { }
            }
        }

        public void Kill() { try { if (!_p.HasExited) _p.Kill(); } catch (Exception) { } }
    }

    // =====================================================================================
    /// <summary>Codex: the official `codex app-server` (JSON-RPC). Approval requests come back to the chat window.</summary>
    internal class CodexConnector : AgentConnector
    {
        private JsonRpcProcess _rpc;
        private string _turnId;
        private readonly Dictionary<string, KeyValuePair<object, string>> _perm = new Dictionary<string, KeyValuePair<object, string>>();

        public CodexConnector() : base(ChatTargets.Find("codex")) { }

        public string Exe
        {
            get
            {

                var onPath = FindOnPath("codex.exe");
                if (onPath != null) return onPath;
                // The Codex desktop app (MSIX) ships codex.exe next to its resources.
                foreach (var p in Process.GetProcessesByName("ChatGPT"))
                {
                    try
                    {
                        var f = Path.Combine(Path.GetDirectoryName(p.MainModule.FileName), "resources", "codex.exe");
                        if (File.Exists(f)) return f;
                    }
                    catch (Exception) { }
                    finally { p.Dispose(); }
                }
                try
                {
                    var apps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");
                    foreach (var d in Directory.GetDirectories(apps, "OpenAI.Codex_*").OrderByDescending(x => x))
                    {
                        var f = Path.Combine(d, "app", "resources", "codex.exe");
                        if (File.Exists(f)) return f;
                    }
                }
                catch (Exception) { }
                return null;
            }
        }

        public override ConnStatus Probe()
        {
            var exe = Exe;
            if (exe == null) return new ConnStatus(ConnAvailability.NotInstalled, "没找到 codex.exe（打开一次 Codex 桌面应用后再试）");
            int code;
            var o = Run(exe, "login status", 15000, out code);
            if (o != null && code != 0) return new ConnStatus(ConnAvailability.NeedsLogin, "Codex 没有登录。点“登录”，在弹出的窗口里按提示登录一次");
            return new ConnStatus(ConnAvailability.Ready, "codex app-server，权限按你自己的 Codex 设置");
        }

        public override string[] LoginCommand() { var e = Exe; return e == null ? null : new[] { e, "login" }; }

        private bool EnsureServer(out string error)
        {
            error = null;
            if (_rpc != null && _rpc.Alive) return true;
            var exe = Exe;
            if (exe == null) { error = "没找到 codex.exe"; return false; }
            try { _rpc = new JsonRpcProcess(Psi(exe, "app-server", null)); }
            catch (Exception ex) { error = "启动 codex app-server 失败：" + ex.Message; return false; }
            var rpc = _rpc;
            rpc.OnNotification = OnNotification;
            rpc.OnRequest = OnRequest;
            rpc.OnExit = () => { if (Busy) Raise(new ConnEvent(ConnKind.Error, "codex app-server 退出了" + (rpc.Stderr.Length > 0 ? "：" + Tail(rpc.Stderr) : ""))); };
            var done = new ManualResetEvent(false);
            string initErr = null;
            rpc.Request("initialize", new Dictionary<string, object>
            {
                { "clientInfo", new Dictionary<string, object> { { "name", "agent_desktop_pet" }, { "title", "Agent 桌宠" }, { "version", McpPetServer.Version } } }
            }, (res, err) => { if (err != null) initErr = Json.Str(err, "message", "initialize failed"); done.Set(); });
            if (!done.WaitOne(30000)) { error = "codex app-server 没有响应"; rpc.Kill(); return false; }
            if (initErr != null) { error = initErr; rpc.Kill(); return false; }
            rpc.Notify("initialized", new Dictionary<string, object>());
            return true;
        }

        // When ~/.codex/config.toml names a model this account cannot use, the turn fails at once.
        // Retry that one turn with the account's default model (from model/list) and say so in the chat.
        private string _fallbackModel;
        private Action _retryTurn;
        private bool _retried;
        private readonly HashSet<string> _staleTurns = new HashSet<string>();

        /// <summary>True when the failure was handled by retrying with the account's default model.</summary>
        private bool TryModelFallback(string msg, string failedTurn)
        {
            if (!CodexModels.IsModelUnsupported(msg)) return false;
            if (failedTurn != null && _staleTurns.Contains(failedTurn)) return true;   // second report of a turn already retried
            if (_retried || _retryTurn == null) return false;
            _retried = true;
            if (failedTurn != null) _staleTurns.Add(failedTurn);
            if (_turnId != null) _staleTurns.Add(_turnId);
            var retry = _retryTurn;
            _rpc.Request("model/list", new Dictionary<string, object>(), (res, e) =>
            {
                var model = e == null ? CodexModels.PickDefault(res) : null;
                if (model == null) { Raise(new ConnEvent(ConnKind.Error, msg + "（请在 Codex 配置里换一个你的账号能用的模型）")); return; }
                _fallbackModel = model;
                Raise(new ConnEvent(ConnKind.Text, "（你的 Codex 配置里的模型这个账号用不了，这次改用账号默认模型 " + model + "）"));
                Raise(new ConnEvent(ConnKind.Model, model));
                _turnId = null;
                retry();
            });
            return true;
        }

        public override void Send(string text, string workDir)
        {
            BeginTurn();
            _turnId = null;
            _retried = false;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string err;
                if (!EnsureServer(out err)) { Raise(new ConnEvent(ConnKind.Error, err)); return; }
                Action startTurn = null;
                startTurn = () =>
                {
                    var prm = new Dictionary<string, object>
                    {
                        { "threadId", SessionId },
                        { "input", new List<object> { new Dictionary<string, object> { { "type", "text" }, { "text", text }, { "text_elements", new List<object>() } } } },
                        { "cwd", workDir }
                    };
                    if (_fallbackModel != null) prm["model"] = _fallbackModel;
                    _rpc.Request("turn/start", prm, (res, e) =>
                    {
                        if (e != null) { if (!TryModelFallback(Json.Str(e, "message", null), null)) Raise(Classify(e)); return; }
                        _turnId = Json.Str(Json.Obj(res, "turn"), "id", null);
                    });
                };
                _retryTurn = startTurn;
                Action<Dictionary<string, object>, Dictionary<string, object>> onThread = (res, e) =>
                {
                    if (e != null) { Raise(Classify(e)); return; }
                    var th = Json.Obj(res, "thread");
                    Raise(new ConnEvent(ConnKind.Session, Json.Str(th, "id", null)));
                    var model = _fallbackModel ?? Json.Str(res, "model", null);
                    if (model != null) Raise(new ConnEvent(ConnKind.Model, model));
                    startTurn();
                };
                if (!string.IsNullOrEmpty(SessionId))
                    _rpc.Request("thread/resume", new Dictionary<string, object> { { "threadId", SessionId }, { "cwd", workDir }, { "excludeTurns", true } }, (res, e) =>
                    {
                        if (e != null)
                        {
                            // The old thread is gone: start a new one instead of failing silently.
                            SessionId = null;
                            Raise(new ConnEvent(ConnKind.Text, "（之前的 Codex 会话无法恢复，已开始新会话）"));
                            _rpc.Request("thread/start", new Dictionary<string, object> { { "cwd", workDir } }, onThread);
                        }
                        else onThread(res, null);
                    });
                else _rpc.Request("thread/start", new Dictionary<string, object> { { "cwd", workDir } }, onThread);
            });
        }

        private static ConnEvent Classify(Dictionary<string, object> err)
        {
            var msg = Json.Str(err, "message", "出错了");
            if (msg.IndexOf("auth", StringComparison.OrdinalIgnoreCase) >= 0 || msg.IndexOf("login", StringComparison.OrdinalIgnoreCase) >= 0)
                return new ConnEvent(ConnKind.AuthError, "Codex 认证失败：" + msg);
            return new ConnEvent(ConnKind.Error, msg);
        }

        private bool Mine(Dictionary<string, object> p)
        {
            var t = Json.Str(p, "threadId", null);
            return t == null || t == SessionId;
        }

        private void OnNotification(string method, Dictionary<string, object> p)
        {
            if (!Mine(p)) return;
            switch (method)
            {
                case "turn/started": Raise(new ConnEvent(ConnKind.Thinking)); break;
                case "item/agentMessage/delta": Raise(new ConnEvent(ConnKind.TextDelta, Json.Str(p, "delta", ""), Json.Str(p, "itemId", null))); break;
                case "item/reasoning/textDelta":
                case "item/reasoning/summaryTextDelta": Raise(new ConnEvent(ConnKind.Thinking)); break;
                case "item/started":
                    var type = Json.Str(Json.Obj(p, "item"), "type", "");
                    if (type == "commandExecution" || type == "fileChange" || type == "mcpToolCall" || type == "webSearch" || type == "dynamicToolCall")
                        Raise(new ConnEvent(ConnKind.Working, type));
                    break;
                case "turn/completed":
                    var turn = Json.Obj(p, "turn");
                    var status = Json.Str(turn, "status", "completed");
                    if (status == "interrupted") Raise(new ConnEvent(ConnKind.Cancelled));
                    var tid = Json.Str(turn, "id", null);
                    if (tid != null && _staleTurns.Contains(tid)) break;
                    if (status == "failed")
                    {
                        var fmsg = Json.Str(Json.Obj(turn, "error"), "message", "Codex 任务失败");
                        if (!TryModelFallback(fmsg, tid)) Raise(new ConnEvent(ConnKind.Error, fmsg));
                    }
                    else Raise(new ConnEvent(ConnKind.Done));
                    break;
                case "error":
                    if (Json.Bool(p, "willRetry", false)) break;
                    var perr = Json.Obj(p, "error") ?? new Dictionary<string, object>();
                    if (!TryModelFallback(Json.Str(perr, "message", null), Json.Str(p, "turnId", null))) Raise(Classify(perr));
                    break;
            }
        }

        private void OnRequest(object id, string method, Dictionary<string, object> p)
        {
            string what = null;
            switch (method)
            {
                case "item/commandExecution/requestApproval":
                    what = "运行命令：" + (Json.Str(p, "command", null) ?? Json.Str(p, "reason", "（未给出命令）"));
                    break;
                case "item/fileChange/requestApproval":
                    what = "修改文件" + (Json.Str(p, "reason", null) != null ? "：" + Json.Str(p, "reason", null) : "");
                    break;
                case "execCommandApproval":
                case "applyPatchApproval":
                    what = method == "execCommandApproval" ? "运行命令" : "修改文件";
                    break;
                case "mcpServer/elicitation/request":
                    _rpc.Respond(id, new Dictionary<string, object> { { "action", "decline" } });
                    return;
                default:
                    _rpc.RespondError(id, -32601, "not supported by the desktop pet chat");
                    return;
            }
            var key = Guid.NewGuid().ToString("N");
            lock (_perm) _perm[key] = new KeyValuePair<object, string>(id, method);
            Raise(new ConnEvent(ConnKind.Permission, what, key));
        }

        public override void Answer(string permissionId, bool allow)
        {
            KeyValuePair<object, string> req;
            lock (_perm) { if (!_perm.TryGetValue(permissionId, out req)) return; _perm.Remove(permissionId); }
            if (req.Value == "execCommandApproval" || req.Value == "applyPatchApproval")
                _rpc.Respond(req.Key, new Dictionary<string, object> { { "decision", allow ? "approved" : "denied" } });
            else
                _rpc.Respond(req.Key, new Dictionary<string, object> { { "decision", allow ? "accept" : "decline" } });
            Raise(new ConnEvent(ConnKind.PermissionResolved, allow ? "允许" : "拒绝", permissionId));
        }

        public override void Cancel()
        {
            if (_rpc == null || !_rpc.Alive) { Raise(new ConnEvent(ConnKind.Cancelled)); return; }
            if (SessionId != null && _turnId != null)
                _rpc.Request("turn/interrupt", new Dictionary<string, object> { { "threadId", SessionId }, { "turnId", _turnId } }, (r, e) => { });
            else Raise(new ConnEvent(ConnKind.Cancelled));
            List<string> open;
            lock (_perm) open = _perm.Keys.ToList();
            foreach (var k in open) Answer(k, false);
        }

        public override void Dispose() { if (_rpc != null) _rpc.Kill(); }
    }

    // =====================================================================================
    /// <summary>DeepSeek Harness: `dsh --profile headless --json`, one process per message, --session-id to continue.</summary>
    internal class DshConnector : AgentConnector
    {
        private Process _proc;
        private volatile bool _cancelled;

        public DshConnector() : base(ChatTargets.Find("deepseek")) { }

        /// <summary>dsh.cmd shipped with the DeepSeek Harness desktop app.</summary>
        public static string FindDshCli()
        {
            foreach (var p in Process.GetProcessesByName("DeepSeek Harness"))
            {
                try
                {
                    var cli = Path.Combine(Path.GetDirectoryName(p.MainModule.FileName), "resources", "runtime", "cli", "bin", "dsh.cmd");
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

        public override ConnStatus Probe()
        {
            var cli = FindDshCli();
            if (cli == null) return new ConnStatus(ConnAvailability.NotInstalled, "没找到 DeepSeek Harness 自带的 dsh 命令");
            return new ConnStatus(ConnAvailability.Ready, "dsh headless（按 headless 配置自己的权限运行，不会在对话框里弹确认）");
        }

        public override void Send(string text, string workDir)
        {
            BeginTurn();
            _cancelled = false;
            var cli = FindDshCli();
            if (cli == null) { Raise(new ConnEvent(ConnKind.Error, "没找到 dsh 命令")); return; }
            var patch = WriteAccountPatch();
            var args = "/d /s /c \"\"" + cli + "\" --profile headless" + (patch != null ? " --patch \"" + patch + "\"" : "") + " --json" + (string.IsNullOrEmpty(SessionId) ? "" : " --session-id " + SessionId) + " -\"";
            var psi = Psi("cmd.exe", args, workDir);
            var runtimeBin = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(cli), "..", "..", "bin"));
            psi.EnvironmentVariables["PATH"] = runtimeBin + ";" + (psi.EnvironmentVariables["PATH"] ?? "");
            var err = new StringBuilder();
            try { _proc = Process.Start(psi); }
            catch (Exception ex) { Raise(new ConnEvent(ConnKind.Error, "启动 dsh 失败：" + ex.Message)); return; }
            var proc = _proc;
            ReadLines(proc.StandardError, l => { lock (err) if (err.Length < 8000) err.AppendLine(l); }, null);
            ReadLines(proc.StandardOutput, l => { foreach (var e in DshStream.Parse(l)) Raise(e); }, () =>
            {
                try { proc.WaitForExit(5000); } catch (Exception) { }
                if (_cancelled) Raise(new ConnEvent(ConnKind.Cancelled));
                else
                {
                    var tail = Tail(err);
                    if (tail.IndexOf("unknown", StringComparison.OrdinalIgnoreCase) >= 0 && tail.IndexOf("session", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        SessionId = null;
                        Raise(new ConnEvent(ConnKind.Error, "找不到之前的 DeepSeek 会话，已改为新会话，请再发一次"));
                    }
                    else Raise(new ConnEvent(ConnKind.Done));
                }
            });
            try { var w = new StreamWriter(proc.StandardInput.BaseStream, new UTF8Encoding(false)); w.Write(text); w.Close(); } catch (Exception) { }
        }

        public override void Cancel() { _cancelled = true; KillTree(_proc); }
        public override void Dispose() { Cancel(); }

        /// <summary>Our overlay for headless (see DshAccount), following the desktop profile's provider and model. Null if it can't be written.</summary>
        private static string WriteAccountPatch()
        {
            try
            {
                string desktop = null;
                var dp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dsh", "profiles", "desktop", "cordis.patch.yml");
                if (File.Exists(dp)) desktop = File.ReadAllText(dp, Encoding.UTF8);
                string provider, model;
                DshAccount.DesktopModel(desktop, out provider, out model);
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AgentDesktopPet");
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, "dsh-headless-account.patch.yml");
                var text = DshAccount.Patch(provider, model);
                if (!File.Exists(path) || File.ReadAllText(path, Encoding.UTF8) != text) File.WriteAllText(path, text, new UTF8Encoding(false));
                return path;
            }
            catch (Exception ex) { Log.Error("dsh account patch not written: " + ex.Message); return null; }
        }
    }

    // =====================================================================================
    /// <summary>Google Antigravity: the official ACP server `agy acp` (JSON-RPC over stdio), one process kept per chat.</summary>
    internal class AntigravityConnector : AgentConnector
    {
        private JsonRpcProcess _rpc;
        private string _rpcDir;
        private volatile bool _loading;
        private readonly Dictionary<string, object[]> _perm = new Dictionary<string, object[]>();   // key → [rpc id, allowId, rejectId]

        public AntigravityConnector() : base(ChatTargets.Find("antigravity")) { }

        public string Exe
        {
            get
            {

                var onPath = FindOnPath("agy.exe");
                if (onPath != null) return onPath;
                var f = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy", "bin", "agy.exe");
                return File.Exists(f) ? f : null;
            }
        }

        public override ConnStatus Probe()
        {
            if (Exe == null) return new ConnStatus(ConnAvailability.NotInstalled, "没找到 Antigravity CLI（agy）。安装：irm https://antigravity.google/cli/install.ps1 | iex");
            return new ConnStatus(ConnAvailability.Ready, "agy acp，权限按你自己的 Antigravity 设置");
        }

        private bool EnsureServer(string workDir, out string error)
        {
            error = null;
            if (_rpc != null && _rpc.Alive && _rpcDir == workDir) return true;
            if (_rpc != null) _rpc.Kill();
            var exe = Exe;
            if (exe == null) { error = "没找到 agy"; return false; }
            try { _rpc = new JsonRpcProcess(Psi(exe, "acp", workDir)); _rpcDir = workDir; }
            catch (Exception ex) { error = "启动 agy acp 失败：" + ex.Message; return false; }
            var rpc = _rpc;
            rpc.OnNotification = OnNotification;
            rpc.OnRequest = OnRequest;
            rpc.OnExit = () => { if (Busy) Raise(new ConnEvent(ConnKind.Error, "agy acp 退出了" + (rpc.Stderr.Length > 0 ? "：" + Tail(rpc.Stderr) : ""))); };
            var done = new ManualResetEvent(false);
            string initErr = null;
            rpc.Request("initialize", new Dictionary<string, object>
            {
                { "protocolVersion", 1 },
                { "clientCapabilities", new Dictionary<string, object> { { "fs", new Dictionary<string, object> { { "readTextFile", false }, { "writeTextFile", false } } }, { "terminal", false } } },
                { "clientInfo", new Dictionary<string, object> { { "name", "agent-desktop-pet" }, { "title", "Agent 桌宠" }, { "version", McpPetServer.Version } } }
            }, (res, err) => { if (err != null) initErr = Json.Str(err, "message", "initialize failed"); done.Set(); });
            if (!done.WaitOne(60000)) { error = "agy acp 没有响应"; rpc.Kill(); return false; }
            if (initErr != null) { error = initErr; rpc.Kill(); return false; }
            return true;
        }

        public override void Send(string text, string workDir)
        {
            BeginTurn();
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string err;
                if (!EnsureServer(workDir, out err)) { Raise(new ConnEvent(ConnKind.Error, err)); return; }
                Action prompt = () => _rpc.Request("session/prompt", new Dictionary<string, object>
                {
                    { "sessionId", SessionId },
                    { "prompt", new List<object> { new Dictionary<string, object> { { "type", "text" }, { "text", text } } } }
                }, (res, e) =>
                {
                    if (e != null) { Raise(Classify(e)); return; }
                    Raise(AcpUpdates.FromStopReason(Json.Str(res, "stopReason", "end_turn")));
                });
                Action newSession = () => _rpc.Request("session/new", new Dictionary<string, object> { { "cwd", workDir }, { "mcpServers", new List<object>() } }, (res, e) =>
                {
                    if (e != null) { Raise(Classify(e)); return; }
                    Raise(new ConnEvent(ConnKind.Session, Json.Str(res, "sessionId", null)));
                    _loadedSession = Json.Str(res, "sessionId", null);
                    var model = Json.Str(Json.Obj(res, "models"), "currentModelId", null);
                    if (model != null) Raise(new ConnEvent(ConnKind.Model, model));
                    prompt();
                });
                if (string.IsNullOrEmpty(SessionId)) { newSession(); return; }
                if (_loadedSession == SessionId) { prompt(); return; }
                // Re-attach to the saved conversation (ACP session/load replays history: not shown again).
                _loading = true;
                _rpc.Request("session/load", new Dictionary<string, object> { { "sessionId", SessionId }, { "cwd", workDir }, { "mcpServers", new List<object>() } }, (res, e) =>
                {
                    _loading = false;
                    if (e != null)
                    {
                        SessionId = null;
                        Raise(new ConnEvent(ConnKind.Text, "（之前的 Antigravity 会话无法恢复，已开始新会话）"));
                        newSession();
                        return;
                    }
                    _loadedSession = SessionId;
                    var model = Json.Str(Json.Obj(res, "models"), "currentModelId", null);
                    if (model != null) Raise(new ConnEvent(ConnKind.Model, model));
                    prompt();
                });
            });
        }

        private string _loadedSession;

        private static ConnEvent Classify(Dictionary<string, object> err)
        {
            var code = (int)Json.Num(err, "code", 0);
            var msg = Json.Str(err, "message", "出错了");
            if (code == -32000 || msg.IndexOf("auth", StringComparison.OrdinalIgnoreCase) >= 0)
                return new ConnEvent(ConnKind.AuthError, "Antigravity 需要登录：在 PowerShell 运行一次 agy 并用 Google 账号登录（" + msg + "）");
            return new ConnEvent(ConnKind.Error, msg);
        }

        private void OnNotification(string method, Dictionary<string, object> p)
        {
            if (method != "session/update" || _loading) return;
            if (Json.Str(p, "sessionId", null) != SessionId) return;
            var upd = Json.Obj(p, "update");
            if (upd == null) return;
            if (Json.Str(upd, "sessionUpdate", "") == "session_info_update" || Json.Str(upd, "sessionUpdate", "") == "usage_update") return;
            foreach (var e in AcpUpdates.Parse(upd)) Raise(e);
        }

        private void OnRequest(object id, string method, Dictionary<string, object> p)
        {
            if (method != "session/request_permission")
            {
                _rpc.RespondError(id, -32601, "not supported by the desktop pet chat");   // fs / terminal: not offered
                return;
            }
            string allowId, rejectId;
            AcpUpdates.PermissionOptions(p, out allowId, out rejectId);
            var tc = Json.Obj(p, "toolCall");
            var what = Json.Str(tc, "title", null) ?? Json.Str(tc, "kind", "操作");
            var key = Guid.NewGuid().ToString("N");
            lock (_perm) _perm[key] = new object[] { id, allowId, rejectId };
            Raise(new ConnEvent(ConnKind.Permission, what, key));
        }

        public override void Answer(string permissionId, bool allow)
        {
            object[] req;
            lock (_perm) { if (!_perm.TryGetValue(permissionId, out req)) return; _perm.Remove(permissionId); }
            var option = (string)(allow ? req[1] : req[2]);
            object outcome = option == null
                ? new Dictionary<string, object> { { "outcome", "cancelled" } }
                : new Dictionary<string, object> { { "outcome", "selected" }, { "optionId", option } };
            _rpc.Respond(req[0], new Dictionary<string, object> { { "outcome", outcome } });
            Raise(new ConnEvent(ConnKind.PermissionResolved, allow ? "允许" : "拒绝", permissionId));
        }

        public override void Cancel()
        {
            List<string> open;
            lock (_perm) open = _perm.Keys.ToList();
            foreach (var k in open)
            {
                object[] req;
                lock (_perm) { if (!_perm.TryGetValue(k, out req)) continue; _perm.Remove(k); }
                _rpc.Respond(req[0], new Dictionary<string, object> { { "outcome", new Dictionary<string, object> { { "outcome", "cancelled" } } } });
            }
            if (_rpc != null && _rpc.Alive && SessionId != null) _rpc.Notify("session/cancel", new Dictionary<string, object> { { "sessionId", SessionId } });
            else Raise(new ConnEvent(ConnKind.Cancelled));
        }

        public override void ResetSession() { base.ResetSession(); _loadedSession = null; }
        public override void Dispose() { if (_rpc != null) _rpc.Kill(); }
    }

    // =====================================================================================
    /// <summary>The Gemini desktop app has no public chat / task interface: say so, never pretend.</summary>
    internal class GeminiConnector : AgentConnector
    {
        public GeminiConnector() : base(ChatTargets.Find("gemini")) { }
        public override ConnStatus Probe()
        {
            return new ConnStatus(ConnAvailability.NotSupported, "Gemini 桌面端没有公开的本地对话接口，暂不支持下达任务（角色仍会显示）。想让 Gemini 干活可以 @Antigravity");
        }
        public override void Send(string text, string workDir) { BeginTurn(); Raise(new ConnEvent(ConnKind.Error, "Gemini 桌面端暂不支持下达任务")); }
        public override void Cancel() { }
    }
}

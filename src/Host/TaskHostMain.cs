using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Threading;
using AgentPet.App;
using AgentPet.Core;

namespace AgentPet.TaskHost
{
    /// <summary>
    /// 任务托管: runs the chat dialog's tasks (Claude / Codex / DeepSeek / Antigravity connectors) outside the pet,
    /// so closing or restarting the pet doesn't stop them. No window. Exits on its own once nothing is running,
    /// no pet has been connected for a few minutes and every finished turn has been shown (or is a day old).
    /// Conversation text only passes through the pipe and memory; the log has events and target ids only.
    /// </summary>
    internal static class TaskHostMain
    {
        private static readonly TimeSpan IdleExit = TimeSpan.FromMinutes(3);
        private static readonly TimeSpan KeepUnshown = TimeSpan.FromHours(24);

        private static readonly object Lock = new object();
        private static readonly List<Client> Clients = new List<Client>();
        private static readonly TaskBook Book = new TaskBook();
        private static readonly Dictionary<string, AgentConnector> Conns = new Dictionary<string, AgentConnector>();
        private static DateTime _lastClientUtc = DateTime.UtcNow;
        private static string _pipeName;

        private class Client
        {
            public NamedPipeServerStream Pipe;
            public StreamWriter Writer;
            public readonly object WriteLock = new object();
            public volatile bool Greeted;   // said hello: gets live events from then on
        }

        /// <summary>Recording an event and handing it out, or handing a new pet the snapshot: one at a time, so nothing falls between.</summary>
        private static readonly object EventLock = new object();

        private static int Main(string[] args)
        {
            string key = null, logDir = null;
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (args[i] == "--key") key = args[i + 1];
                if (args[i] == "--log-dir") logDir = args[i + 1];
            }
            if (string.IsNullOrEmpty(key)) return 2;
            bool createdNew;
            using (var mutex = new Mutex(true, TaskWire.MutexName(key), out createdNew))
            {
                if (!createdNew) return 0;   // already running
                if (!string.IsNullOrEmpty(logDir)) { try { Directory.CreateDirectory(logDir); Log.FilePath = Path.Combine(logDir, "taskhost.log"); } catch (Exception) { } }
                AppDomain.CurrentDomain.UnhandledException += (s, e) => Log.Error("taskhost fatal: " + e.ExceptionObject);
                Log.Info("taskhost start pid=" + System.Diagnostics.Process.GetCurrentProcess().Id + " key=" + key);

                foreach (var c in new AgentConnector[] { new ClaudeConnector(), new CodexConnector(), new DshConnector(), new AntigravityConnector() })
                {
                    Conns[c.Target.Id] = c;
                    c.Event += OnConnEvent;
                }
                _pipeName = TaskWire.PipeName(key);
                new Thread(AcceptLoop) { IsBackground = true, Name = "taskhost-accept" }.Start();

                while (true)
                {
                    Thread.Sleep(5000);
                    bool anyClient, busy;
                    lock (Lock) { anyClient = Clients.Count > 0; if (anyClient) _lastClientUtc = DateTime.UtcNow; }
                    busy = Conns.Values.Any(c => c.Busy) || Book.AnyRunning;
                    var now = DateTime.UtcNow;
                    if (!anyClient && !busy && now - _lastClientUtc > IdleExit && !Book.AnyUnshown(now, KeepUnshown)) break;
                }
                Log.Info("taskhost exit (idle)");
                foreach (var c in Conns.Values) try { c.Dispose(); } catch (Exception) { }
            }
            return 0;
        }

        // ---------------- pipe ----------------
        private static void AcceptLoop()
        {
            while (true)
            {
                NamedPipeServerStream s;
                try
                {
                    s = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, 4, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    s.WaitForConnection();
                }
                catch (Exception ex) { Log.Error("taskhost pipe: " + ex.Message); Thread.Sleep(1000); continue; }
                var cl = new Client { Pipe = s, Writer = new StreamWriter(s, new UTF8Encoding(false)) { NewLine = "\n", AutoFlush = true } };
                lock (Lock) { Clients.Add(cl); _lastClientUtc = DateTime.UtcNow; }
                new Thread(() => Serve(cl)) { IsBackground = true, Name = "taskhost-client" }.Start();
            }
        }

        private static void Serve(Client cl)
        {
            try
            {
                var r = new StreamReader(cl.Pipe, new UTF8Encoding(false));
                string line;
                while ((line = r.ReadLine()) != null)
                {
                    if (line.Length == 0) continue;
                    Dictionary<string, object> m;
                    try { m = Json.ParseObject(line); } catch (Exception) { continue; }
                    try { Handle(cl, m); } catch (Exception ex) { Log.Error("taskhost op " + Json.Str(m, "op", "?") + ": " + ex.Message); }
                }
            }
            catch (Exception) { }
            Drop(cl);
        }

        private static void Drop(Client cl)
        {
            lock (Lock) { if (!Clients.Remove(cl)) return; _lastClientUtc = DateTime.UtcNow; }
            try { cl.Pipe.Dispose(); } catch (Exception) { }
        }

        private static void Write(Client cl, Dictionary<string, object> msg)
        {
            var s = TaskWire.Line(msg);
            bool failed = false;
            lock (cl.WriteLock)
            {
                try { cl.Writer.WriteLine(s); } catch (Exception) { failed = true; }
            }
            if (failed) Drop(cl);
        }

        private static void Broadcast(Dictionary<string, object> msg)
        {
            List<Client> all;
            lock (Lock) all = Clients.Where(c => c.Greeted).ToList();
            foreach (var c in all) Write(c, msg);
        }

        private static void Handle(Client cl, Dictionary<string, object> m)
        {
            var op = Json.Str(m, "op", "");
            var target = Json.Str(m, "target", null);
            AgentConnector conn = null;
            if (target != null) Conns.TryGetValue(target, out conn);
            switch (op)
            {
                case "hello":
                    lock (EventLock) Hello(cl);
                    break;
                case "send":
                    if (conn == null) return;
                    var turnId = Json.Str(m, "turnId", Guid.NewGuid().ToString("N"));
                    if (conn.Busy)
                    {
                        Write(cl, EventMsg(target, turnId, new ConnEvent(ConnKind.Error, conn.Target.Display + " 还在处理上一条消息")));
                        return;
                    }
                    var session = Json.Str(m, "session", null);
                    if (string.IsNullOrEmpty(session)) conn.ResetSession();
                    else conn.SessionId = session;
                    Book.Begin(target, turnId);
                    Log.Info("taskhost: task start " + target);
                    conn.Send(Json.Str(m, "text", ""), Json.Str(m, "dir", null));
                    break;
                case "answer":
                    if (conn != null) conn.Answer(Json.Str(m, "id", ""), Json.Bool(m, "allow", false));
                    break;
                case "cancel":
                    if (conn != null) conn.Cancel();
                    break;
                case "ack":
                    if (target != null) Book.Ack(target, Json.Str(m, "turnId", null));
                    break;
                case "reset":
                    if (conn != null && !conn.Busy) conn.ResetSession();
                    break;
            }
        }

        /// <summary>A pet connected: its host pid, then each target's latest turn not yet shown, then "ready".</summary>
        private static void Hello(Client cl)
        {
            Write(cl, new Dictionary<string, object> { { "op", "hello" }, { "version", TaskWire.Version }, { "hostPid", System.Diagnostics.Process.GetCurrentProcess().Id } });
            var turns = Book.Snapshot();
            foreach (var t in turns)
            {
                AgentConnector c;
                Conns.TryGetValue(t.Target, out c);
                Write(cl, new Dictionary<string, object>
                {
                    { "op", "turn" }, { "target", t.Target }, { "turnId", t.TurnId }, { "finished", t.Finished },
                    { "session", t.Session ?? (c != null ? c.SessionId : null) }, { "model", t.Model ?? (c != null ? c.Model : null) },
                    { "events", t.Events.Select(e => (object)TaskWire.EventObj(e)).ToList() }
                });
            }
            Write(cl, new Dictionary<string, object> { { "op", "ready" } });
            cl.Greeted = true;
            Log.Info("taskhost: pet connected, " + turns.Count + " turn(s) to hand back");
        }

        private static Dictionary<string, object> EventMsg(string target, string turnId, ConnEvent e)
        {
            return new Dictionary<string, object> { { "op", "event" }, { "target", target }, { "turnId", turnId }, { "event", TaskWire.EventObj(e) } };
        }

        private static void OnConnEvent(AgentConnector conn, ConnEvent e)
        {
            lock (EventLock)
            {
                var turnId = Book.Add(conn.Target.Id, e, DateTime.UtcNow);
                if (turnId == null) return;
                if (TaskWire.Ends(e.Kind)) Log.Info("taskhost: task end " + conn.Target.Id + " " + e.Kind);
                Broadcast(EventMsg(conn.Target.Id, turnId, e));
            }
        }
    }
}

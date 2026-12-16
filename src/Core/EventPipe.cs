using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;

namespace AgentPet.Core
{
    /// <summary>Local named pipe between hooks/plugins and the pet. Never leaves the machine.</summary>
    public static class EventPipe
    {
        public const string DefaultPipeName = "AgentDesktopPet.Events.v1";

        /// <summary>AGENTPET_PIPE overrides the name (tests only).</summary>
        public static string PipeName
        {
            get { var v = Environment.GetEnvironmentVariable("AGENTPET_PIPE"); return string.IsNullOrEmpty(v) ? DefaultPipeName : v; }
        }

        /// <summary>Sends one event line. Returns false (silently) when the pet is not running.</summary>
        public static bool Send(string line, int timeoutMs) { return SendTo(PipeName, line, timeoutMs); }

        public static bool SendTo(string pipeName, string line, int timeoutMs)
        {
            try
            {
                using (var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out))
                {
                    client.Connect(timeoutMs);
                    var bytes = Encoding.UTF8.GetBytes(line.Replace("\n", " ") + "\n");
                    client.Write(bytes, 0, bytes.Length);
                    client.Flush();
                    return true;
                }
            }
            catch (TimeoutException) { return false; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
    }

    /// <summary>Background server: accepts connections, reads newline-delimited lines, hands them to a callback.</summary>
    public sealed class EventPipeServer : IDisposable
    {
        private readonly Action<string> _onLine;
        private readonly string _name;
        private volatile bool _stopped;
        private readonly Thread _thread;
        public const int MaxLineBytes = 16384;

        public EventPipeServer(string name, Action<string> onLine)
        {
            _name = name;
            _onLine = onLine;
            _thread = new Thread(Loop) { IsBackground = true, Name = "EventPipeServer" };
            _thread.Start();
        }

        private void Loop()
        {
            while (!_stopped)
            {
                NamedPipeServerStream server = null;
                try
                {
                    server = new NamedPipeServerStream(_name, PipeDirection.In, NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    server.WaitForConnection();
                    if (_stopped) break;
                    var s = server;
                    server = null;
                    ThreadPool.QueueUserWorkItem(_ => Serve(s));
                }
                catch (Exception ex)
                {
                    if (!_stopped) { Log.Error("pipe server: " + ex.Message); Thread.Sleep(500); }
                }
                finally
                {
                    if (server != null) server.Dispose();
                }
            }
        }

        private void Serve(NamedPipeServerStream s)
        {
            using (s)
            {
                try
                {
                    var buf = new MemoryStream();
                    var chunk = new byte[4096];
                    int n;
                    while ((n = s.Read(chunk, 0, chunk.Length)) > 0)
                    {
                        for (int i = 0; i < n; i++)
                        {
                            if (chunk[i] == (byte)'\n')
                            {
                                Emit(buf);
                                buf.SetLength(0);
                            }
                            else if (buf.Length < MaxLineBytes) buf.WriteByte(chunk[i]);
                        }
                    }
                    if (buf.Length > 0) Emit(buf);
                }
                catch (IOException) { }
            }
        }

        private void Emit(MemoryStream buf)
        {
            if (buf.Length == 0 || buf.Length >= MaxLineBytes) return;
            try { _onLine(Encoding.UTF8.GetString(buf.ToArray())); }
            catch (Exception ex) { Log.Error("event handler: " + ex.Message); }
        }

        public void Dispose()
        {
            if (_stopped) return;
            _stopped = true;
            // Unblock WaitForConnection.
            EventPipe.SendTo(_name, "", 200);
        }
    }
}

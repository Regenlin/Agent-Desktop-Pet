using System;
using System.Threading;
using AgentPet.App;
using AgentPet.Core;

namespace AgentPet.Tools
{
    /// <summary>
    /// Developer check: drives one chat connector without the window.
    ///   ChatProbe.exe <claude|codex|deepseek|gemini|antigravity> <workdir> "message" [allow|deny] [message2]
    /// Prints connector events (reply text included) to this console only.
    /// </summary>
    public static class ChatProbe
    {
        public static int Main(string[] args)
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            AgentConnector c;
            switch (args[0])
            {
                case "claude": c = new ClaudeConnector(); break;
                case "codex": c = new CodexConnector(); break;
                case "deepseek": c = new DshConnector(); break;
                case "antigravity": c = new AntigravityConnector(); break;
                default: c = new GeminiConnector(); break;
            }
            var st = c.Probe();
            Console.WriteLine("PROBE " + st.Availability + " — " + st.Note);
            bool allow = args.Length > 3 && args[3] == "allow";
            var done = new AutoResetEvent(false);
            c.Event += (conn, e) =>
            {
                Console.WriteLine("EVENT " + e.Kind + (e.Text != null ? " " + (e.Text.Length > 200 ? e.Text.Substring(0, 200) : e.Text) : "") + "  [pet=" + e.PetKind + "]");
                if (e.Kind == ConnKind.Permission) ThreadPool.QueueUserWorkItem(_ => conn.Answer(e.Id, allow));
                if (e.Kind == ConnKind.Done || e.Kind == ConnKind.Error || e.Kind == ConnKind.AuthError || e.Kind == ConnKind.Cancelled) done.Set();
            };
            for (int i = 2; i < args.Length; i += (i == 2 ? 2 : 1))
            {
                if (i == 3) continue;
                Console.WriteLine("SEND " + args[i] + "  (session=" + (c.SessionId ?? "-") + ")");
                c.Send(args[i], args[1]);
                if (!done.WaitOne(240000)) { Console.WriteLine("TIMEOUT"); c.Cancel(); }
                Console.WriteLine("SESSION " + c.SessionId + " MODEL " + c.Model);
            }
            c.Dispose();
            return 0;
        }
    }
}

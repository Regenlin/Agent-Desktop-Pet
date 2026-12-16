using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using AgentPet.Core;

namespace AgentPet.Mcp
{
    /// <summary>
    /// AgentPetMcp.exe — stdio MCP server started by Antigravity (mcp_config.json). One tool: pet_react.
    ///   AgentPetMcp.exe [--source antigravity]
    /// Only the action id and an optional conversation id reach the pet; nothing is logged here.
    /// </summary>
    public static class McpMain
    {
        public static int Main(string[] args)
        {
            string source = "antigravity", approvePipe = null;
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (args[i] == "--source") source = args[i + 1];
                if (args[i] == "--approve-pipe") approvePipe = args[i + 1];
            }
            if (approvePipe != null) return RunApprove(approvePipe);
            if (!AgentEvent.Sources.Contains(source)) source = "antigravity";

            bool orphaned;
            int self = Process.GetCurrentProcess().Id;
            var chain = ProcessTree.Chain(self, 32, out orphaned);

            var server = new McpPetServer((action, conv) =>
            {
                var e = new AgentEvent
                {
                    Source = source, Kind = EventKind.React, RawName = McpPetServer.ToolName, Action = action,
                    Session = conv ?? "", SenderPid = self, TimeUtc = DateTime.UtcNow, Orphaned = orphaned
                };
                e.Chain = chain;
                return EventPipe.Send(e.ToWire(), 300);
            });

            var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
            var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
            string line;
            while ((line = stdin.ReadLine()) != null)
            {
                string reply;
                try { reply = server.Handle(line); }
                catch (Exception) { reply = null; }
                if (reply != null) stdout.WriteLine(reply);
            }
            return 0;
        }

        /// <summary>Claude chat from the pet window: permission questions go back to that window over a local pipe.</summary>
        private static int RunApprove(string pipeName)
        {
            var server = new McpApproveServer((tool, summary) =>
            {
                using (var c = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut))
                {
                    c.Connect(5000);
                    var w = new StreamWriter(c, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
                    var r = new StreamReader(c, new UTF8Encoding(false));
                    w.WriteLine(Json.CreateSerializer().Serialize(new System.Collections.Generic.Dictionary<string, object> { { "tool", tool }, { "summary", summary } }));
                    var answer = r.ReadLine();   // waits for the user
                    return answer == "allow";
                }
            });
            var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
            var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
            string line;
            while ((line = stdin.ReadLine()) != null)
            {
                string reply;
                try { reply = server.Handle(line); } catch (Exception) { reply = null; }
                if (reply != null) lock (stdout) stdout.WriteLine(reply);
            }
            return 0;
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AgentPet.Core;

namespace AgentPet.Tests
{
    public static class ChatParseTests
    {
        public static void TestAtTargetRouting()
        {
            var p = ChatTargets.Parse("@Antigravity 帮我检查这个项目");
            Assert.True(p.Ok, "ok");
            Assert.Equal("antigravity", p.Target.Id, "antigravity is its own identity");
            Assert.Equal("gemini", p.Target.Role, "but shows the Gemini character");
            Assert.Equal("帮我检查这个项目", p.Body, "body");
            Assert.Equal("gemini", ChatTargets.Parse("@Gemini 你好").Target.Id, "Gemini desktop is a separate target");
            Assert.Equal("claude", ChatTargets.Parse("@claude，看看测试").Target.Id, "case + Chinese comma");
            Assert.Equal("看看测试", ChatTargets.Parse("@claude，看看测试").Body, "separator trimmed");
            Assert.Equal("codex", ChatTargets.Parse("＠GPT 写个脚本").Target.Id, "full-width @ and alias");
            Assert.Equal("deepseek", ChatTargets.Parse("@dsh hi").Target.Id, "alias");
            Assert.Equal("第一行\n第二行", ChatTargets.Parse("@Codex 第一行\n第二行").Body, "multi-line body kept");
        }

        public static void TestNeverGuessesTarget()
        {
            Assert.True(!ChatTargets.Parse("帮我看看").Ok, "no @ -> asks, no guess");
            Assert.True(ChatTargets.Parse("帮我看看").Error.Contains("@Claude"), "lists choices");
            Assert.True(!ChatTargets.Parse("@Copilot 你好").Ok && ChatTargets.Parse("@Copilot 你好").Error.Contains("Copilot"), "unknown name");
            Assert.True(!ChatTargets.Parse("@Claude").Ok, "empty body");
            Assert.True(!ChatTargets.Parse("@ 你好").Ok, "missing name");
            Assert.True(!ChatTargets.Parse("   ").Ok, "empty");
            Assert.True(!ChatTargets.Parse("@Claudex 你好").Ok, "no fuzzy match");
        }

        public static void TestLeadingTargetForReaction()
        {
            Assert.Equal(null, ChatTargets.LeadingTarget("@Cod"), "still typing the name: no reaction yet");
            Assert.Equal("codex", ChatTargets.LeadingTarget("@Codex ").Id, "name finished");
            Assert.Equal("antigravity", ChatTargets.LeadingTarget("＠agy，看看").Id, "alias and full-width");
            Assert.Equal(null, ChatTargets.LeadingTarget("@nobody hi"), "unknown name");
            Assert.Equal(null, ChatTargets.LeadingTarget("hi @Codex "), "only a leading mention counts");
        }

        public static void TestSpeechText()
        {
            var s = SpeechText.Clean("## 结果\n**好了**，改了 `a.cs`：\n```cs\nint x = 1;\n```\n\n\n\n- 第一点");
            Assert.True(s.StartsWith("结果\n好了，改了 a.cs："), "markdown marks dropped: " + s);
            Assert.True(s.Contains(SpeechText.CodeNote) && !s.Contains("int x"), "code stays in the dialog");
            Assert.True(s.EndsWith("· 第一点") && !s.Contains("\n\n\n"), "lists and blank lines");
            Assert.Equal("", SpeechText.Clean(null), "null");
            Assert.Equal(6000, SpeechText.StayMs("你好"), "short replies stay 6 s");
            Assert.Equal(25000, SpeechText.StayMs(new string('x', 2000)), "long ones at most 25 s");
        }

        public static void TestCompletion()
        {
            Assert.Equal("Antigravity", ChatTargets.Complete("an").Single().Display, "prefix");
            Assert.True(ChatTargets.Complete("").Count == 5, "all on bare @");
            Assert.Equal("Codex", ChatTargets.Complete("gp").Single().Display, "alias prefix");
            int at;
            Assert.Equal("cl", ChatTargets.MentionAt("hi @cl", 6, out at), "mention under caret");
            Assert.Equal(3, at, "@ position");
            Assert.True(ChatTargets.MentionAt("@claude hi", 10, out at) == null, "after the space: no completion");
            Assert.True(ChatTargets.MentionAt("mail@x", 6, out at) == null, "@ inside a word is not a mention");
        }
    }

    public static class ConnectorParseTests
    {
        public static void TestClaudeStreamJson()
        {
            // Shapes recorded from claude 2.1.345 -p --output-format stream-json --verbose on this machine.
            var init = ClaudeStream.Parse("{\"type\":\"system\",\"subtype\":\"init\",\"cwd\":\"C:\\\\x\",\"session_id\":\"3153394a-93b9\",\"model\":\"claude-opus-5\",\"tools\":[]}");
            Assert.Equal(ConnKind.Session, init[0].Kind, "session first");
            Assert.Equal("3153394a-93b9", init[0].Text, "session id");
            Assert.True(init.Any(e => e.Kind == ConnKind.Thinking), "thinking once the agent started");
            var hookLine = ClaudeStream.Parse("{\"type\":\"system\",\"subtype\":\"hook_started\",\"session_id\":\"x\"}");
            Assert.Equal(0, hookLine.Count, "hook noise ignored");
            var msg = ClaudeStream.Parse("{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"你好\"},{\"type\":\"tool_use\",\"name\":\"Bash\",\"input\":{}}]},\"session_id\":\"x\"}");
            Assert.Equal("你好", msg[0].Text, "text");
            Assert.Equal(ConnKind.Working, msg[1].Kind, "tool -> working");
            var auth = ClaudeStream.Parse("{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"Not logged in · Please run /login\"}]},\"error\":\"authentication_failed\",\"api_error\":\"no_credential\"}");
            Assert.Equal(ConnKind.AuthError, auth.Single().Kind, "auth failure recognised (not shown as a reply)");
            Assert.Equal(ConnKind.Done, ClaudeStream.Parse("{\"type\":\"result\",\"subtype\":\"success\",\"is_error\":false,\"result\":\"hi\"}").Single().Kind, "done");
            Assert.Equal(ConnKind.Error, ClaudeStream.Parse("{\"type\":\"result\",\"subtype\":\"error_max_turns\",\"is_error\":true}").Single().Kind, "error");
            Assert.Equal(ConnKind.AuthError, ClaudeStream.Parse("{\"type\":\"result\",\"is_error\":true,\"api_error\":\"no_credential\",\"result\":\"Not logged in\"}").Single().Kind, "auth result");
            Assert.Equal(0, ClaudeStream.Parse("garbage").Count, "garbage");
        }

        public static void TestCodexModelFallback()
        {
            // Recorded on this machine: config.toml named a model the ChatGPT account cannot use.
            Assert.True(CodexModels.IsModelUnsupported("The 'gpt-6.1-sol' model is not supported when using Codex with a ChatGPT account."), "recognised");
            Assert.True(!CodexModels.IsModelUnsupported("stream disconnected"), "other errors are not");
            Assert.True(!CodexModels.IsModelUnsupported(null), "null");
            var list = Json.ParseObject("{\"data\":[{\"id\":\"h\",\"model\":\"hidden-one\",\"hidden\":true},{\"id\":\"a\",\"model\":\"gpt-a\"},{\"id\":\"b\",\"model\":\"gpt-b\",\"isDefault\":true}]}");
            Assert.Equal("gpt-b", CodexModels.PickDefault(list), "default model wins");
            Assert.Equal("gpt-a", CodexModels.PickDefault(Json.ParseObject("{\"data\":[{\"model\":\"x\",\"hidden\":true},{\"model\":\"gpt-a\"}]}")), "else first visible");
            Assert.Equal(null, CodexModels.PickDefault(Json.ParseObject("{\"data\":[]}")), "none");
        }

        public static void TestDshHeadlessJson()
        {
            // Recorded from dsh --profile headless --json on this machine.
            Assert.Equal("session-ee9c", DshStream.Parse("{\"type\":\"session\",\"sessionId\":\"session-ee9c\",\"cwd\":\"C:\\\\x\"}").Single().Text, "session");
            Assert.Equal(ConnKind.Thinking, DshStream.Parse("{\"type\":\"status\",\"phase\":\"turn_start\",\"turn\":1}").Single().Kind, "turn start");
            var auth = DshStream.Parse("{\"type\":\"status\",\"phase\":\"turn_end\",\"turn\":1,\"reason\":{\"kind\":\"error\",\"error\":{\"message\":\"no API key\",\"code\":\"MISSING_CREDENTIAL\"}}}");
            Assert.Equal(ConnKind.AuthError, auth.Single().Kind, "missing key = auth error");
            Assert.Equal(ConnKind.Error, DshStream.Parse("{\"type\":\"status\",\"phase\":\"turn_end\",\"reason\":{\"kind\":\"error\",\"error\":{\"message\":\"boom\"}}}").Single().Kind, "other error");
            Assert.Equal(0, DshStream.Parse("{\"type\":\"status\",\"phase\":\"turn_end\",\"reason\":{\"kind\":\"completed\"}}").Count, "completed: the reply still follows, Done comes when dsh exits");
            Assert.Equal("你好", DshStream.Parse("{\"type\":\"final\",\"text\":\"你好\"}").Single().Text, "final text");
            Assert.Equal(0, DshStream.Parse("{\"type\":\"final\",\"text\":\"\"}").Count, "empty final ignored");
        }

        public static void TestAcpUpdates()
        {
            // Recorded from agy 1.5.31 acp on this machine.
            var chunk = AcpUpdates.Parse(Json.ParseObject("{\"sessionUpdate\":\"agent_message_chunk\",\"content\":{\"type\":\"text\",\"text\":\"你好\"},\"messageId\":\"step-1\"}"));
            Assert.Equal(ConnKind.TextDelta, chunk.Single().Kind, "chunk");
            Assert.Equal("你好", chunk.Single().Text, "text");
            Assert.Equal(ConnKind.Working, AcpUpdates.Parse(Json.ParseObject("{\"sessionUpdate\":\"tool_call\",\"toolCallId\":\"1\",\"title\":\"Run tests\",\"kind\":\"execute\"}")).Single().Kind, "tool call");
            Assert.Equal(0, AcpUpdates.Parse(Json.ParseObject("{\"sessionUpdate\":\"usage_update\",\"used\":0}")).Count, "usage ignored");
            Assert.Equal(ConnKind.Done, AcpUpdates.FromStopReason("end_turn").Kind, "end_turn");
            Assert.Equal(ConnKind.Cancelled, AcpUpdates.FromStopReason("cancelled").Kind, "cancelled");
            string allow, reject;
            AcpUpdates.PermissionOptions(Json.ParseObject("{\"options\":[{\"optionId\":\"a2\",\"kind\":\"allow_always\"},{\"optionId\":\"a1\",\"kind\":\"allow_once\"},{\"optionId\":\"r1\",\"kind\":\"reject_once\"}]}"), out allow, out reject);
            Assert.Equal("a1", allow, "only a one-time allow is ever chosen");
            Assert.Equal("r1", reject, "reject once");
            AcpUpdates.PermissionOptions(Json.ParseObject("{\"options\":[{\"optionId\":\"a2\",\"kind\":\"allow_always\"}]}"), out allow, out reject);
            Assert.True(allow == null, "never grants 'always' on the user's behalf");
        }

        public static void TestPetStatesOnlyFromAgentEvents()
        {
            Assert.True(new ConnEvent(ConnKind.Session, "x").PetKind == null, "session id alone is not 'started'");
            Assert.True(new ConnEvent(ConnKind.Model, "m").PetKind == null, "model alone");
            Assert.Equal(EventKind.Waiting, new ConnEvent(ConnKind.Permission).PetKind.Value, "permission -> waiting");
            Assert.Equal(EventKind.Done, new ConnEvent(ConnKind.Done).PetKind.Value, "done");
            Assert.Equal(EventKind.Error, new ConnEvent(ConnKind.AuthError).PetKind.Value, "auth -> error");
            Assert.Equal(EventKind.Idle, new ConnEvent(ConnKind.Cancelled).PetKind.Value, "cancel -> idle");
        }

        public static void TestApproveToolForClaude()
        {
            string asked = null;
            var s = new McpApproveServer((tool, summary) => { asked = summary; return tool == "Bash"; });
            Assert.True(s.Handle("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}").Contains("approve"), "tool listed");
            var allow = s.Handle("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"approve\",\"arguments\":{\"tool_name\":\"Bash\",\"input\":{\"command\":\"npm test\"},\"tool_use_id\":\"t1\"}}}");
            Assert.Equal("Bash：npm test", asked, "user sees what it wants to do");
            var text = Json.Str((Json.Arr(Json.Obj(Json.ParseObject(allow), "result"), "content")[0] as Dictionary<string, object>), "text", "");
            var decision = Json.ParseObject(text);
            Assert.Equal("allow", Json.Str(decision, "behavior", null), "allow");
            Assert.Equal("npm test", Json.Str(Json.Obj(decision, "updatedInput"), "command", null), "input passed back unchanged");
            var deny = s.Handle("{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"approve\",\"arguments\":{\"tool_name\":\"Write\",\"input\":{\"file_path\":\"C:/a.txt\"}}}}");
            Assert.True(deny.Contains("deny"), "deny");
        }
    }

    public static class ChatStoreTests
    {
        public static void TestSaveRestoreAndClear()
        {
            var dir = Path.Combine(Path.GetTempPath(), "agentpet-chat-" + Guid.NewGuid().ToString("N"));
            var path = Path.Combine(dir, "history.json");
            try
            {
                var s = new ChatStore(path);
                var when = new DateTime(2026, 12, 15, 15, 40, 0, DateTimeKind.Local);
                s.Log.Entries.Add(new ChatEntry { Kind = "user", Target = "claude", Text = "你好", State = "done", Time = when });
                s.Log.Sessions["claude"] = new ChatSessionRef { SessionId = "sess-1", WorkDir = "E:\\x", Updated = DateTime.Now };
                s.Save();
                var t = new ChatStore(path);
                t.Load();
                Assert.Equal("你好", t.Log.Entries.Single().Text, "entry restored");
                Assert.Equal("sess-1", t.Log.Sessions["claude"].SessionId, "session restored");
                Assert.Equal("15:40", t.Log.Entries.Single().Time.ToString("HH:mm"), "time shown in local time after restore");
                for (int i = 0; i < ChatStore.MaxEntries + 50; i++) t.Log.Entries.Add(new ChatEntry { Kind = "note", Text = "n" + i });
                t.Save();
                Assert.Equal(ChatStore.MaxEntries, t.Log.Entries.Count, "capped");
                t.Clear();
                Assert.True(!File.Exists(path), "clear deletes the file");
                Assert.Equal(0, t.Log.Sessions.Count, "and forgets sessions");
                File.WriteAllText(path.Replace("history.json", "x.json"), "{broken");
                var u = new ChatStore(path.Replace("history.json", "x.json"));
                u.Load();
                Assert.Equal(0, u.Log.Entries.Count, "corrupt file -> empty log, no crash");
            }
            finally { try { Directory.Delete(dir, true); } catch (Exception) { } }
        }
    }
}

using System;
using System.Linq;
using AgentPet.Core;

namespace AgentPet.Tests
{
    public static class TaskHostTests
    {
        private static readonly DateTime T0 = new DateTime(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);

        public static void TestBookMergesStreamedTextAndEndsTurn()
        {
            var b = new TaskBook();
            Assert.Equal(null, b.Add("codex", new ConnEvent(ConnKind.Thinking), T0), "no turn open yet");
            b.Begin("codex", "t1");
            b.Add("codex", new ConnEvent(ConnKind.Session, "th-9"), T0);
            b.Add("codex", new ConnEvent(ConnKind.TextDelta, "你", "i1"), T0);
            b.Add("codex", new ConnEvent(ConnKind.TextDelta, "好", "i1"), T0);
            b.Add("codex", new ConnEvent(ConnKind.TextDelta, "!", "i2"), T0);
            Assert.True(b.AnyRunning, "running");
            Assert.Equal("t1", b.Add("codex", new ConnEvent(ConnKind.Done), T0), "turn id");
            Assert.True(!b.AnyRunning, "finished");
            var t = b.Snapshot().Single();
            Assert.Equal("th-9", t.Session, "session kept");
            Assert.True(t.Finished, "finished flag");
            var deltas = t.Events.Where(e => e.Kind == ConnKind.TextDelta).ToList();
            Assert.Equal(2, deltas.Count, "deltas of one item merged");
            Assert.Equal("你好", deltas[0].Text, "merged text");
            Assert.Equal(null, b.Add("codex", new ConnEvent(ConnKind.Text, "late"), T0), "nothing after the end");
        }

        public static void TestAnsweredPermissionIsNotAskedAgain()
        {
            var b = new TaskBook();
            b.Begin("claude", "t1");
            b.Add("claude", new ConnEvent(ConnKind.Permission, "运行命令", "p1"), T0);
            b.Add("claude", new ConnEvent(ConnKind.PermissionResolved, "允许", "p1"), T0);
            b.Add("claude", new ConnEvent(ConnKind.Permission, "修改文件", "p2"), T0);
            var ev = b.Snapshot().Single().Events;
            Assert.True(!ev.Any(e => e.Kind == ConnKind.Permission && e.Id == "p1"), "answered one dropped");
            Assert.True(ev.Any(e => e.Kind == ConnKind.Permission && e.Id == "p2"), "open one kept");
        }

        public static void TestAckDropsOnlyThatFinishedTurn()
        {
            var b = new TaskBook();
            b.Begin("deepseek", "t1");
            b.Ack("deepseek", "t1");
            Assert.Equal(1, b.Snapshot().Count, "running turn not dropped by ack");
            b.Add("deepseek", new ConnEvent(ConnKind.Done), T0);
            Assert.True(b.AnyUnshown(T0.AddHours(1), TimeSpan.FromHours(24)), "unshown result keeps the host alive");
            Assert.True(!b.AnyUnshown(T0.AddHours(25), TimeSpan.FromHours(24)), "not forever");
            b.Ack("deepseek", "other");
            Assert.Equal(1, b.Snapshot().Count, "other turn id ignored");
            b.Ack("deepseek", "t1");
            Assert.Equal(0, b.Snapshot().Count, "acked");
        }

        public static void TestNewTurnReplacesOld()
        {
            var b = new TaskBook();
            b.Begin("codex", "t1");
            b.Add("codex", new ConnEvent(ConnKind.Done), T0);
            b.Begin("codex", "t2");
            var t = b.Snapshot().Single();
            Assert.Equal("t2", t.TurnId, "latest turn");
            Assert.Equal(0, t.Events.Count, "fresh");
        }

        public static void TestWireRoundTripAndKey()
        {
            var e = new ConnEvent(ConnKind.Permission, "运行命令：dir", "p7");
            var back = TaskWire.ToEvent(AgentPet.Core.Json.ParseObject(TaskWire.Line(TaskWire.EventObj(e))));
            Assert.Equal(ConnKind.Permission, back.Kind, "kind");
            Assert.Equal("运行命令：dir", back.Text, "text");
            Assert.Equal("p7", back.Id, "id");
            Assert.Equal(TaskWire.KeyFor(@"C:\A\settings.json"), TaskWire.KeyFor(@"c:\a\SETTINGS.json"), "key ignores case");
            Assert.True(TaskWire.KeyFor(@"C:\A\settings.json") != TaskWire.KeyFor(@"C:\B\settings.json"), "test pets get their own host");
        }
    }
}

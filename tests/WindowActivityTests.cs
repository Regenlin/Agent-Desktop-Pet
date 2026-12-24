using System;
using AgentPet.Core;

namespace AgentPet.Tests
{
    public static class WindowActivityTests
    {
        private const string Btn = "cds-btn group/btn", Link = "cds-reset cds-text-link inline";

        public static void TestMarksAreClaudesOwnStopButtonAndBusyThreadChips()
        {
            Assert.True(RunningMarks.IsMark("停止", Btn), "stop button");
            Assert.True(RunningMarks.IsMark("Stop", Btn), "English stop button");
            Assert.True(RunningMarks.IsMark("修复某个问题 正在处理", Link), "busy thread chip");
            Assert.True(!RunningMarks.IsMark("停止", "my-timer-button"), "a page's own stop button");
            Assert.True(!RunningMarks.IsMark("发送", Btn), "send button");
            Assert.True(!RunningMarks.IsMark("显示 您说：为什么停止 的消息操作", Btn), "message text that mentions it");
            Assert.True(!RunningMarks.IsMark("为什么 正在处理", "sr-only"), "not a thread chip");
            Assert.True(!RunningMarks.IsMark(null, Btn) && !RunningMarks.IsMark("停止", null), "missing values");
        }

        public static void TestTwoReadingsEachWay()
        {
            var w = new WindowActivity();
            Assert.True(w.Update(0, true, false) == null, "one reading is not enough");
            Assert.True(w.Update(2000, true, false) == EventKind.Working, "second one shows it");
            Assert.True(w.Update(4000, true, false) == null, "nothing new");
            Assert.True(w.Update(6000, false, false) == null, "one miss (page redraw)");
            Assert.True(w.Update(8000, true, false) == null && w.Showing, "still showing");
            w.Update(10000, false, false);
            Assert.True(w.Update(12000, false, false) == EventKind.SessionEnd, "gone twice: ends, never 'done'");
            Assert.True(w.Update(14000, false, false) == null, "ends once");
        }

        public static void TestLongRunIsRefreshedSoItNeverGoesStale()
        {
            var w = new WindowActivity(); var b = new StatusBoard(); var t0 = DateTime.UtcNow;
            for (int s = 0; s <= 1800; s += 2)
            {
                var k = w.Update(s * 1000L, true, false);
                if (k != null) b.Apply(k.Value, WindowActivity.Session, t0.AddSeconds(s), false);
            }
            Assert.Equal(PetStatus.Working, b.Effective(t0.AddSeconds(1800)), "still working after 30 minutes");
        }

        public static void TestHooksWinAndTheirDoneStaysVisible()
        {
            var w = new WindowActivity(); var b = new StatusBoard(); var t = DateTime.UtcNow;
            w.Update(0, true, false);
            b.Apply(w.Update(2000, true, false).Value, WindowActivity.Session, t, false);
            Assert.True(!b.BusyOrRecent(WindowActivity.Session, t, WindowActivity.HookGrace), "its own session doesn't count");
            b.Apply(EventKind.Working, "local", t.AddSeconds(3), false);
            Assert.True(b.BusyOrRecent(WindowActivity.Session, t.AddSeconds(3), WindowActivity.HookGrace), "a hook session works");
            b.Apply(w.Update(4000, true, true).Value, WindowActivity.Session, t.AddSeconds(4), false);
            b.Apply(EventKind.Done, "local", t.AddSeconds(5), false);
            Assert.True(w.Update(6000, true, b.BusyOrRecent(WindowActivity.Session, t.AddSeconds(6), WindowActivity.HookGrace)) == null, "mark lingers");
            Assert.Equal(PetStatus.Done, b.Effective(t.AddSeconds(6)), "done is shown");
            Assert.True(!b.BusyOrRecent(WindowActivity.Session, t.AddSeconds(16), WindowActivity.HookGrace), "quiet again");
            Assert.True(w.Update(16000, true, false) == EventKind.Working, "other (cloud) work still going: shown again");
        }

        public static void TestQuietLocalToolIsCoveredByTheMark()
        {
            var b = new StatusBoard(); var t = DateTime.UtcNow;
            b.Apply(EventKind.Working, "local", t, false);
            Assert.True(!b.BusyOrRecent(WindowActivity.Session, t.AddMinutes(11), WindowActivity.HookGrace), "10 min without events: the mark may take over");
        }
    }
}

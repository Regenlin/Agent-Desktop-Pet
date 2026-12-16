using System;
using System.Collections.Generic;
using System.Linq;

namespace AgentPet.Core
{
    /// <summary>
    /// “还有新任务吗？”: when an agent has had nothing from you for a long while, her character @s you in the chat dialog.
    /// Pure decision logic. Rules:
    /// - only agents the dialog can actually reach (connected) whose character is on the desktop, and not busy;
    /// - quiet for at least <see cref="IntervalMinutes"/> since your last message to her (or since the pet started);
    /// - once per quiet spell: after asking she waits for you, and only asks again after <see cref="RepeatFactor"/>× the interval;
    /// - only while you are at the computer (recent keyboard/mouse input), and at most one ask every <see cref="GapMinutes"/>
    ///   across all characters, so they don't all ask at once.
    /// </summary>
    public class NudgePlanner
    {
        public int IntervalMinutes = 60;
        public int RepeatFactor = 3;
        public int GapMinutes = 5;
        public int PresentWithinSeconds = 120;

        public class Candidate
        {
            public string Id;
            public bool Reachable, HasCharacter, Busy;
            public DateTime LastFromUser;     // last message you sent her (or when the pet started)
            public DateTime? LastNudge;       // when she last asked
        }

        private DateTime _lastAny = DateTime.MinValue;

        public string Pick(IEnumerable<Candidate> candidates, DateTime now, double userIdleSeconds)
        {
            if (IntervalMinutes <= 0 || userIdleSeconds > PresentWithinSeconds) return null;
            if ((now - _lastAny).TotalMinutes < GapMinutes) return null;
            var interval = TimeSpan.FromMinutes(IntervalMinutes);
            var due = (candidates ?? Enumerable.Empty<Candidate>())
                .Where(c => c.Reachable && c.HasCharacter && !c.Busy)
                .Where(c => now - c.LastFromUser >= interval)
                .Where(c => c.LastNudge == null || c.LastNudge.Value < c.LastFromUser || now - c.LastNudge.Value >= TimeSpan.FromTicks(interval.Ticks * RepeatFactor))
                .OrderBy(c => c.LastNudge ?? c.LastFromUser)   // the one who has waited longest
                .FirstOrDefault();
            if (due == null) return null;
            _lastAny = now;
            return due.Id;
        }

        private static readonly Dictionary<string, string[]> LinesFor = new Dictionary<string, string[]>
        {
            { "claude", new[] { "好一阵子没收到任务了呢，还有什么想让我做的吗？", "我已经准备好啦，有新的任务可以交给我哦～", "最近好安静……要不要一起做点什么？" } },
            { "codex", new[] { "好久没给我派活啦，还有新的任务吗？", "代码写完了吗？有要我帮忙的就说一声～", "我闲得想画画了……有新任务吗？" } },
            { "deepseek", new[] { "饭都吃完了，还有新的任务吗？", "好久没动脑子了，有什么要我帮忙的吗？", "我在这儿等你好久啦～还有活要干吗？" } },
            { "antigravity", new[] { "星图都看完一圈了，还有新的任务吗？", "要不要再交给我一个项目？我随时可以开工～", "好安静呀……还有什么需要我做的吗？" } },
        };

        public static string Line(string id, Random rng)
        {
            string[] pool;
            if (!LinesFor.TryGetValue(id ?? "", out pool)) pool = new[] { "好久没收到任务了，还有新的任务吗？" };
            return pool[(rng ?? new Random()).Next(pool.Length)];
        }
    }
}

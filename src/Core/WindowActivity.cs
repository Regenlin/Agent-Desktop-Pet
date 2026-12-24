using System;
using System.Collections.Generic;

namespace AgentPet.Core
{
    /// <summary>
    /// The "running" marks in the Claude desktop window: the stop button of the open conversation, and the
    /// "… 正在处理" thread chips in a project chat. They also show for work that runs in the cloud, which never
    /// reaches this PC's hooks. Only buttons are looked at; a name is compared here and dropped, never kept or logged.
    /// </summary>
    public static class RunningMarks
    {
        private static readonly HashSet<string> Stop = new HashSet<string> { "停止", "Stop" };
        private const string BusySuffix = " 正在处理";

        public static bool IsMark(string buttonName, string className)
        {
            if (string.IsNullOrEmpty(buttonName) || string.IsNullOrEmpty(className)) return false;
            // Claude's own controls only: a page or preview shown inside the window may have a "Stop" button too.
            if (Stop.Contains(buttonName)) return className.Contains("cds-btn");
            return buttonName.EndsWith(BusySuffix, StringComparison.Ordinal) && className.Contains("cds-text-link");
        }
    }

    /// <summary>
    /// Turns repeated readings of the marks into status events for one board session. Two equal readings in a row
    /// are needed either way. While the agent's own hooks report something (or just did), they win: they know
    /// more (waiting, done, error), and the mark of the same local task must not hide its "done".
    /// The mark going away can also mean "you opened another page", so it ends quietly, never as "done".
    /// </summary>
    public class WindowActivity
    {
        public const string Session = "claude-window";
        /// <summary>Silence after the last hook event before the window's mark counts.</summary>
        public static readonly TimeSpan HookGrace = TimeSpan.FromSeconds(10);
        public const int RefreshMs = 30000;   // keeps a long run from going stale on the board

        private int _on, _off;
        private bool _seen;
        private long _sentMs;

        public bool Showing { get; private set; }

        /// <param name="mark">A mark is visible (false also when the window is closed, minimised or can't be read).</param>
        /// <param name="hooksSpeak">A session reported by hooks is active or was within <see cref="HookGrace"/>.</param>
        /// <returns>Working to show / keep showing it, SessionEnd to stop, null for nothing.</returns>
        public EventKind? Update(long nowMs, bool mark, bool hooksSpeak)
        {
            if (mark) { _on++; _off = 0; if (_on >= 2) _seen = true; }
            else { _off++; _on = 0; if (_off >= 2) _seen = false; }
            bool show = _seen && !hooksSpeak;
            if (show && (!Showing || nowMs - _sentMs >= RefreshMs)) { Showing = true; _sentMs = nowMs; return EventKind.Working; }
            if (!show && Showing) { Showing = false; return EventKind.SessionEnd; }
            return null;
        }
    }
}

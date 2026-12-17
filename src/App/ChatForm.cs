using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using AgentPet.Core;

namespace AgentPet.App
{
    /// <summary>
    /// Desktop chat: "@角色 消息" goes to exactly that agent through its official local connection.
    /// Shows replies, progress, confirmations, completion and errors. Conversation text stays in this window and
    /// (if enabled) in %APPDATA%\AgentDesktopPet\chat\history.json; it never reaches pet.log or the event pipe.
    /// </summary>
    internal class ChatForm : Form
    {
        private class Turn
        {
            public ChatTarget Target;
            public Panel UserCard;
            public Label UserState;
            public LinkLabel Stop;
            public Label AgentText;
            public StringBuilder Reply = new StringBuilder();
            public ChatEntry UserEntry, AgentEntry;
            public string LastTool;
            public bool BreakBeforeNext;   // after a note from the connector
            public bool NewCardNext;       // after a confirmation card: keep the order readable
            public bool UsedBubble;        // some of the reply was said in the bubble over her head
            public TypingAnim Typing;      // her typing animation while the task runs (instead of progress text)
        }

        /// <summary>The character's "working" animation for a target (null if none): shown in the card while she works.</summary>
        public Func<ChatTarget, AnimationInfo> WorkingAnimation;
        private readonly Dictionary<string, TypingFrames> _typingFrames = new Dictionary<string, TypingFrames>();   // anim key → frames

        internal class TypingFrames { public Bitmap[] Frames; public int[] Durations; public bool Loading; }

        /// <summary>A small looping picture: her typing frames, drawn at the dialog's DPI.</summary>
        internal class TypingAnim : Control
        {
            private TypingFrames _f;
            private int _i;
            private readonly System.Windows.Forms.Timer _t = new System.Windows.Forms.Timer();
            public TypingAnim(int px)
            {
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
                BackColor = Color.Transparent;
                Size = new Size(px, px);
                Margin = new Padding(0, 0, 6, 0);
                Visible = false;
                _t.Tick += (s, e) => { if (_f == null || _f.Frames.Length == 0) return; _i = (_i + 1) % _f.Frames.Length; _t.Interval = Math.Max(40, _f.Durations[_i]); Invalidate(); };
            }
            public string Key;
            public bool HasFrames { get { return _f != null; } }
            public void SetFrames(TypingFrames f) { _f = f; _i = 0; Invalidate(); }
            public bool Running { get { return _t.Enabled; } }
            public void Run(bool on)
            {
                Visible = on && _f != null;
                if (Visible && !_t.Enabled) { _t.Interval = Math.Max(40, _f.Durations[0]); _t.Start(); }
                if (!Visible) _t.Stop();
            }
            protected override void OnPaint(PaintEventArgs e)
            {
                if (_f == null || _f.Frames.Length == 0) return;
                e.Graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                e.Graphics.DrawImage(_f.Frames[_i % _f.Frames.Length], ClientRectangle);
            }
            protected override void Dispose(bool disposing) { if (disposing) _t.Dispose(); base.Dispose(disposing); }
        }

        /// <summary>Gives the card her typing frames once decoded (decoded once per character, off the UI thread).</summary>
        private void AttachTyping(Turn turn)
        {
            if (turn.Typing == null || turn.Typing.HasFrames || WorkingAnimation == null) return;
            AnimationInfo anim;
            try { anim = WorkingAnimation(turn.Target); } catch (Exception) { anim = null; }
            if (anim == null || anim.FrameFiles.Count == 0) return;
            var key = anim.CharacterId + "/" + anim.State;
            turn.Typing.Key = key;
            TypingFrames f;
            if (_typingFrames.TryGetValue(key, out f))
            {
                if (!f.Loading) { turn.Typing.SetFrames(f); ShowTyping(turn); }
                return;
            }
            f = new TypingFrames { Loading = true };
            _typingFrames[key] = f;
            int px = turn.Typing.Width;
            var files = anim.FrameFiles.ToArray();
            var durs = Enumerable.Range(0, files.Length).Select(i => i < anim.FrameDurationsMs.Count ? anim.FrameDurationsMs[i] : 100).ToArray();
            ThreadPool.QueueUserWorkItem(_ =>
            {
                Bitmap[] frames = null;
                try
                {
                    frames = files.Select(file =>
                    {
                        using (var ms = new MemoryStream(File.ReadAllBytes(file)))
                        using (var src = new Bitmap(ms))
                        {
                            var dst = new Bitmap(px, px, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                            using (var g = Graphics.FromImage(dst))
                            {
                                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                                g.DrawImage(src, new Rectangle(0, 0, px, px));
                            }
                            return dst;
                        }
                    }).ToArray();
                }
                catch (Exception ex) { Log.Error("chat typing frames: " + ex.Message); }
                if (!IsHandleCreated || IsDisposed) return;
                BeginInvoke((Action)(() =>
                {
                    if (frames == null) { _typingFrames.Remove(key); return; }
                    f.Frames = frames; f.Durations = durs; f.Loading = false;
                    foreach (var t in _turns.Values.Where(x => x.Typing != null && !x.Typing.HasFrames && x.Typing.Key == key)) { t.Typing.SetFrames(f); ShowTyping(t); }
                }));
            });
        }

        private void ShowTyping(Turn t)
        {
            bool on = t.UserEntry.State == "running" && t.Typing.HasFrames;
            bool was = t.Typing.Running;
            t.Typing.Run(on);
            t.UserState.Visible = !on;
            if (on && !was && _turns.ContainsValue(t)) ScrollToEnd();   // the card grew: keep her in view
        }

        /// <summary>A target was @-mentioned: sent=false while typing ("？"), true when the message went out ("！").</summary>
        public event Action<ChatTarget, string, bool> Mention;
        /// <summary>Says (text) or stops saying (null) a reply over the character's head; false when nobody can.</summary>
        public Func<ChatTarget, string, string, string, bool, bool> Speak;
        private string _lastMentionId;
        private bool _recheckOnActivate;

        private string ModelFor(AgentConnector conn) { return conn.Target.Id == "antigravity" ? conn.Model : null; }

        private bool BubbleMode { get { return !_settings.ChatRepliesInDialog && Speak != null; } }

        private bool Say(AgentConnector conn, string text, bool final)
        {
            if (!BubbleMode) return false;
            try { return Speak(conn.Target, conn.SessionId, ModelFor(conn), text, final); } catch (Exception) { return false; }
        }

        private void CheckMention()
        {
            var t = ChatTargets.LeadingTarget(_input.Text);
            if (t == null) { _lastMentionId = null; return; }
            if (t.Id == _lastMentionId) return;
            _lastMentionId = t.Id;
            var h = Mention;
            if (h != null) h(t, ModelFor(_conns[t.Id]), false);
        }

        private readonly PetSettings _settings;
        private readonly Action _saveSettings;
        private readonly ChatStore _store;
        private readonly Dictionary<string, AgentConnector> _conns = new Dictionary<string, AgentConnector>();
        private readonly Dictionary<string, ConnStatus> _status = new Dictionary<string, ConnStatus>();
        private readonly Dictionary<string, Turn> _turns = new Dictionary<string, Turn>();

        private readonly FlowLayoutPanel _list;
        private readonly TextBox _input;
        private readonly ListBox _complete;
        private readonly TextBox _dir;
        private readonly FlowLayoutPanel _statusBar;
        private readonly Button _send;
        private readonly Font _font = new Font("Microsoft YaHei UI", 10f);
        private readonly Font _small = new Font("Microsoft YaHei UI", 8.5f);
        private readonly Font _bold = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);

        /// <summary>A connector reported a real state for (target, session, model). The pet shows it.</summary>
        public event Action<ChatTarget, string, string, EventKind> PetState;

        private readonly TaskHostClient _host;   // 任务托管; null = tasks run inside the pet
        private readonly Label _busyBanner;
        private readonly Dictionary<string, Turn> _deferred = new Dictionary<string, Turn>();       // unfinished at last exit: waiting for the host
        private readonly Dictionary<string, List<ChatEntry>> _deferredReplies = new Dictionary<string, List<ChatEntry>>();
        private System.Windows.Forms.Timer _deferTimer;

        public ChatForm(PetSettings settings, Action saveSettings, ChatStore store, string taskHostKey = null, string logDir = null)
        {
            _settings = settings;
            _saveSettings = saveSettings;
            _store = store;
            if (taskHostKey != null && TaskHostClient.Available)
            {
                _host = new TaskHostClient(taskHostKey, logDir ?? Path.GetTempPath());
                _host.Snapshot += OnHostSnapshot;
                _host.Event += (target, turnId, e) => { var h = HostedFor(target); if (h != null) h.FromHost(turnId, e); };
                _host.Disconnected += () => { foreach (var h in _conns.Values.OfType<HostedConnector>()) h.HostLost(); };
            }
            Text = "date and ai · 对话";
            Font = _font;
            AutoScaleMode = AutoScaleMode.Dpi;
            StartPosition = FormStartPosition.Manual;
            var wa = Screen.PrimaryScreen.WorkingArea;
            Size = new Size(Math.Min(720, wa.Width - 40), Math.Min(860, wa.Height - 40));
            Location = new Point(wa.Right - Width - 20, wa.Bottom - Height - 20);
            MinimumSize = new Size(460, 480);
            ShowInTaskbar = true;
            KeyPreview = true;

            foreach (var local in new AgentConnector[] { new ClaudeConnector(), new CodexConnector(), new DshConnector(), new GeminiConnector(), new AntigravityConnector() })
            {
                var c = _host != null && !(local is GeminiConnector) ? new HostedConnector(local, _host) : local;
                _conns[c.Target.Id] = c;
                c.Event += (conn, e) => { if (IsHandleCreated && !IsDisposed) BeginInvoke((Action)(() => OnConnEvent(conn, e))); };
            }

            var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Padding = new Padding(8) };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));   // never wider than the window
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Controls.Add(root);

            // Row 0: working folder + session buttons
            var top = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Margin = new Padding(0) };
            top.Controls.Add(new Label { Text = "工作文件夹", AutoSize = true, Margin = new Padding(0, 7, 4, 0) });
            _dir = new TextBox { ReadOnly = true, Width = 240, Text = _settings.ChatWorkDir };
            top.Controls.Add(_dir);
            var pick = new Button { Text = "更改…", AutoSize = true };
            pick.Click += (s, e) => PickDir();
            top.Controls.Add(pick);
            var fresh = new Button { Text = "新会话", AutoSize = true };
            fresh.Click += (s, e) => NewSessions();
            top.Controls.Add(fresh);
            var clear = new Button { Text = "清除记录", AutoSize = true };
            clear.Click += (s, e) => ClearHistory();
            top.Controls.Add(clear);
            root.Controls.Add(top, 0, 0);

            // Row 1: who can be reached
            _statusBar = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Margin = new Padding(0, 4, 0, 4) };
            root.Controls.Add(_statusBar, 0, 1);

            // Row 2: conversation
            _list = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, BackColor = Color.FromArgb(246, 247, 250), BorderStyle = BorderStyle.FixedSingle };
            _list.Resize += (s, e) => Relayout();
            root.Controls.Add(_list, 0, 2);

            // Row 3: while a task runs — please keep this window open
            _busyBanner = new Label
            {
                AutoSize = true, Visible = false, Dock = DockStyle.Fill, Font = _small, UseMnemonic = false,
                ForeColor = Color.FromArgb(138, 74, 0), BackColor = Color.FromArgb(255, 240, 200),
                Padding = new Padding(8, 5, 8, 5), Margin = new Padding(0, 6, 0, 0)
            };
            root.Controls.Add(_busyBanner, 0, 3);

            // Row 4: input
            var bottom = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, AutoSize = true, Margin = new Padding(0, 6, 0, 0) };
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            _input = new TextBox { Multiline = true, Height = 84, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical, AcceptsReturn = true };
            _input.KeyDown += OnInputKeyDown;
            _input.TextChanged += (s, e) => { UpdateCompletion(); CheckMention(); };
            _input.KeyUp += (s, e) => { if (e.KeyCode == Keys.Left || e.KeyCode == Keys.Right) UpdateCompletion(); };
            bottom.Controls.Add(_input, 0, 0);
            _send = new Button { Text = "发送", AutoSize = true, Dock = DockStyle.Fill };
            _send.Click += (s, e) => SendInput();
            bottom.Controls.Add(_send, 1, 0);
            var hint = new Label { Text = "@角色 消息　Enter 发送，Shift+Enter 换行。" + (_settings.ChatKeepHistory ? "记录只存在本机：" + Path.GetDirectoryName(_store.Path) : "（已关闭保存记录）"), AutoSize = false, AutoEllipsis = true, Dock = DockStyle.Fill, Height = 22, ForeColor = Color.DimGray, Font = _small };
            bottom.Controls.Add(hint, 0, 1);
            bottom.SetColumnSpan(hint, 2);
            root.Controls.Add(bottom, 0, 4);

            _complete = new ListBox { Visible = false, Font = _font, IntegralHeight = true, Height = 120, Width = 220 };
            _complete.Click += (s, e) => AcceptCompletion();
            Controls.Add(_complete);
            _complete.BringToFront();

            Activated += (s, e) => { if (_recheckOnActivate) { _recheckOnActivate = false; _status.Clear(); RefreshStatus(); } };
            FormClosing += (s, e) =>
            {
                if (e.CloseReason != CloseReason.UserClosing) return;
                e.Cancel = true;
                if (AnyBusy && !ConfirmCloseWhileBusy()) return;
                Hide();
            };
            RestoreHistory();
            RefreshStatus();
        }

        // ---------------- status of each connection ----------------
        public void RefreshStatus()
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                foreach (var c in _conns.Values)
                {
                    ConnStatus st;
                    try { st = c.Probe(); } catch (Exception ex) { st = new ConnStatus(ConnAvailability.NotInstalled, ex.Message); }
                    var conn = c;
                    if (IsHandleCreated && !IsDisposed) BeginInvoke((Action)(() => { _status[conn.Target.Id] = st; DrawStatus(); }));
                    else lock (_status) _status[conn.Target.Id] = st;
                }
            });
            DrawStatus();
        }

        private void DrawStatus()
        {
            _statusBar.SuspendLayout();
            _statusBar.Controls.Clear();
            foreach (var t in ChatTargets.All)
            {
                ConnStatus st;
                _status.TryGetValue(t.Id, out st);
                var color = st == null ? Color.Gray : st.Availability == ConnAvailability.Ready ? Color.SeaGreen : st.Availability == ConnAvailability.NotSupported ? Color.Gray : Color.DarkOrange;
                var lbl = new Label
                {
                    AutoSize = true, Font = _small, ForeColor = color, Margin = new Padding(0, 0, 10, 0),
                    Text = "@" + t.Display + " " + (st == null ? "检查中…" : st.Label) + (_conns[t.Id].Busy ? "（忙）" : "")
                };
                if (st != null) new ToolTip().SetToolTip(lbl, st.Note);
                _statusBar.Controls.Add(lbl);
                if (st != null && st.Availability == ConnAvailability.NeedsLogin && _conns[t.Id].LoginCommand() != null)
                {
                    var conn = _conns[t.Id];
                    var login = new LinkLabel { Text = "登录", AutoSize = true, Font = _small, Margin = new Padding(0, 0, 10, 0) };
                    login.LinkClicked += (s, e) =>
                    {
                        if (conn.StartLogin()) { _recheckOnActivate = true; AddNote("已打开 " + conn.Target.Display + " 的官方登录窗口。按提示在浏览器里登录，完成后回到这里，会自动重新检查。", false); }
                        else AddNote("没能打开 " + conn.Target.Display + " 的登录窗口：" + st.Note, true);
                    };
                    _statusBar.Controls.Add(login);
                }
            }
            var refresh = new LinkLabel { Text = "重新检查", AutoSize = true, Font = _small };
            refresh.LinkClicked += (s, e) => { _status.Clear(); RefreshStatus(); };
            _statusBar.Controls.Add(refresh);
            _statusBar.ResumeLayout();
            UpdateBusyBanner();
        }

        // ---------------- 任务运行中：请不要关闭对话框 ----------------
        private string BusyNames()
        {
            return string.Join("、", _conns.Values.Where(c => c.Busy).Select(c => "@" + c.Target.Display).ToArray());
        }

        /// <summary>A running task can't survive closing the pet: no task host here, or this task had to run inside the pet.</summary>
        public bool AnyRunningHere { get { return _conns.Values.Any(c => c.Busy && (!(c is HostedConnector) || ((HostedConnector)c).RunningHere)); } }

        private void UpdateBusyBanner()
        {
            if (_busyBanner == null) return;
            bool busy = AnyBusy;
            if (busy)
                _busyBanner.Text = "⚠ " + BusyNames() + " 正在跑任务：请不要关闭对话框，进度和确认请求都在这里。"
                    + (AnyRunningHere ? "这个任务在桌宠里运行，退出桌宠会中断它。" : "万一桌宠被关掉，任务会在后台继续，重新打开桌宠后自动接回结果。");
            _busyBanner.Visible = busy;
        }

        private bool ConfirmCloseWhileBusy()
        {
            var msg = BusyNames() + " 还在跑任务。\n\n建议不要关闭对话框：进度、需要你确认的操作和结果都显示在这里。\n\n仍然关闭吗？"
                + (AnyRunningHere ? "\n（关闭对话框不会中断任务，但退出桌宠会。）" : "\n（任务会继续跑，完成后角色会在头顶告诉你。）");
            return MessageBox.Show(this, msg, "任务运行中", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        }

        /// <summary>Asked by the tray's 退出 while a task runs. True = go ahead.</summary>
        public bool ConfirmExitWhileBusy()
        {
            if (!AnyBusy) return true;
            var msg = BusyNames() + " 还在跑任务。\n\n" + (AnyRunningHere
                ? "这个任务在桌宠里运行（后台任务程序不可用），退出桌宠会中断它。\n\n仍然退出吗？"
                : "退出桌宠后任务会在后台继续跑，下次打开桌宠时自动接回结果。\n\n仍然退出吗？");
            return MessageBox.Show(msg, "任务运行中", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        }

        // ---------------- 任务托管: hand back tasks that kept running while the pet was closed ----------------
        private HostedConnector HostedFor(string target)
        {
            AgentConnector c;
            return target != null && _conns.TryGetValue(target, out c) ? c as HostedConnector : null;
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (_host == null) { FinishDeferred(); return; }
            _deferTimer = new System.Windows.Forms.Timer { Interval = 15000 };
            _deferTimer.Tick += (s, a) => FinishDeferred();
            _deferTimer.Start();
            ThreadPool.QueueUserWorkItem(_ =>
            {
                bool ok = _host.EnsureConnected(10000);
                if (!ok && IsHandleCreated && !IsDisposed) BeginInvoke((Action)FinishDeferred);
            });
        }

        /// <summary>Host thread: the host's turns, before any live event. UI work is queued ahead of the replayed events.</summary>
        private void OnHostSnapshot(List<TaskHostClient.TurnSnapshot> snap)
        {
            if (!IsHandleCreated || IsDisposed) return;
            BeginInvoke((Action)(() => AttachHandedBack(snap)));
            foreach (var t in snap)
            {
                var h = HostedFor(t.Target);
                if (h == null) continue;
                if (h.Busy && h.TurnId == t.TurnId) continue;   // a reconnect while this pet still follows it
                if (!string.IsNullOrEmpty(t.Session)) h.SessionId = t.Session;
                h.Resume(t);
            }
        }

        private void AttachHandedBack(List<TaskHostClient.TurnSnapshot> snap)
        {
            foreach (var t in snap)
            {
                var target = ChatTargets.Find(t.Target);
                if (target == null || HostedFor(t.Target) == null) continue;
                Turn existing;
                if (_turns.TryGetValue(t.Target, out existing) && existing.UserEntry.TurnId == t.TurnId) continue;
                Turn turn;
                if (_deferred.TryGetValue(t.TurnId, out turn))
                {
                    _deferred.Remove(t.TurnId);
                    _deferredReplies.Remove(t.TurnId);
                    _store.Log.Entries.RemoveAll(x => x.Kind == "agent" && x.TurnId == t.TurnId);   // the replay writes it again
                }
                else
                {
                    // Sent before the pet closed, but not in the saved history (history off or cleared).
                    turn = new Turn { Target = target };
                    turn.UserEntry = new ChatEntry { Kind = "user", Target = target.Id, Text = "（桌宠关闭前发出的任务）", State = "running", Time = DateTime.Now, TurnId = t.TurnId };
                    _store.Log.Entries.Add(turn.UserEntry);
                    AddUserCard(turn, "");
                }
                _turns[t.Target] = turn;
                SetTurnState(turn, "running", t.Finished ? "桌宠关闭期间已经跑完，结果已接回" : "运行中（桌宠关闭期间一直在后台跑，已接回）");
                Log.Info("chat: task for " + t.Target + " handed back by the task host" + (t.Finished ? " (finished)" : ""));
            }
            if (snap.Count > 0)
            {
                AddNote("接回了 " + string.Join("、", snap.Select(t => { var x = ChatTargets.Find(t.Target); return "@" + (x == null ? t.Target : x.Display); }).Distinct().ToArray())
                        + " 在桌宠关闭期间继续跑的任务。", false);
                if (!Visible) Show();
            }
            FinishDeferred();
            DrawStatus();
        }

        /// <summary>Unfinished turns the host doesn't know (or no host): they were really cut off.</summary>
        private void FinishDeferred()
        {
            if (_deferTimer != null) { _deferTimer.Stop(); _deferTimer.Dispose(); _deferTimer = null; }
            if (_deferred.Count == 0) return;
            foreach (var kv in _deferred.ToList())
            {
                var turn = kv.Value;
                turn.UserEntry.State = "interrupted";
                turn.UserState.Text = StateLabel("interrupted");
                turn.Stop.Visible = false;
                List<ChatEntry> replies;
                if (_deferredReplies.TryGetValue(kv.Key, out replies))
                    foreach (var en in replies)
                    {
                        if (!_settings.ChatRepliesInDialog) AddDoneLine(turn.Target, en.Text, true, en.Time, false);
                        else AddAgentCard(turn.Target, en.Text, en.Time);
                    }
            }
            _deferred.Clear();
            _deferredReplies.Clear();
            Persist();
            AddNote("上次有消息在桌宠退出时还没完成，后台也没有接着跑，已标为“中断”。", true);
        }

        // ---------------- sending ----------------
        private void SendInput()
        {
            var text = _input.Text;
            var parsed = ChatTargets.Parse(text);
            if (!parsed.Ok) { AddNote(parsed.Error, true); return; }
            var t = parsed.Target;
            var conn = _conns[t.Id];
            ConnStatus st;
            _status.TryGetValue(t.Id, out st);
            if (st != null && st.Availability != ConnAvailability.Ready)
            {
                // Not silently dropped: kept in the box, with the reason.
                AddNote("@" + t.Display + " " + (st.Availability == ConnAvailability.NotSupported ? "暂不支持下达任务" : "尚未连接") + "：" + st.Note, true);
                return;
            }
            if (conn.Busy) { AddNote("@" + t.Display + " 还在处理上一条消息。等它完成，或点那条消息下面的“停止”。", true); return; }
            var dir = _settings.ChatWorkDir;
            if (!Directory.Exists(dir)) { AddNote("工作文件夹不存在：" + dir + "。点“更改…”选一个。", true); return; }

            _input.Clear();
            HideCompletion();
            var turn = new Turn { Target = t };
            turn.UserEntry = new ChatEntry { Kind = "user", Target = t.Id, Text = text.Trim(), State = "sent", Time = DateTime.Now, TurnId = Guid.NewGuid().ToString("N") };
            _store.Log.Entries.Add(turn.UserEntry);
            AddUserCard(turn, "已发送，等待 " + t.Display + " 回应…");
            _turns[t.Id] = turn;
            Persist();
            var mh = Mention;
            if (mh != null) mh(t, ModelFor(conn), true);
            var hosted = conn as HostedConnector;
            if (hosted != null) hosted.TurnId = turn.UserEntry.TurnId;
            try { conn.Send(parsed.Body, dir); }
            catch (Exception ex) { OnConnEvent(conn, new ConnEvent(ConnKind.Error, ex.Message)); }
            DrawStatus();
        }

        private void OnConnEvent(AgentConnector conn, ConnEvent e)
        {
            Turn turn;
            _turns.TryGetValue(conn.Target.Id, out turn);
            var kind = e.PetKind;
            // A dialog task just shows her typing away the whole time (no separate thinking pose).
            if (kind == EventKind.Thinking) kind = EventKind.Working;
            if (kind != null && !string.IsNullOrEmpty(conn.SessionId))
            {
                var h = PetState;
                if (h != null) h(conn.Target, conn.SessionId, ModelFor(conn), kind.Value);
            }
            switch (e.Kind)
            {
                case ConnKind.Session:
                    _store.Log.Sessions[conn.Target.Id] = new ChatSessionRef { SessionId = e.Text, WorkDir = _settings.ChatWorkDir, Updated = DateTime.Now };
                    Persist();
                    break;
                case ConnKind.Model:
                    break;
                case ConnKind.TextDelta:
                case ConnKind.Text:
                    if (turn == null) break;
                    if (turn.NewCardNext) { turn.NewCardNext = false; turn.AgentText = null; turn.AgentEntry = null; turn.Reply.Clear(); }
                    if ((e.Kind == ConnKind.Text || turn.BreakBeforeNext) && turn.Reply.Length > 0) turn.Reply.Append("\n\n");
                    turn.BreakBeforeNext = e.Kind == ConnKind.Text;
                    turn.Reply.Append(e.Text);
                    ShowReply(conn, turn);
                    break;
                case ConnKind.Thinking:
                    break;
                case ConnKind.Working:
                    if (turn != null && !string.IsNullOrEmpty(e.Text)) turn.LastTool = e.Text;
                    break;
                case ConnKind.Permission:
                    Say(conn, null, true);   // her bubble makes way for 等你确认
                    AddPermissionCard(conn, e);
                    if (turn != null && turn.AgentEntry != null) turn.NewCardNext = true;
                    break;
            }
            // Progress on the user's message — only after the agent itself reported something.
            if (turn != null)
            {
                string state = null, label = null;
                switch (e.Kind)
                {
                    case ConnKind.Thinking: case ConnKind.TextDelta: case ConnKind.Text: case ConnKind.PermissionResolved:
                        state = "running"; label = "运行中…"; break;
                    case ConnKind.Working:
                        state = "running"; label = "运行中…"; break;
                    case ConnKind.Permission: state = "waiting"; label = "等待你确认"; break;
                    case ConnKind.Done: state = "done"; label = "完成"; break;
                    case ConnKind.Cancelled: state = "cancelled"; label = "已取消"; break;
                    case ConnKind.Error: state = "error"; label = "错误：" + e.Text; break;
                    case ConnKind.AuthError: state = "error"; label = "认证失败：" + e.Text; break;
                }
                if (state != null) SetTurnState(turn, state, label);
                if (e.Kind == ConnKind.Done || e.Kind == ConnKind.Error || e.Kind == ConnKind.AuthError || e.Kind == ConnKind.Cancelled)
                {
                    var full = string.Join("\n\n", _store.Log.Entries.Where(x => x.Kind == "agent" && x.TurnId == turn.UserEntry.TurnId && !string.IsNullOrEmpty(x.Text)).Select(x => x.Text).ToArray());
                    if (e.Kind == ConnKind.Done)
                    {
                        if (BubbleMode)
                        {
                            // No running commentary while she works: the reply is said once, when she's done.
                            turn.UsedBubble = full.Length > 0 && Say(conn, full, true);   // stays a while, then goes
                            if (!turn.UsedBubble) { Say(conn, null, true); if (full.Length > 0) AddAgentCard(turn.Target, full); }
                        }
                        else Say(conn, null, true);
                        AddDoneLine(turn.Target, full, turn.UsedBubble, DateTime.Now, true);
                    }
                    else
                    {
                        Say(conn, null, true);
                        if (BubbleMode && full.Length > 0) AddDoneLine(turn.Target, full, true, DateTime.Now, false);   // what she had said so far
                        if (e.Kind == ConnKind.Cancelled) AddNote(conn.Target.Display + " 已停止。", false);
                        else AddNote(conn.Target.Display + " 这一轮没能完成：" + e.Text, true);
                    }
                    _turns.Remove(conn.Target.Id);
                    Persist();
                    DrawStatus();
                }
            }
        }

        private void SetTurnState(Turn turn, string state, string label)
        {
            if (turn.UserEntry.State == state && turn.UserState.Text == label) return;
            turn.UserEntry.State = state;
            turn.UserState.Text = label;
            turn.UserState.ForeColor = state == "error" ? Color.Firebrick : state == "waiting" ? Color.DarkGoldenrod : state == "done" ? Color.SeaGreen : Color.DimGray;
            turn.Stop.Visible = state == "running" || state == "waiting" || state == "sent";
            // While she works: just her typing animation, no running report of what she is doing.
            if (turn.Typing != null)
            {
                if (state == "running") AttachTyping(turn);
                ShowTyping(turn);
            }
        }

        private void ShowReply(AgentConnector conn, Turn turn)
        {
            if (turn.AgentEntry == null)
            {
                turn.AgentEntry = new ChatEntry { Kind = "agent", Target = turn.Target.Id, Text = "", Time = DateTime.Now, TurnId = turn.UserEntry.TurnId };
                _store.Log.Entries.Add(turn.AgentEntry);
            }
            turn.AgentEntry.Text = turn.Reply.ToString();
            // Face to face: while she works she just types (no running commentary); the reply is said over her
            // head when the task is done (see OnConnEvent). Only when nobody can say it does it go here.
            if (BubbleMode) return;
            if (turn.AgentText == null) turn.AgentText = AddAgentCard(turn.Target, "");
            turn.AgentText.Text = turn.AgentEntry.Text;
            ScrollToEnd();
        }

        /// <summary>End of a turn ("Codex 回答完毕"); when the reply was said in the bubble, it can be opened here.</summary>
        private void AddDoneLine(ChatTarget t, string reply, bool foldable, DateTime time, bool live)
        {
            var p = Card(Color.FromArgb(232, 245, 234));
            var flow = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0) };
            var row = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0) };
            bool empty = string.IsNullOrEmpty(reply);
            var head = TextLabel((live ? "✓ " + t.Display + " 回答完毕" : t.Display + " 的回复") + (empty && live ? "（没有文字回复）" : "") + "　" + time.ToString("HH:mm"), _small);
            head.ForeColor = Color.SeaGreen;
            row.Controls.Add(head);
            flow.Controls.Add(row);
            if (foldable && !empty)
            {
                var body = TextLabel(reply);
                body.Visible = false;
                var link = new LinkLabel { Text = "查看回复", AutoSize = true, Font = _small };
                link.LinkClicked += (s, e) => { body.Visible = !body.Visible; link.Text = body.Visible ? "收起" : "查看回复"; };
                row.Controls.Add(link);
                flow.Controls.Add(body);
            }
            p.Controls.Add(flow);
            ScrollToEnd();
        }

        // ---------------- cards ----------------
        private int CardWidth { get { return Math.Max(200, _list.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 16); } }

        private Panel Card(Color back)
        {
            var p = new Panel { BackColor = back, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(8, 6, 8, 6), Margin = new Padding(4, 4, 4, 4), Width = CardWidth, MinimumSize = new Size(CardWidth, 0) };
            _list.Controls.Add(p);
            return p;
        }

        private Label TextLabel(string text, Font f = null)
        {
            return new Label { Text = text, AutoSize = true, MaximumSize = new Size(CardWidth - 20, 0), Font = f ?? _font, UseMnemonic = false };
        }

        private void AddUserCard(Turn turn, string stateText)
        {
            var p = Card(Color.FromArgb(224, 236, 255));
            var flow = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0) };
            flow.Controls.Add(TextLabel("你 → @" + turn.Target.Display + "　" + turn.UserEntry.Time.ToString("HH:mm"), _bold));
            flow.Controls.Add(TextLabel(turn.UserEntry.Text));
            var stateRow = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0) };
            turn.UserState = TextLabel(stateText, _small);
            turn.UserState.ForeColor = Color.DimGray;
            turn.Stop = new LinkLabel { Text = "停止", AutoSize = true, Font = _small };
            var conn = _conns[turn.Target.Id];
            turn.Stop.LinkClicked += (s, e) => { turn.Stop.Enabled = false; conn.Cancel(); };
            turn.Typing = new TypingAnim(LogicalToDeviceUnits(96));
            stateRow.Controls.Add(turn.Typing);
            stateRow.Controls.Add(turn.UserState);
            stateRow.Controls.Add(turn.Stop);
            flow.Controls.Add(stateRow);
            p.Controls.Add(flow);
            turn.UserCard = p;
            ScrollToEnd();
        }

        private Label AddAgentCard(ChatTarget t, string text, DateTime? time = null)
        {
            var p = Card(Color.White);
            var flow = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0) };
            flow.Controls.Add(TextLabel(t.Display + "　" + (time ?? DateTime.Now).ToString("HH:mm"), _bold));
            var body = TextLabel(text);
            flow.Controls.Add(body);
            p.Controls.Add(flow);
            ScrollToEnd();
            return body;
        }

        private void AddNote(string text, bool warn)
        {
            var p = Card(warn ? Color.FromArgb(255, 236, 232) : Color.FromArgb(238, 238, 238));
            var l = TextLabel(text, _small);
            l.ForeColor = warn ? Color.Firebrick : Color.DimGray;
            p.Controls.Add(l);
            ScrollToEnd();
        }

        private void AddPermissionCard(AgentConnector conn, ConnEvent e)
        {
            var p = Card(Color.FromArgb(255, 246, 214));
            var flow = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0) };
            flow.Controls.Add(TextLabel(conn.Target.Display + " 请求确认", _bold));
            flow.Controls.Add(TextLabel(e.Text ?? "一个需要确认的操作"));
            var row = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0, 4, 0, 0) };
            var allow = new Button { Text = "允许这一次", AutoSize = true };
            var deny = new Button { Text = "拒绝", AutoSize = true };
            var result = TextLabel("", _small);
            Action<bool> answer = ok =>
            {
                allow.Enabled = deny.Enabled = false;
                result.Text = ok ? "已允许" : "已拒绝";
                conn.Answer(e.Id, ok);
            };
            allow.Click += (s, a) => answer(true);
            deny.Click += (s, a) => answer(false);
            row.Controls.Add(allow); row.Controls.Add(deny); row.Controls.Add(result);
            flow.Controls.Add(row);
            p.Controls.Add(flow);
            ScrollToEnd();
            if (!Visible) Show();
            Activate();
        }

        private void Relayout()
        {
            _list.SuspendLayout();
            foreach (Control c in _list.Controls)
            {
                c.MinimumSize = new Size(CardWidth, 0);
                c.Width = CardWidth;
                foreach (var l in Descendants(c).OfType<Label>()) l.MaximumSize = new Size(CardWidth - 20, 0);
            }
            _list.ResumeLayout();
        }

        private static IEnumerable<Control> Descendants(Control c)
        {
            foreach (Control x in c.Controls) { yield return x; foreach (var y in Descendants(x)) yield return y; }
        }

        private void ScrollToEnd()
        {
            if (_list.Controls.Count > 0) _list.ScrollControlIntoView(_list.Controls[_list.Controls.Count - 1]);
        }

        // ---------------- history / sessions ----------------
        private void RestoreHistory()
        {
            if (!_settings.ChatKeepHistory) { _store.Clear(); return; }
            _store.Load();
            bool interrupted = false;
            foreach (var en in _store.Log.Entries.ToList())
            {
                var t = ChatTargets.Find(en.Target);
                if (t == null) continue;
                if (en.Kind == "user")
                {
                    bool unfinished = en.State == "sent" || en.State == "running" || en.State == "waiting";
                    if (unfinished && _host != null && en.TurnId != null)
                    {
                        // Maybe still running in the task host: wait for it before calling it interrupted.
                        var dt = new Turn { Target = t, UserEntry = en };
                        AddUserCard(dt, "正在接回后台任务…");
                        dt.Stop.Visible = false;
                        _deferred[en.TurnId] = dt;
                        continue;
                    }
                    if (unfinished) { en.State = "interrupted"; interrupted = true; }
                    var turn = new Turn { Target = t, UserEntry = en };
                    AddUserCard(turn, StateLabel(en.State));
                    turn.Stop.Visible = false;
                    turn.UserState.ForeColor = en.State == "error" ? Color.Firebrick : Color.DimGray;
                }
                else if (en.Kind == "nudge") AddNudgeCard(t, en.Text, en.Time);
                else if (en.Kind == "usage") AddNudgeCard(t, en.Text, en.Time, true);
                else if (en.Kind == "agent" && en.TurnId != null && _deferred.ContainsKey(en.TurnId))
                {
                    List<ChatEntry> list;
                    if (!_deferredReplies.TryGetValue(en.TurnId, out list)) _deferredReplies[en.TurnId] = list = new List<ChatEntry>();
                    list.Add(en);
                }
                else if (en.Kind == "agent")
                {
                    if (!_settings.ChatRepliesInDialog) AddDoneLine(t, en.Text, true, en.Time, false);
                    else AddAgentCard(t, en.Text, en.Time);
                }
            }
            foreach (var kv in _store.Log.Sessions)
            {
                AgentConnector c;
                if (_conns.TryGetValue(kv.Key, out c) && kv.Value != null) c.SessionId = kv.Value.SessionId;
            }
            if (_store.Log.Sessions.Count > 0)
                AddNote("已恢复上次的会话：" + string.Join("、", _store.Log.Sessions.Keys.Select(k => { var t = ChatTargets.Find(k); return t == null ? k : "@" + t.Display; }).ToArray())
                        + "。继续发消息会接着聊；点“新会话”重新开始。" + (interrupted ? "上次有消息在桌宠退出时还没完成，已标为“中断”。" : ""), false);
        }

        private static string StateLabel(string s)
        {
            switch (s)
            {
                case "done": return "完成";
                case "error": return "错误";
                case "cancelled": return "已取消";
                case "interrupted": return "中断（桌宠或对话框关闭时还没完成）";
                default: return s;
            }
        }

        private void Persist()
        {
            if (!_settings.ChatKeepHistory) return;
            try { _store.Save(); } catch (Exception ex) { Log.Error("chat history save: " + ex.GetType().Name); }
        }

        private void NewSessions()
        {
            if (_turns.Count > 0) { AddNote("还有消息在处理中，先等它们完成或点“停止”。", true); return; }
            foreach (var c in _conns.Values) c.ResetSession();
            _store.Log.Sessions.Clear();
            Persist();
            AddNote("已开始新会话：之后的消息不会接着之前的上下文。", false);
        }

        private void ClearHistory()
        {
            if (_turns.Count > 0) { AddNote("还有消息在处理中，先等它们完成或点“停止”。", true); return; }
            if (MessageBox.Show(this, "删除本地对话记录（" + _store.Path + "）并开始新会话？\nAgent 自己保存的会话不受影响。", "清除记录",
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            foreach (var c in _conns.Values) c.ResetSession();
            _store.Clear();
            _list.Controls.Clear();
            AddNote("本地记录已删除。", false);
        }

        private void PickDir()
        {
            using (var d = new FolderBrowserDialog { SelectedPath = _settings.ChatWorkDir, Description = "选择 Agent 工作的文件夹" })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                _settings.ChatWorkDir = d.SelectedPath;
                _dir.Text = d.SelectedPath;
                _saveSettings();
                AddNote("工作文件夹改为 " + d.SelectedPath + "（新消息生效）。", false);
            }
        }

        // ---------------- input & completion ----------------
        private void OnInputKeyDown(object sender, KeyEventArgs e)
        {
            if (_complete.Visible)
            {
                if (e.KeyCode == Keys.Down) { _complete.SelectedIndex = Math.Min(_complete.Items.Count - 1, _complete.SelectedIndex + 1); e.SuppressKeyPress = true; return; }
                if (e.KeyCode == Keys.Up) { _complete.SelectedIndex = Math.Max(0, _complete.SelectedIndex - 1); e.SuppressKeyPress = true; return; }
                if (e.KeyCode == Keys.Tab || (e.KeyCode == Keys.Enter && !e.Shift)) { AcceptCompletion(); e.SuppressKeyPress = true; return; }
                if (e.KeyCode == Keys.Escape) { HideCompletion(); e.SuppressKeyPress = true; return; }
            }
            if (e.KeyCode == Keys.Enter && !e.Shift) { e.SuppressKeyPress = true; SendInput(); }
        }

        private void UpdateCompletion()
        {
            int at;
            var partial = ChatTargets.MentionAt(_input.Text, _input.SelectionStart, out at);
            if (partial == null) { HideCompletion(); return; }
            var items = ChatTargets.Complete(partial);
            if (items.Count == 0) { HideCompletion(); return; }
            _complete.Items.Clear();
            foreach (var t in items) _complete.Items.Add("@" + t.Display);
            _complete.SelectedIndex = 0;
            var p = PointToClient(_input.PointToScreen(Point.Empty));
            _complete.Height = Math.Min(items.Count, 5) * _complete.ItemHeight + 6;
            _complete.Location = new Point(p.X, Math.Max(0, p.Y - _complete.Height));
            _complete.Visible = true;
            _complete.BringToFront();
        }

        private void AcceptCompletion()
        {
            if (_complete.SelectedItem == null) { HideCompletion(); return; }
            int at;
            var caret = _input.SelectionStart;
            var partial = ChatTargets.MentionAt(_input.Text, caret, out at);
            if (partial == null) { HideCompletion(); return; }
            var pick = (string)_complete.SelectedItem + " ";
            _input.Text = _input.Text.Substring(0, at) + pick + _input.Text.Substring(caret);
            _input.SelectionStart = at + pick.Length;
            HideCompletion();
            _input.Focus();
        }

        private void HideCompletion() { _complete.Visible = false; }

        public void ShowAndFocus()
        {
            if (!Visible) Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            _input.Focus();
            if (_input.Text.Length == 0) { _input.Text = "@"; _input.SelectionStart = 1; }
        }

        public bool AnyBusy { get { return _conns.Values.Any(c => c.Busy); } }

        // ---------------- “还有新任务吗？” (a character @s you after a long quiet spell) ----------------
        private readonly DateTime _openedAt = DateTime.Now;

        /// <summary>The dialog can really send to this agent right now.</summary>
        public bool Reachable(string id) { ConnStatus st; return _status.TryGetValue(id, out st) && st != null && st.Availability == ConnAvailability.Ready; }
        public bool IsBusy(string id) { AgentConnector c; return _conns.TryGetValue(id, out c) && c.Busy; }

        /// <summary>Your last message to her, but never earlier than when the pet started (a fresh start waits a full interval).</summary>
        public DateTime LastFromUser(string id)
        {
            var t = _store.Log.Entries.Where(e => e.Kind == "user" && e.Target == id).Select(e => e.Time).DefaultIfEmpty(DateTime.MinValue).Max();
            return t > _openedAt ? t : _openedAt;
        }

        public DateTime? LastNudge(string id)
        {
            var n = _store.Log.Entries.Where(e => e.Kind == "nudge" && e.Target == id).Select(e => e.Time).ToList();
            return n.Count == 0 ? (DateTime?)null : n.Max();
        }

        /// <summary>She @s you in the dialog. The window comes up without taking the focus from what you are doing.</summary>
        public void AddNudge(ChatTarget t, string line)
        {
            var en = new ChatEntry { Kind = "nudge", Target = t.Id, Text = line, Time = DateTime.Now };
            _store.Log.Entries.Add(en);
            Persist();
            AddNudgeCard(t, line, en.Time);
            if (!Visible) Show();
            else if (WindowState == FormWindowState.Minimized) Native.FlashTaskbar(Handle);
        }

        /// <summary>Quota warning (余额不足 / 快到限额): same card as a nudge, in amber, without “给她派任务”.</summary>
        public void AddUsageNote(ChatTarget t, string line)
        {
            var en = new ChatEntry { Kind = "usage", Target = t.Id, Text = line, Time = DateTime.Now };
            _store.Log.Entries.Add(en);
            Persist();
            AddNudgeCard(t, line, en.Time, true);
            if (!Visible) Show();
            else if (WindowState == FormWindowState.Minimized) Native.FlashTaskbar(Handle);
        }

        private void AddNudgeCard(ChatTarget t, string line, DateTime time, bool usage = false)
        {
            var p = Card(usage ? Color.FromArgb(255, 243, 220) : Color.FromArgb(243, 236, 255));
            var flow = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0) };
            flow.Controls.Add(TextLabel(t.Display + " → @你　" + time.ToString("HH:mm"), _bold));
            flow.Controls.Add(TextLabel(line));
            if (usage) { p.Controls.Add(flow); ScrollToEnd(); return; }
            var reply = new LinkLabel { Text = "给她派任务", AutoSize = true, Font = _small, Margin = new Padding(0, 2, 0, 0) };
            reply.LinkClicked += (s, e) =>
            {
                _input.Text = "@" + t.Display + " ";
                _input.SelectionStart = _input.Text.Length;
                ShowAndFocus();
            };
            flow.Controls.Add(reply);
            p.Controls.Add(flow);
            ScrollToEnd();
        }

        /// <summary>Shown by the pet on its own (a nudge): don't steal the focus. Opening it yourself still activates it.</summary>
        protected override bool ShowWithoutActivation { get { return true; } }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                foreach (var c in _conns.Values) try { c.Dispose(); } catch (Exception) { }   // tasks in the host keep running
                if (_host != null) _host.Dispose();
                if (_deferTimer != null) _deferTimer.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}

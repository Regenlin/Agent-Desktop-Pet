using System;
using System.Drawing;
using System.Windows.Forms;

namespace AgentPet.App
{
    /// <summary>
    /// The "可以打开吗？" card over a pet that raised her hand (ask_permission): 允许 / 拒绝. No answer within the
    /// timeout counts as 拒绝. One card is one permission for one open, nothing is remembered.
    /// </summary>
    internal sealed class AskCard : Form
    {
        public event Action<bool> Answered;
        private readonly Timer _timer;
        private readonly Label _label;
        private int _left;
        private bool _done;

        public AskCard(string question, PetWindow pet, int timeoutSeconds)
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.FromArgb(255, 252, 240);
            Padding = new Padding(1);
            Text = "date and ai";
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Microsoft YaHei UI", 10f);

            var panel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 3, Padding = new Padding(10, 8, 10, 8), BackColor = BackColor };
            panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            var q = new Label { Text = question, AutoSize = true, MaximumSize = new Size(300, 0), Font = new Font(Font, FontStyle.Bold), Margin = new Padding(0, 0, 0, 4) };
            panel.Controls.Add(q, 0, 0); panel.SetColumnSpan(q, 2);
            _label = new Label { AutoSize = true, ForeColor = Color.DimGray, Margin = new Padding(0, 0, 0, 6) };
            panel.Controls.Add(_label, 0, 1); panel.SetColumnSpan(_label, 2);
            var yes = new Button { Text = "允许这一次", AutoSize = true, Dock = DockStyle.Fill };
            var no = new Button { Text = "拒绝", AutoSize = true, Dock = DockStyle.Fill };
            yes.Click += (s, e) => Answer(true);
            no.Click += (s, e) => Answer(false);
            panel.Controls.Add(yes, 0, 2);
            panel.Controls.Add(no, 1, 2);
            Controls.Add(panel);
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Paint += (s, e) => { using (var p = new Pen(Color.FromArgb(230, 160, 60), 2)) e.Graphics.DrawRectangle(p, 1, 1, Width - 2, Height - 2); };

            _left = timeoutSeconds;
            UpdateCountdown();
            _timer = new Timer { Interval = 1000 };
            _timer.Tick += (s, e) => { _left--; UpdateCountdown(); if (_left <= 0) Answer(false); };
        }

        private void UpdateCountdown() { _label.Text = _left + " 秒内不回答就当作拒绝。只对这一次有效。"; }

        protected override bool ShowWithoutActivation { get { return true; } }

        public void ShowNear(PetWindow pet)
        {
            Show();
            var head = pet.HeadTop;
            var scr = Screen.FromPoint(head).WorkingArea;
            int x = Math.Max(scr.Left, Math.Min(scr.Right - Width, head.X - Width / 2));
            int y = head.Y - Height - 6;
            if (y < scr.Top) y = Math.Min(scr.Bottom - Height, pet.Bottom + 4);
            Location = new Point(x, y);
            _timer.Start();
        }

        private void Answer(bool allow)
        {
            if (_done) return;
            _done = true;
            _timer.Stop();
            var h = Answered;
            if (h != null) h(allow);
            Close();
        }

        /// <summary>Closed because the visit ended (cancelled / revoked): no answer is reported.</summary>
        public void CloseQuietly()
        {
            if (_done) return;
            _done = true;
            _timer.Stop();
            if (!IsDisposed) Close();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _timer.Dispose();
            base.Dispose(disposing);
        }
    }
}

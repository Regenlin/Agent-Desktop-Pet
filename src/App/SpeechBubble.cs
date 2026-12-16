using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Windows.Forms;
using AgentPet.Core;

namespace AgentPet.App
{
    /// <summary>
    /// A comic speech bubble over a character's head that shows her chat reply as it streams in,
    /// like talking face to face. Click it to open the dialog. Never takes focus.
    /// </summary>
    internal sealed class SpeechBubble : Form
    {
        public const int BaseMaxWidth = 340;   // logical px
        public const int BaseMaxLines = 8;

        private readonly string _speaker;
        private string _text = "";
        private bool _streaming = true;
        private Bitmap _canvas;
        private Point _anchor = new Point(-1, -1);
        private int _tailX;
        private double _scale = 1;
        private byte _opacity = 255;

        /// <summary>When the bubble goes away (set once the reply is complete).</summary>
        public long UntilMs = long.MaxValue;
        public long FadeStartMs = -1;
        public const int FadeMs = 400;

        public event Action Clicked;

        public SpeechBubble(string speaker)
        {
            _speaker = speaker;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            Text = speaker + " 说";
            Cursor = Cursors.Hand;
            MouseUp += (s, e) => { var h = Clicked; if (h != null && e.Button == MouseButtons.Left) h(); };
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_TOPMOST | Native.WS_EX_NOACTIVATE;
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        public string Shown { get { return _text; } }

        public void SetText(string text, bool streaming)
        {
            text = text ?? "";
            if (text == _text && streaming == _streaming) return;
            _text = text;
            _streaming = streaming;
            Redraw();
        }

        /// <summary>Keeps the tail on her head: called every tick, cheap when nothing moved.</summary>
        public void Follow(Point headTop, double scale, long nowMs)
        {
            byte op = 255;
            if (FadeStartMs >= 0) op = (byte)Math.Max(0, 255 - 255 * (nowMs - FadeStartMs) / FadeMs);
            bool moved = headTop != _anchor || Math.Abs(scale - _scale) > 0.01;
            if (!moved && op == _opacity) return;
            _anchor = headTop;
            _opacity = op;
            if (_canvas == null || Math.Abs(scale - _scale) > 0.01) { _scale = scale; Redraw(); return; }
            Place();
        }

        public bool FadedOut(long nowMs) { return FadeStartMs >= 0 && nowMs - FadeStartMs >= FadeMs; }

        private Font MakeFont(float px, FontStyle st) { return new Font("Microsoft YaHei UI", px, st, GraphicsUnit.Pixel); }

        private void Redraw()
        {
            if (_anchor.X < 0) return;
            float s = (float)_scale;
            float pad = 10 * s, tail = 12 * s, radius = 12 * s;
            int maxW = (int)(BaseMaxWidth * s);
            using (var font = MakeFont(14.5f * s, FontStyle.Regular))
            using (var nameFont = MakeFont(12f * s, FontStyle.Bold))
            using (var probe = new Bitmap(1, 1))
            using (var pg = Graphics.FromImage(probe))
            {
                pg.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                var fmt = new StringFormat(StringFormat.GenericTypographic) { Trimming = StringTrimming.None };
                fmt.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
                float lineH = font.GetHeight(pg);
                float maxTextH = lineH * BaseMaxLines + 1;
                // Streaming text grows at the bottom: when too long, show its latest part with "…" in front.
                string body = Fit(pg, _text.Length == 0 ? "……" : _text, font, maxW - 2 * pad, maxTextH, fmt);
                var textSz = pg.MeasureString(body, font, (int)(maxW - 2 * pad), fmt);
                var nameSz = pg.MeasureString(_speaker, nameFont);
                float w = Math.Max(Math.Min(maxW, textSz.Width + 2 * pad + 2), nameSz.Width + 2 * pad);
                w = Math.Max(w, 90 * s);
                float h = nameSz.Height + textSz.Height + 2 * pad;
                int W = (int)Math.Ceiling(w) + 4, H = (int)Math.Ceiling(h + tail) + 4;
                if (_canvas != null) _canvas.Dispose();
                _canvas = new Bitmap(W, H, PixelFormat.Format32bppPArgb);
                using (var g = Graphics.FromImage(_canvas))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    g.Clear(Color.Transparent);
                    // The bubble is kept on screen; its tail still points at her head.
                    int bx;
                    _tailX = TailFor(W, H, (int)Math.Ceiling(radius + tail), out bx);
                    using (var path = new GraphicsPath())
                    {
                        float x = 2, y = 2, d = radius * 2;
                        path.AddArc(x, y, d, d, 180, 90);
                        path.AddArc(x + w - d, y, d, d, 270, 90);
                        path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
                        path.AddLine(x + w - d / 2, y + h, _tailX + tail * 0.8f, y + h);
                        path.AddLine(_tailX + tail * 0.8f, y + h, _tailX, y + h + tail);
                        path.AddLine(_tailX, y + h + tail, _tailX - tail * 0.8f, y + h);
                        path.AddArc(x, y + h - d, d, d, 90, 90);
                        path.CloseFigure();
                        using (var fill = new SolidBrush(Color.FromArgb(248, 255, 255, 255)))
                        using (var pen = new Pen(Color.FromArgb(220, 80, 80, 100), Math.Max(1.2f, 1.5f * s)))
                        {
                            g.FillPath(fill, path);
                            g.DrawPath(pen, path);
                        }
                    }
                    using (var nb = new SolidBrush(Color.FromArgb(255, 120, 110, 160)))
                        g.DrawString(_speaker + (_streaming ? " 正在说…" : ""), nameFont, nb, 2 + pad, 2 + pad * 0.6f);
                    using (var tb = new SolidBrush(Color.FromArgb(255, 35, 35, 50)))
                        g.DrawString(body, font, tb, new RectangleF(2 + pad, 2 + pad * 0.6f + nameSz.Height, w - 2 * pad + 2, textSz.Height + 2), fmt);
                }
            }
            Size = _canvas.Size;
            Place();
        }

        private static string Fit(Graphics g, string text, Font font, float width, float maxH, StringFormat fmt)
        {
            if (g.MeasureString(text, font, (int)width, fmt).Height <= maxH) return text;
            // Drop from the front until the rest fits (coarse then fine), keeping whole characters.
            int lo = 0, hi = text.Length - 1;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (g.MeasureString("…" + text.Substring(mid), font, (int)width, fmt).Height <= maxH) hi = mid;
                else lo = mid + 1;
            }
            return "…" + text.Substring(lo).TrimStart();
        }

        /// <summary>Left edge of a W-wide bubble centred on her head but kept inside the work area, and where its tail goes.</summary>
        private int TailFor(int W, int H, int margin, out int x)
        {
            var wa = Screen.FromPoint(_anchor).WorkingArea;
            x = _anchor.X - W / 2;
            x = Math.Max(wa.Left + 2, Math.Min(wa.Right - W - 2, x));
            return Math.Max(margin, Math.Min(W - margin, _anchor.X - x));
        }

        private void Place()
        {
            if (_canvas == null || !IsHandleCreated) return;
            var wa = Screen.FromPoint(_anchor).WorkingArea;
            int x;
            int tailX = TailFor(_canvas.Width, _canvas.Height, (int)Math.Ceiling(24 * _scale), out x);
            if (Math.Abs(tailX - _tailX) > 3) { Redraw(); return; }   // she moved along the edge: re-aim the tail
            int y = _anchor.Y - _canvas.Height;
            y = Math.Max(wa.Top + 2, y);
            Location = new Point(x, y);
            Native.SetLayeredBitmap(Handle, _canvas, Location, _opacity);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Redraw();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _canvas != null) { _canvas.Dispose(); _canvas = null; }
            base.Dispose(disposing);
        }
    }
}

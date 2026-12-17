using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Threading;
using AgentPet.Core;

namespace AgentPet.App
{
    /// <summary>
    /// Decodes animations on demand (background thread), pre-scaled to the display size, with an LRU limit.
    /// Never decodes all 864 frames up front. All public members are UI-thread only.
    /// </summary>
    internal class FrameCache : IDisposable
    {
        private class Entry
        {
            public Bitmap[] Frames;
            public bool Loading;
            public bool Failed;
            public long LastUsed;
            public long Bytes;
        }

        private readonly Dictionary<string, Entry> _entries = new Dictionary<string, Entry>();
        private readonly Dictionary<string, Bitmap> _stills = new Dictionary<string, Bitmap>(); // base_front per char+size
        private readonly Queue<KeyValuePair<string, Bitmap[]>> _done = new Queue<KeyValuePair<string, Bitmap[]>>();
        private readonly object _doneLock = new object();
        /// <summary>Decoded-frame memory budget. Entries used in the last few seconds are never evicted.</summary>
        public long BudgetBytes = 64L * 1024 * 1024;
        private const int InUseMs = 3000;

        public int LoadedAnimations { get { int n = 0; foreach (var e in _entries.Values) if (e.Frames != null) n++; return n; } }

        private static string KeyOf(AnimationInfo a, int px) { return a.CharacterId + "/" + a.State + "@" + px; }

        /// <summary>Returns frames if decoded; otherwise schedules decoding and returns null.</summary>
        public Bitmap[] TryGet(AnimationInfo anim, int px)
        {
            DrainCompleted();
            var key = KeyOf(anim, px);
            Entry e;
            if (_entries.TryGetValue(key, out e))
            {
                e.LastUsed = Environment.TickCount;
                return e.Frames;
            }
            e = new Entry { Loading = true, LastUsed = Environment.TickCount, Bytes = (long)anim.FrameFiles.Count * px * px * 4 };
            _entries[key] = e;
            var files = anim.FrameFiles.ToArray();
            var matchOf = anim.MatchSizeOf;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                Bitmap[] frames = null;
                try
                {
                    var fit = new SizeFit { Scale = 1 };
                    if (matchOf != null && files.Length > 0)
                    {
                        int rt, rb, t, b;
                        if (ContentRows(matchOf, out rt, out rb) && ContentRows(files[0], out t, out b)) fit = SizeFit.Compute(rt, rb, t, b);
                    }
                    lock (_fits) _fits[key] = fit;
                    frames = new Bitmap[files.Length];
                    for (int i = 0; i < files.Length; i++) frames[i] = LoadScaled(files[i], px, fit);
                }
                catch (Exception ex)
                {
                    Log.Error("decode failed " + key + ": " + ex.Message);
                    frames = null;
                }
                lock (_doneLock) _done.Enqueue(new KeyValuePair<string, Bitmap[]>(key, frames));
            });
            return null;
        }

        private readonly Dictionary<string, SizeFit> _fits = new Dictionary<string, SizeFit>();

        /// <summary>The size fit used for this animation once decoded (identity before, or when none was needed).</summary>
        public SizeFit FitOf(AnimationInfo anim, int px)
        {
            SizeFit f;
            lock (_fits) if (_fits.TryGetValue(KeyOf(anim, px), out f)) return f;
            return new SizeFit { Scale = 1 };
        }

        /// <summary>Same fit, computed now if the frames aren't decoded yet (reads two PNG headers' worth of rows).</summary>
        public SizeFit FitNow(AnimationInfo anim, int px)
        {
            SizeFit f;
            lock (_fits) if (_fits.TryGetValue(KeyOf(anim, px), out f)) return f;
            f = new SizeFit { Scale = 1 };
            try
            {
                int rt, rb, t, b;
                if (anim.MatchSizeOf != null && anim.FrameFiles.Count > 0 && ContentRows(anim.MatchSizeOf, out rt, out rb) && ContentRows(anim.FrameFiles[0], out t, out b))
                    f = SizeFit.Compute(rt, rb, t, b);
            }
            catch (Exception) { }
            return f;
        }

        public Bitmap GetStill(CharacterInfo c, int px)
        {
            var key = c.Id + "@" + px;
            Bitmap b;
            if (_stills.TryGetValue(key, out b)) return b;
            try { b = LoadScaled(c.BaseFront, px); }
            catch (Exception ex) { Log.Error("base image failed " + c.Id + ": " + ex.Message); b = null; }
            _stills[key] = b;
            return b;
        }

        private int _lastEvict;

        private void DrainCompleted()
        {
            int drained = 0;
            lock (_doneLock)
            {
                while (_done.Count > 0)
                {
                    var kv = _done.Dequeue();
                    drained++;
                    Entry e;
                    if (!_entries.TryGetValue(kv.Key, out e)) { DisposeFrames(kv.Value); continue; }
                    e.Loading = false;
                    e.Frames = kv.Value;
                    e.Failed = kv.Value == null;
                }
            }
            if (drained > 0 || unchecked(Environment.TickCount - _lastEvict) > 1000) { _lastEvict = Environment.TickCount; Evict(); }
        }

        public bool HasFailed(AnimationInfo anim, int px)
        {
            Entry e;
            return _entries.TryGetValue(KeyOf(anim, px), out e) && e.Failed;
        }

        public long DecodedBytes
        {
            get
            {
                long total = 0;
                foreach (var e in _entries.Values)
                    if (e.Frames != null) total += e.Bytes;
                return total;
            }
        }

        private void Evict()
        {
            int now = Environment.TickCount;
            long total = DecodedBytes;
            while (total > BudgetBytes)
            {
                string oldest = null; long t = long.MaxValue;
                foreach (var kv in _entries)
                {
                    var e = kv.Value;
                    if (e.Loading || e.Frames == null) continue;
                    if (unchecked(now - (int)e.LastUsed) < InUseMs) continue; // shown right now by some pet
                    if (e.LastUsed < t) { t = e.LastUsed; oldest = kv.Key; }
                }
                if (oldest == null) return;
                var victim = _entries[oldest];
                total -= victim.Bytes;
                DisposeFrames(victim.Frames);
                _entries.Remove(oldest);
            }
        }

        private static void DisposeFrames(Bitmap[] frames)
        {
            if (frames == null) return;
            foreach (var f in frames) if (f != null) f.Dispose();
        }

        /// <summary>Reads a PNG without locking the file and scales it to px×px (pre-multiplied ARGB).</summary>
        private static readonly Dictionary<string, int[]> _rows = new Dictionary<string, int[]>();

        /// <summary>Top and bottom rows (512-space) of a frame's visible pixels; cached per file.</summary>
        internal static bool ContentRows(string path, out int top, out int bottom)
        {
            top = bottom = 0;
            lock (_rows)
            {
                int[] r;
                if (_rows.TryGetValue(path, out r)) { top = r[0]; bottom = r[1]; return r[1] > r[0]; }
            }
            int t = -1, b = -1;
            try
            {
                using (var ms = new MemoryStream(File.ReadAllBytes(path)))
                using (var src = new Bitmap(ms))
                using (var bmp = src.Clone(new Rectangle(0, 0, src.Width, src.Height), PixelFormat.Format32bppArgb))
                {
                    var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                    try
                    {
                        var row = new byte[Math.Abs(data.Stride)];
                        for (int y = 0; y < bmp.Height; y++)
                        {
                            System.Runtime.InteropServices.Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, row.Length);
                            bool any = false;
                            for (int x = 3; x < bmp.Width * 4; x += 4) if (row[x] > 40) { any = true; break; }
                            if (any) { if (t < 0) t = y; b = y; }
                        }
                    }
                    finally { bmp.UnlockBits(data); }
                    double k = 512.0 / bmp.Height;
                    if (t >= 0) { t = (int)Math.Round(t * k); b = (int)Math.Round(b * k); }
                }
            }
            catch (Exception) { t = b = -1; }
            lock (_rows) _rows[path] = new[] { t, b };
            top = t; bottom = b;
            return b > t;
        }

        internal static Bitmap LoadScaled(string path, int px) { return LoadScaled(path, px, new SizeFit { Scale = 1 }); }

        /// <summary>As <see cref="LoadScaled(string,int)"/>, fitted to the base pack's size (scale about the centre, feet on the base line).</summary>
        internal static Bitmap LoadScaled(string path, int px, SizeFit fit)
        {
            if (fit.Scale <= 0 || fit.IsIdentity) return LoadScaledPlain(path, px);
            using (var ms = new MemoryStream(File.ReadAllBytes(path)))
            using (var src = new Bitmap(ms))
            {
                var dst = new Bitmap(px, px, PixelFormat.Format32bppPArgb);
                using (var g = Graphics.FromImage(dst))
                {
                    g.Clear(Color.Transparent);
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.SmoothingMode = SmoothingMode.HighQuality;
                    double k = px / 512.0;
                    var rect = new RectangleF((float)((256 - 256 * fit.Scale) * k), (float)(fit.OffsetY * k), (float)(512 * fit.Scale * k), (float)(512 * fit.Scale * k));
                    g.DrawImage(src, rect, new RectangleF(0, 0, src.Width, src.Height), GraphicsUnit.Pixel);
                }
                return dst;
            }
        }

        private static Bitmap LoadScaledPlain(string path, int px)
        {
            using (var ms = new MemoryStream(File.ReadAllBytes(path)))
            using (var src = new Bitmap(ms))
            {
                var dst = new Bitmap(px, px, PixelFormat.Format32bppPArgb);
                using (var g = Graphics.FromImage(dst))
                {
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.SmoothingMode = SmoothingMode.HighQuality;
                    using (var ia = new ImageAttributes())
                    {
                        ia.SetWrapMode(WrapMode.TileFlipXY); // avoids a faint border when downscaling
                        g.DrawImage(src, new Rectangle(0, 0, px, px), 0, 0, src.Width, src.Height, GraphicsUnit.Pixel, ia);
                    }
                }
                return dst;
            }
        }

        public void Dispose()
        {
            foreach (var e in _entries.Values) DisposeFrames(e.Frames);
            _entries.Clear();
            foreach (var b in _stills.Values) if (b != null) b.Dispose();
            _stills.Clear();
        }
    }
}

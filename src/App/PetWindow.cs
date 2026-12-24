using System;
using System.Collections.Generic;
using System.Linq;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Windows.Forms;
using AgentPet.Core;

namespace AgentPet.App
{
    /// <summary>One character on the desktop: transparent, borderless, top-most layered window.</summary>
    internal class PetWindow : Form
    {
        private const int FadeMs = 350;

        /// <summary>View of the character's primary agent process (AgentType = character role). Pid 0 = summoned for delegated work only.</summary>
        public AgentInstance Instance;
        /// <summary>Stable key of this character (PresenceHub avatar key).</summary>
        public string Key;
        /// <summary>All detected processes this character stands for (e.g. Gemini app + Antigravity).</summary>
        public HashSet<int> MemberPids = new HashSet<int>();
        /// <summary>True when some member reports real states (Antigravity hooks), even if the role is gemini.</summary>
        public bool HasStatusSource;
        public readonly LinePicker Lines;
        public readonly CharacterInfo Character;
        public readonly string SlotKey;
        public string AgentDisplayName;

        private readonly AssetCatalog _catalog;
        private readonly FrameCache _cache;
        private readonly PetSettings _settings;
        private IdleScheduler _idle;

        // Animation state
        private AnimationInfo _anim;
        private long _animStartMs;
        private int _loopsTarget = 1;
        private string _previewState;     // user-forced animation from the menu
        private int _lastFrameIndex = -1;
        private bool _lastHadFrames;
        public PetStatus Status = PetStatus.Running;

        // Fade
        private long _fadeStartMs;
        private int _fadeDir = 1;         // +1 in, -1 out, 0 steady
        private byte _opacity;
        public bool IsClosing { get; private set; }

        // Bubble
        private string _bubbleText;
        private long _bubbleUntilMs;

        // Layout (physical px)
        private int _charPx, _bubbleH;
        private Bitmap _canvas;

        // Drag
        private bool _dragging;
        private Point _dragOffset;

        public event Action<PetWindow> DragFinished;
        public event Action<PetWindow> FadeOutComplete;
        public Func<PetWindow, ContextMenuStrip> MenuFactory;

        // ---------- Autonomy (stage 3) ----------
        /// <summary>Work area of the monitor the pet is on (physical px).</summary>
        public Func<PetWindow, IntRect> AreaProvider;
        /// <summary>App-wide switch: false while "减少动态" (or the Windows animation setting) is on.</summary>
        public Func<bool> MotionAllowed;
        public event Action<PetWindow> WalkFinished;
        private readonly WalkScheduler _walkSched;
        private long _nextWalkCheckMs = -1;
        private bool _walking;
        private int _walkDir;
        private long _walkUntilMs, _lastMoveMs;
        private double _walkX;
        private IntRect _walkArea;
        private List<Beat> _script;
        private long _scriptStartMs;
        private int _scriptLenMs;
        private bool[] _bubbleFired;
        // What is drawn on top of the status/idle animation while walking or interacting.
        private AnimationInfo _overlay;
        private bool _overlayStill, _overlayMirror;
        private long _overlayStartMs;
        private AnimationInfo _lastShown;

        public PetWindow(AgentInstance inst, CharacterInfo character, string slotKey, AssetCatalog catalog, FrameCache cache, PetSettings settings, Random rng)
        {
            Instance = inst;
            Character = character;
            SlotKey = slotKey;
            _catalog = catalog;
            _cache = cache;
            _settings = settings;
            _rngIdle = rng;
            _drag = new DragSequence(DragLength);
            RebuildIdlePool();
            _walkSched = new WalkScheduler(rng);
            Lines = new LinePicker(rng);

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            Text = character.Name;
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

        public int CharPx { get { return _charPx; } }

        /// <summary>Computes the window size for the monitor DPI at the given point.</summary>
        public void ApplyLayout(Point near)
        {
            double scale = Native.ScaleAt(near);
            int px = Math.Max(48, (int)Math.Round(_settings.DisplaySize * scale));
            if (px == _charPx && _canvas != null) return;
            _charPx = px;
            _bubbleH = (int)Math.Round(px * 0.30);
            if (_canvas != null) _canvas.Dispose();
            _canvas = new Bitmap(px, px + _bubbleH, PixelFormat.Format32bppPArgb);
            Size = new Size(px, px + _bubbleH);
            _lastFrameIndex = -1;
        }

        public void StartFadeIn(long nowMs)
        {
            _fadeDir = 1; _fadeStartMs = nowMs; _opacity = 0;
        }

        public void StartFadeOut(long nowMs)
        {
            if (IsClosing) return;
            IsClosing = true;
            _fadeDir = -1; _fadeStartMs = nowMs;
        }

        public void ShowBubble(string text, long nowMs, int durationMs, BubbleKind kind = BubbleKind.Info, bool isStatus = false)
        {
            if (isStatus && durationMs <= 0)
            {
                // Lasting status bubble (思考中… / 等你确认 / 完成啦 / 出错了): stays under any short bubble.
                _statusText = text;
                _statusKind = kind;
                _bubbleText = null;
            }
            else
            {
                _bubbleText = text;
                _bubbleKind = kind;
                _bubbleIsStatus = isStatus;
                _bubbleUntilMs = durationMs <= 0 ? long.MaxValue : nowMs + durationMs;
            }
            _lastFrameIndex = -1;
        }

        private string _statusText;
        private BubbleKind _statusKind;
        private string _drawnText;
        private BubbleKind _drawnKind;

        /// <summary>A short, playful bubble; never covers 等你确认 / 出错了.</summary>
        public bool Say(string text, long nowMs, int durationMs = 2600)
        {
            if (text == null || Status == PetStatus.Waiting || Status == PetStatus.Error || IsClosing) return false;
            ShowBubble(text, nowMs, durationMs, BubbleKind.Info, false);
            return true;
        }

        public bool HasTransientBubble(long nowMs) { return _bubbleText != null && nowMs < _bubbleUntilMs; }

        // ---- Chat: a mark over her head when you @ her, and room for the speech bubble window ----
        public const int EmoteMs = 1700;
        private string _emote;
        private long _emoteStartMs;

        /// <summary>Pops a mark over her head ("？" she heard her name, "！" a message for her).</summary>
        public void Emote(string mark, long nowMs)
        {
            if (IsClosing) return;
            _emote = mark;
            _emoteStartMs = nowMs;
            _lastFrameIndex = -1;
        }

        public bool EmoteActive(long nowMs) { return _emote != null && nowMs - _emoteStartMs < EmoteMs; }

        /// <summary>While her reply is shown in the speech bubble window, her own small bubble stays hidden.</summary>
        public bool SpeechActive
        {
            get { return _speechActive; }
            set { if (_speechActive != value) { _speechActive = value; _speechStartMs = -1; _lastFrameIndex = -1; } }
        }
        private bool _speechActive;
        private long _speechStartMs = -1;

        // ---------------- talking with her (第二阶段增补: reaction_question / reaction_surprised / speaking) ----------------
        public const string SpeakingAnim = "speaking";
        public static readonly string[] MentionReactions = { "reaction_question", "reaction_surprised" };
        private AnimationInfo _reaction;
        private long _reactionStartMs, _reactionRequestedMs;
        private bool _reactionShown;
        /// <summary>A reaction that can't show yet (climbing out of a box, still decoding) waits this long, then is dropped.</summary>
        public const int ReactionWaitMs = 3000;

        /// <summary>
        /// Plays a one-shot reaction (e.g. when you @ her). It sits on top of her status like the face-to-face bubble,
        /// so the status change right after a message is sent doesn't cut it short. False if she has no such animation.
        /// </summary>
        public bool PlayReaction(string anim, long nowMs)
        {
            if (IsClosing || anim == null || !_catalog.HasAnimation(Character.Id, anim)) return false;
            AnimationInfo a;
            try { a = _catalog.GetAnimation(Character.Id, anim); } catch (Exception) { return false; }
            _cache.TryGet(a, _charPx);   // start decoding now
            _reaction = a;
            _reactionStartMs = nowMs;
            _reactionRequestedMs = nowMs;
            _reactionShown = false;
            _lastFrameIndex = -1;
            return true;
        }

        public bool HasAnimation(string anim) { return _catalog.HasAnimation(Character.Id, anim); }

        /// <summary>The reaction (while it plays) or, while her reply is in the speech bubble, the speaking loop.</summary>
        private AnimationInfo TalkAnimAt(long nowMs, out long startMs, out bool loop)
        {
            startMs = 0; loop = false;
            // Walking, sitting on a box, posing on an icon and Waiting / Error keep their own pictures.
            bool blocked = _walking || _trip != null || _peekClipY >= 0 || _poofStartMs >= 0 || Status == PetStatus.Waiting || Status == PetStatus.Error;
            if (_reaction != null && !_reactionShown)
            {
                // Not on screen yet: start it the moment it can be seen (from the first frame), or give up after a while.
                if (nowMs - _reactionRequestedMs > ReactionWaitMs) { _reaction = null; }
                else if (blocked || !Ready(_reaction)) { _reactionStartMs = nowMs; return null; }
                else _reactionShown = true;
            }
            if (blocked) return null;
            if (_reaction != null)
            {
                long len = 0;
                foreach (var d in _reaction.FrameDurationsMs) len += d;
                if (nowMs - _reactionStartMs < len) { startMs = _reactionStartMs; return _reaction; }
                _reaction = null; _lastFrameIndex = -1;
            }
            if (_speechActive && _catalog.HasAnimation(Character.Id, SpeakingAnim))
            {
                AnimationInfo a;
                try { a = _catalog.GetAnimation(Character.Id, SpeakingAnim); } catch (Exception) { return null; }
                if (!Ready(a)) { _cache.TryGet(a, _charPx); return null; }
                if (_speechStartMs < 0) _speechStartMs = nowMs;
                startMs = _speechStartMs; loop = true; return a;
            }
            return null;
        }

        /// <summary>Screen point just above her head, where a speech bubble's tail points.</summary>
        public Point HeadTop
        {
            get { return new Point(Left + Width / 2, Top + _bubbleH + (int)Math.Round(_charPx * 0.14)); }
        }

        private BubbleKind _bubbleKind;
        private bool _bubbleIsStatus;
        private bool _useStill;

        /// <summary>Status from the agent's events (or simulation). Real states always beat idle/preview.</summary>
        public readonly StatusBoard Board = new StatusBoard();

        /// <summary>
        /// Shows an agent status with the v2 actions + program bubbles (no dedicated frames exist for
        /// waiting / done / error): waiting = idle_breathe + bubble, done = idle_bounce + bubble,
        /// error = still pose + red bubble, thinking = thinking (no baked bubble) + bubble.
        /// </summary>
        public void SetStatus(PetStatus status, long nowMs)
        {
            if (status == Status) return;
            Status = status;
            // Any real status change ends walking and short interactions; the coordinator may start a new one.
            // An icon visit survives Done ↔ idle (it is how a pet celebrates a finished task).
            CancelScript();
            ClearPeek();
            if (_trip != null && (status == PetStatus.Running || status == PetStatus.Done)) { }
            else { CancelTrip(nowMs, null); StopWalk(nowMs, true); }
            _previewState = null;
            _useStill = false;
            _statusText = null;
            if (_bubbleIsStatus) _bubbleText = null;
            switch (status)
            {
                case PetStatus.Working:
                    Play("working", nowMs, 1);
                    ShowBubble(StatusBubbles.Lasting(status), nowMs, 0, BubbleKind.Info, true);   // lasts while working
                    break;
                case PetStatus.Thinking:
                    Play("thinking", nowMs, 1);
                    ShowBubble(StatusBubbles.Lasting(status), nowMs, 0, BubbleKind.Info, true);
                    break;
                case PetStatus.Waiting:
                    Play("idle_breathe", nowMs, 1);
                    ShowBubble("等你确认", nowMs, 0, BubbleKind.Warn, true);
                    break;
                case PetStatus.Done:
                    Play("idle_bounce", nowMs, 1);
                    ShowBubble(Lines.Pick(LineKind.Done, Character.Id), nowMs, 0, BubbleKind.Ok, true);
                    break;
                case PetStatus.Error:
                    _useStill = true;
                    ShowBubble("出错了", nowMs, 0, BubbleKind.Error, true);
                    break;
                default:
                    NextIdle(nowMs);
                    break;
            }
            _lastFrameIndex = -1;
        }

        public static string StatusLabel(PetStatus s)
        {
            switch (s)
            {
                case PetStatus.Working: return "工作中";
                case PetStatus.Thinking: return "思考中";
                case PetStatus.Waiting: return "等待确认";
                case PetStatus.Done: return "刚完成";
                case PetStatus.Error: return "出错";
                default: return "空闲 / 程序运行中";
            }
        }

        public string CurrentState { get { return _anim == null ? null : _anim.State; } }
        public string PreviewState { get { return _previewState; } }

        public void SetPreview(string state, long nowMs)
        {
            CancelScript();
            StopWalk(nowMs, true);
            _previewState = state;
            if (state != null) Play(state, nowMs, 1);
            else NextIdle(nowMs);
        }

        public void ResetIdle(long nowMs) { if (_previewState == null) NextIdle(nowMs); }

        /// <summary>Wakes her if she is dozing (idle_sleep): she breathes awake for a couple of loops, then idles as usual.</summary>
        public void WakeUp(long nowMs) { if (IsSleeping && _catalog.HasAnimation(Character.Id, "idle_breathe")) Play("idle_breathe", nowMs, 2); }

        private void Play(string state, long nowMs, int loops)
        {
            AnimationInfo next;
            try { next = _catalog.GetAnimation(Character.Id, state); }
            catch (Exception ex) { Log.Error("animation load failed " + Character.Id + "/" + state + ": " + ex.Message); return; }
            _pendingLoops = loops;
            if (_anim == null) { _pending = null; StartAnim(next, nowMs); return; }
            // Keep playing the current animation until the next one is decoded (no flash of the still pose).
            _pending = next;
            _cache.TryGet(next, _charPx);
        }

        private AnimationInfo _pending;
        private int _pendingLoops = 1;

        private void StartAnim(AnimationInfo a, long nowMs)
        {
            _anim = a;
            _animStartMs = nowMs;
            _loopsTarget = _pendingLoops;
            _lastFrameIndex = -1;
        }

        private Random _rngIdle;

        /// <summary>
        /// This character's own idle pool from the asset manifest (no rice bowl for Claude), weighted from the global
        /// idle weights; sleep only when enabled. Only the legacy whole-body idle_look counts as turning on the spot.
        /// </summary>
        public void RebuildIdlePool()
        {
            var pool = Character.IdleVariants.Count > 0 ? Character.IdleVariants : _catalog.IdleVariants;
            var weights = IdlePools.Weights(pool, _settings.IdleWeights, _settings.SleepEnabled);
            _idle = new IdleScheduler(weights, _rngIdle, pool.Where(s => Character.IsTurnInPlace(s)).ToList());
        }

        /// <summary>Asleep on the spot (idle_sleep): no wandering off, and social rules leave her alone.</summary>
        public bool IsSleeping
        {
            get { return Status == PetStatus.Running && _anim != null && _anim.State == IdleScheduler.Sleep && _overlay == null && _previewState == null; }
        }

        private void NextIdle(long nowMs)
        {
            string state;
            var mode = _settings.IdleModeFor(Instance.AgentType);
            if (mode != "auto" && _catalog.HasAnimation(Character.Id, mode)) state = mode;
            else
            {
                bool wasTurning = _idle.IsTurn(_idle.Last);
                state = _idle.Next();
                // Looking left and right is how a walk starts: after one look, usually set off right away
                // instead of standing there turning.
                if (wasTurning && Status == PetStatus.Running && CanWander && !_walking && _rngFacing.NextDouble() < LookThenWalkChance)
                {
                    _lookThenWalk = true;
                    _nextWalkCheckMs = nowMs;
                    _plannedDir = 0;
                }
            }
            Play(state, nowMs, _idle.NextLoopCount(state));
        }

        /// <summary>Advances animation/fade and redraws when something visible changed.</summary>
        public void Tick(long nowMs)
        {
            if (_anim == null) NextIdle(nowMs);
            if (_anim == null) return;

            if (_pending != null && (_cache.TryGet(_pending, _charPx) != null || _cache.HasFailed(_pending, _charPx)))
            {
                StartAnim(_pending, nowMs);
                _pending = null;
            }

            // Idle rotation: only when the agent is in a generic/idle state and no preview is forced.
            long elapsed = nowMs - _animStartMs;
            if (_pending == null && _previewState == null && Status == PetStatus.Running && _settings.IdleModeFor(Instance.AgentType) == "auto"
                && AnimationTimeline.LoopsCompleted(_anim.FrameDurationsMs, elapsed) >= _loopsTarget)
            {
                NextIdle(nowMs);
            }

            UpdateAutonomy(nowMs);
            // Peeking only exists while she sits (a script): once that is over she is never left cut off at the box edge.
            if (_peekClipY >= 0 && _script == null) ClearPeek();
            if (_peekClipY >= 0 && _peekGliding) GlidePeek(nowMs);

            AnimationInfo shown = _overlay ?? _anim;
            bool still = _overlay != null ? _overlayStill : _useStill;
            long shownElapsed = _overlay != null ? nowMs - _overlayStartMs : elapsed;
            bool loopShown = true;
            // Icon actions: place / ask / double-click play once and hold their last frame.
            if (_trip != null && _trip.Posing && shown == _overlay && _overlay != null) loopShown = _overlay.Loop;
            long talkStart; bool talkLoop;
            var talk = TalkAnimAt(nowMs, out talkStart, out talkLoop);
            if (talk != null) { shown = talk; still = false; shownElapsed = nowMs - talkStart; loopShown = talkLoop; }
            // Held by the mouse: drag_start → drag_hold → drag_release play over everything (status keeps updating
            // underneath and shows again afterwards).
            long dragStart; bool dragLoop;
            var dragState = _drag.StateAt(nowMs, out dragStart, out dragLoop);
            var dragAnim = dragState != null ? DragAnim(dragState) : null;
            if (dragAnim != null) { shown = dragAnim; still = false; shownElapsed = nowMs - dragStart; loopShown = dragLoop; }
            else if (!_drag.Active && _swing.Angle != 0) _swing.Reset();
            UpdateSwing(nowMs);
            // Shaken left-right (角色摇晕反馈): shake_move by mouse direction, then dizzy_with_stars, then dizzy_recover.
            int forcedFrame = -1;
            var shakeShown = ShakeAnimAt(nowMs, out shownElapsed, out loopShown, out forcedFrame, shownElapsed, loopShown);
            if (shakeShown != null) { shown = shakeShown; still = false; }
            int frameIndex = forcedFrame >= 0 ? Math.Min(forcedFrame, Math.Max(0, shown.FrameCount - 1))
                           : still ? 0 : AnimationTimeline.FrameAt(shown.FrameDurationsMs, shownElapsed, loopShown);
            bool dirty = frameIndex != _lastFrameIndex || shown != _lastShown || Math.Abs(_swing.Angle - _drawnSwing) > 0.05 || _landStartMs >= 0 || IsDizzy || _peekClipY >= 0 || _episode.Active;
            if (_poofStartMs >= 0)
            {
                dirty = true;
                long pt = nowMs - _poofStartMs;
                if (pt >= PoofHalfMs && !_poofMoved)
                {
                    _poofMoved = true;
                    Location = new Point(_poofX, _poofY);   // hidden inside the smoke: she reappears at the new spot
                }
                if (pt >= PoofHalfMs * 2 + PoofTailMs) _poofStartMs = -1;
            }

            if (_fadeDir != 0)
            {
                double t = Math.Min(1.0, (nowMs - _fadeStartMs) / (double)FadeMs);
                _opacity = (byte)Math.Round(255 * (_fadeDir > 0 ? t : 1 - t));
                dirty = true;
                if (t >= 1.0)
                {
                    if (_fadeDir < 0)
                    {
                        _fadeDir = 0;
                        Render(shown, frameIndex, still);
                        var h = FadeOutComplete;
                        if (h != null) h(this);
                        return;
                    }
                    _fadeDir = 0;
                }
            }

            bool transient = _bubbleText != null && nowMs < _bubbleUntilMs;
            string text = transient ? _bubbleText : _statusText;
            bool emoting = EmoteActive(nowMs);
            if (_emote != null) { dirty = true; if (!emoting) _emote = null; }
            if (_speechActive || emoting) text = null;   // the mark or the speech bubble window speaks for her
            var kind = transient ? _bubbleKind : _statusKind;
            if (text != _drawnText || kind != _drawnKind) dirty = true;
            _drawnText = text; _drawnKind = kind;

            var frames = _cache.TryGet(shown, _charPx);
            if ((frames != null) != _lastHadFrames) dirty = true;

            if (dirty && Visible) Render(shown, frameIndex, still);
        }

        private void Render(AnimationInfo shown, int frameIndex, bool still)
        {
            if (_canvas == null || !IsHandleCreated) return;
            var frames = _cache.TryGet(shown, _charPx);
            _lastHadFrames = frames != null;
            _lastShown = shown;
            // Dizzy while held: hold still on the frame her eyes were measured on and draw swirls over them.
            var swirl = _dragging && _dizzy.Dizzy && frames != null && shown.State == DragSequence.Hold ? SwirlFace(shown) : null;
            int pick = FramePick.Choose(still && shown == _anim, frames != null ? frames.Length : 0, frameIndex, swirl != null ? swirl.Frame : -1);
            Bitmap frame = pick >= 0 ? frames[pick] : _cache.GetStill(Character, _charPx);   // still: error pose, or while decoding

            using (var g = Graphics.FromImage(_canvas))
            {
                g.CompositingMode = CompositingMode.SourceCopy;
                g.Clear(Color.Transparent);
                g.CompositingMode = CompositingMode.SourceOver;
                // Landing: squash-and-rebound around the feet, dust at the feet, dizzy stars after a shake.
                long landT = _landStartMs >= 0 ? NowMs - _landStartMs : -1;
                double sqx, sqy;
                Core.Landing.Squash(landT, Core.Landing.Strength(_landKind), out sqx, out sqy);
                double poofScale = PoofScale(NowMs);
                if (poofScale < 1) { sqx *= poofScale; sqy *= poofScale; }
                var landSt = g.Save();
                // Peeking from behind the input box: nothing below the box's top edge is drawn, and she is drawn
                // lower (sunk behind it), popping up a little while you type.
                if (_peekClipY >= 0)
                {
                    g.SetClip(new Rectangle(0, 0, _canvas.Width, Math.Max(0, _peekClipY)));
                    g.TranslateTransform(0, (float)PeekOffset(NowMs));
                }
                if (sqx != 1 || sqy != 1)
                {
                    float fx = frame != null ? frame.Width / 2f : _charPx / 2f, fy = _bubbleH + _charPx * 0.9375f;
                    g.TranslateTransform(fx, fy);
                    g.ScaleTransform((float)sqx, (float)sqy);
                    g.TranslateTransform(-fx, -fy);
                }
                if (frame != null)
                {
                    // Icon on the pet's left, or a social gesture aimed at a partner on the left: the whole frame is
                    // mirrored (as the asset notes allow). idle_look is never mirrored as a substitute for turning.
                    bool mirror = (_trip != null && _trip.Posing && _trip.Mirror && shown == _overlay)
                        || (_overlayMirror && shown == _overlay);
                    if (mirror)
                    {
                        var st = g.Save();
                        g.TranslateTransform(frame.Width, 0);
                        g.ScaleTransform(-1, 1);
                        g.DrawImage(frame, 0, _bubbleH, frame.Width, frame.Height);
                        g.Restore(st);
                    }
                    else if (_swing.Angle != 0)
                    {
                        // Held: sway around the point the mouse holds, so that point stays under the cursor.
                        var st = g.Save();
                        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                        g.TranslateTransform(_dragOffset.X, _dragOffset.Y);
                        g.RotateTransform((float)_swing.Angle);
                        g.TranslateTransform(-_dragOffset.X, -_dragOffset.Y);
                        g.DrawImage(frame, 0, _bubbleH, frame.Width, frame.Height);
                        if (swirl != null) DrawSwirlEyes(g, frame, swirl, NowMs);
                        g.Restore(st);
                    }
                    else
                    {
                        g.DrawImage(frame, 0, _bubbleH, frame.Width, frame.Height);
                        if (swirl != null) DrawSwirlEyes(g, frame, swirl, NowMs);
                    }
                    _drawnSwing = _swing.Angle;
                }
                g.Restore(landSt);
                if (landT >= 0) DrawLandingEffects(g, landT);
                if (_poofStartMs >= 0) DrawPoof(g, NowMs - _poofStartMs);
                else if (_dragging && _dizzy.Dizzy) DrawDizzyStars(g, NowMs - _dizzySinceMs, 255);
                if (_drawnText != null) DrawBubble(g, _drawnText, _drawnKind);
                if (_emote != null) DrawEmote(g, _emote, NowMs - _emoteStartMs);
                if (Instance.Simulated && _settings.ShowSimulatedTag) DrawTag(g, "模拟");
            }
            Native.SetLayeredBitmap(Handle, _canvas, Location, _opacity);
            _lastFrameIndex = frameIndex;
        }

        private void DrawBubble(Graphics g, string text, BubbleKind bubbleKind)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            float fontPx = Math.Max(11f, _charPx * 0.055f);
            using (var font = new Font("Microsoft YaHei UI", fontPx, FontStyle.Regular, GraphicsUnit.Pixel))
            {
                float maxW = _canvas.Width - 8;
                var sz = g.MeasureString(text, font, (int)maxW - 16);
                float w = Math.Min(maxW, sz.Width + 16), h = sz.Height + 10;
                float tail = Math.Max(6f, _charPx * 0.03f);
                float x = (_canvas.Width - w) / 2f;
                float y = Math.Max(2f, _bubbleH - h - tail + _charPx * 0.06f);
                Color fillC, penC, textC;
                BubbleColors(bubbleKind, out fillC, out penC, out textC);
                using (var path = RoundRect(x, y, w, h, Math.Min(10f, h / 2)))
                using (var fill = new SolidBrush(fillC))
                using (var pen = new Pen(penC, Math.Max(1.2f, _charPx / 200f)))
                using (var textBrush = new SolidBrush(textC))
                {
                    var tailPts = new[] { new PointF(_canvas.Width / 2f - tail, y + h - 1), new PointF(_canvas.Width / 2f + tail, y + h - 1), new PointF(_canvas.Width / 2f, y + h + tail) };
                    g.FillPath(fill, path);
                    g.DrawPath(pen, path);
                    g.FillPolygon(fill, tailPts);
                    g.DrawLine(pen, tailPts[0], tailPts[2]);
                    g.DrawLine(pen, tailPts[1], tailPts[2]);
                    g.DrawString(text, font, textBrush, new RectangleF(x + 8, y + 5, w - 16, h - 10));
                }
            }
        }

        private void DrawEmote(Graphics g, string mark, long t)
        {
            if (t < 0 || t >= EmoteMs) return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            // Pop in (overshoot), a small bob, fade out at the end.
            double pop = t < 160 ? t / 160.0 * 1.3 : t < 280 ? 1.3 - (t - 160) / 120.0 * 0.3 : 1.0;
            double bob = Math.Sin(t / 140.0) * _charPx * 0.012;
            int alpha = t > EmoteMs - 300 ? (int)(255 * (EmoteMs - t) / 300.0) : 255;
            float size = (float)(_charPx * 0.26 * pop);
            if (size < 1) return;
            float cx = _canvas.Width * 0.70f, cy = (float)(_bubbleH * 0.62 + bob);
            using (var path = new GraphicsPath())
            using (var family = new FontFamily("Microsoft YaHei UI"))
            {
                var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                path.AddString(mark, family, (int)FontStyle.Bold, size, new PointF(cx, cy), fmt);
                bool question = mark == "？" || mark == "?";
                var fillC = question ? Color.FromArgb(alpha, 70, 140, 230) : Color.FromArgb(alpha, 245, 150, 20);
                using (var outline = new Pen(Color.FromArgb(alpha, 255, 255, 255), Math.Max(3f, size * 0.16f)) { LineJoin = LineJoin.Round })
                using (var edge = new Pen(Color.FromArgb(alpha, 60, 50, 40), Math.Max(1f, size * 0.04f)))
                using (var fill = new SolidBrush(fillC))
                {
                    g.DrawPath(outline, path);
                    g.FillPath(fill, path);
                    g.DrawPath(edge, path);
                }
            }
        }

        private static void BubbleColors(BubbleKind k, out Color fill, out Color pen, out Color text)
        {
            switch (k)
            {
                case BubbleKind.Warn:
                    fill = Color.FromArgb(245, 255, 236, 179); pen = Color.FromArgb(230, 214, 140, 20); text = Color.FromArgb(255, 110, 60, 0); break;
                case BubbleKind.Ok:
                    fill = Color.FromArgb(245, 214, 245, 214); pen = Color.FromArgb(230, 60, 150, 70); text = Color.FromArgb(255, 20, 90, 30); break;
                case BubbleKind.Error:
                    fill = Color.FromArgb(250, 255, 222, 222); pen = Color.FromArgb(255, 210, 40, 40); text = Color.FromArgb(255, 170, 0, 0); break;
                default:
                    fill = Color.FromArgb(240, 255, 255, 255); pen = Color.FromArgb(200, 90, 90, 110); text = Color.FromArgb(255, 40, 40, 55); break;
            }
        }

        private void DrawTag(Graphics g, string text)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            float fontPx = Math.Max(10f, _charPx * 0.045f);
            using (var font = new Font("Microsoft YaHei UI", fontPx, FontStyle.Bold, GraphicsUnit.Pixel))
            {
                var sz = g.MeasureString(text, font);
                float x = 4, y = _canvas.Height - sz.Height - 8;
                using (var path = RoundRect(x, y, sz.Width + 8, sz.Height + 4, 6))
                using (var fill = new SolidBrush(Color.FromArgb(210, 230, 120, 40)))
                using (var tb = new SolidBrush(Color.White))
                {
                    g.FillPath(fill, path);
                    g.DrawString(text, font, tb, x + 4, y + 2);
                }
            }
        }

        private static GraphicsPath RoundRect(float x, float y, float w, float h, float r)
        {
            var p = new GraphicsPath();
            float d = r * 2;
            p.AddArc(x, y, d, d, 180, 90);
            p.AddArc(x + w - d, y, d, d, 270, 90);
            p.AddArc(x + w - d, y + h - d, d, d, 0, 90);
            p.AddArc(x, y + h - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        // ---------- Mouse: poke, drag (with lines), wheel, context menu ----------
        private bool _pressing;
        private Point _pressScreen;
        private long _lastDragLineMs;
        public event Action<PetWindow, int> WheelResize;

        /// <summary>Same clock as the app's tick (bubble timers compare against it).</summary>
        public Func<long> Clock;
        private long NowMs { get { return Clock != null ? Clock() : Environment.TickCount; } }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            _pressing = true;
            _pressScreen = Cursor.Position;
            _dragOffset = e.Location;
            Capture = true;
            // Warm the pick-up frames so they are ready if this becomes a drag.
            var ds = DragAnim(DragSequence.Start); if (ds != null) _cache.TryGet(ds, _charPx);
            var dh = DragAnim(DragSequence.Hold); if (dh != null) _cache.TryGet(dh, _charPx);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!_pressing) return;
            var screen = Cursor.Position;
            long now = NowMs;
            if (!_dragging)
            {
                int dx = screen.X - _pressScreen.X, dy = screen.Y - _pressScreen.Y;
                if (dx * dx + dy * dy < 25 || _settings.LockPosition) return;   // still a click (or locked)
                // Picked up: stop whatever it was doing on its own and complain a little.
                CancelScript();
                StopWalk(now, false);
                CancelTrip(now, null);
                _dragging = true;
                _drag.PickUp(now);
                ClearPeek();
                _pickedUpMs = now; _peakSpeed256 = 0; _speedLastY = screen.Y; _landStartMs = -1; _dizzy.Reset(); _shake.Reset(); _episode.End();
                _swing.Reset(); _swingLastMs = 0; _swingLastX = screen.X; _cursorVx = 0;
                var dr = DragAnim(DragSequence.Release); if (dr != null) _cache.TryGet(dr, _charPx);
                _lastFrameIndex = -1;
                Say(Lines.Pick(LineKind.DragStart, Character.Id), now, 2400);
                _lastDragLineMs = now;
            }
            Location = new Point(screen.X - _dragOffset.X, screen.Y - _dragOffset.Y);
            if (now - _lastDragLineMs > 4500)
            {
                Say(Lines.Pick(LineKind.DragLong, Character.Id), now, 2400);
                _lastDragLineMs = now;
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Left && _pressing)
            {
                _pressing = false;
                Capture = false;
                long now = NowMs;
                if (_dragging) EndDrag(now, true);
                else Poke(now);
            }
            else if (e.Button == MouseButtons.Right && MenuFactory != null)
            {
                var menu = MenuFactory(this);
                if (menu != null)
                {
                    // The pet window never takes focus (WS_EX_NOACTIVATE), so the menu must become the foreground
                    // window itself; otherwise a click elsewhere doesn't deactivate the app and the menu stays open.
                    menu.Closed += (s, a) => BeginInvoke(new Action(menu.Dispose));
                    menu.Show(Cursor.Position);
                    Native.SetForegroundWindow(menu.Handle);
                }
            }
        }

        // ---------------- landing feedback ----------------
        private long _landStartMs = -1;
        private LandingKind _landKind;
        private long _pickedUpMs;
        private double _peakSpeed256;
        private int _speedLastY;
        public LandingKind LastLanding { get { return _landKind; } }
        public bool IsLanding { get { return _landStartMs >= 0; } }

        private void TrackDragSpeed(long nowMs, int x, int y, long dt)
        {
            if (dt <= 0) return;
            double vx = (x - _swingLastX) * 1000.0 / dt, vy = (y - _speedLastY) * 1000.0 / dt;
            _speedLastY = y;
            double v256 = Math.Sqrt(vx * vx + vy * vy) * 256.0 / Math.Max(64, _charPx);
            // Ignore single-tick spikes from a stalled tick: average with the previous peak sample.
            if (v256 > _peakSpeed256 && dt >= 10) _peakSpeed256 = Math.Max(_peakSpeed256, v256 * 0.85);
            if (HasShakeAssets) return;   // the drawn shake/dizzy pack replaces the speed meter and code-drawn eyes
            bool was = _dizzy.Dizzy;
            if (_dizzy.Update(v256, dt) && !was)
            {
                _dizzySinceMs = nowMs;
                Log.Info("dizzy " + Character.Id + " (shaken)");
                if (nowMs - _lastDizzyLineMs > 3000) { Say(Lines.Pick(LineKind.Dizzy, Character.Id), nowMs, 2400); _lastDizzyLineMs = nowMs; }
            }
        }

        // ---------------- Magic poof: vanish in a puff of smoke, reappear somewhere else in another ----------------
        public const int PoofHalfMs = 420, PoofTailMs = 380;
        private long _poofStartMs = -1;
        private int _poofX, _poofY;
        private bool _poofMoved;
        public bool IsPoofing { get { return _poofStartMs >= 0; } }

        /// <summary>Vanishes in magic smoke and reappears with the window at (x, y). Not while held, peeking or fading.</summary>
        public bool PoofTo(int x, int y, long nowMs)
        {
            if (_dragging || _peekClipY >= 0 || _fadeDir != 0 || IsClosing || !Visible || _poofStartMs >= 0) return false;
            StopMoving(nowMs);
            if (_walking) StopWalk(nowMs, true);
            _poofX = x; _poofY = y; _poofMoved = false; _poofStartMs = nowMs;
            return true;
        }

        /// <summary>She shrinks into the smoke, then grows back out of the second puff.</summary>
        private double PoofScale(long nowMs)
        {
            if (_poofStartMs < 0) return 1;
            long t = nowMs - _poofStartMs;
            if (t < PoofHalfMs) return Math.Max(0.02, 1 - Ease(t / (double)PoofHalfMs));
            if (t < PoofHalfMs * 2) return Math.Max(0.02, Ease((t - PoofHalfMs) / (double)PoofHalfMs));
            return 1;
        }

        private static double Ease(double p) { p = Math.Max(0, Math.Min(1, p)); return p * p * (3 - 2 * p); }

        /// <summary>A lilac cloud around her body with a few sparkles; each half swells and thins out.</summary>
        private void DrawPoof(Graphics g, long t)
        {
            bool second = t >= PoofHalfMs;
            double p = second ? Math.Min(1, (t - PoofHalfMs) / (double)(PoofHalfMs + PoofTailMs)) : t / (double)PoofHalfMs;
            // First half: the cloud builds up (dense at the end). Second half: it is dense at first, then drifts apart.
            double density = second ? 1 - p : Math.Min(1, p * 1.6);
            double spread = second ? 0.75 + 0.6 * p : 0.35 + 0.4 * p;
            float cx = _charPx / 2f, cy = _bubbleH + _charPx * 0.58f;
            var old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var rnd = new Random(second ? 7 : 3);
            for (int i = 0; i < 14; i++)
            {
                double a = rnd.NextDouble() * Math.PI * 2, d = (0.15 + rnd.NextDouble() * 0.85) * spread;
                float r = _charPx * (float)(0.07 + rnd.NextDouble() * 0.07) * (float)(0.7 + 0.5 * spread);
                float x = cx + (float)(Math.Cos(a) * d * _charPx * 0.32), y = cy + (float)(Math.Sin(a) * d * _charPx * 0.36) - (float)(second ? p * _charPx * 0.08 : 0);
                int alpha = (int)(210 * density * (0.6 + 0.4 * rnd.NextDouble()));
                int tint = rnd.Next(3);
                var col = tint == 0 ? Color.FromArgb(alpha, 236, 228, 250) : tint == 1 ? Color.FromArgb(alpha, 214, 200, 240) : Color.FromArgb(alpha, 246, 242, 252);
                using (var b = new SolidBrush(col)) g.FillEllipse(b, x - r, y - r, r * 2, r * 2);
            }
            int sa = (int)(255 * Math.Min(1, density * 1.3));
            if (sa > 10)
                using (var star = new SolidBrush(Color.FromArgb(sa, 255, 214, 90)))
                    for (int i = 0; i < 5; i++)
                    {
                        double a = t / 260.0 + i * Math.PI * 2 / 5;
                        float sx = cx + (float)(Math.Cos(a) * _charPx * 0.30 * spread), sy = cy + (float)(Math.Sin(a) * _charPx * 0.30 * spread);
                        g.FillPolygon(star, StarPoints(sx, sy, _charPx * 0.03f));
                    }
            g.SmoothingMode = old;
        }

        private void DrawLandingEffects(Graphics g, long t)
        {
            float cx = _charPx / 2f, feet = _bubbleH + _charPx * 0.9375f;
            var dust = Core.Landing.Dust(t);
            if (dust.HasValue)
            {
                double p = dust.Value;
                int alpha = (int)(150 * (1 - p));
                int puffs = _landKind == LandingKind.Normal ? 4 : 6;
                using (var b = new SolidBrush(Color.FromArgb(alpha, 205, 200, 190)))
                {
                    for (int i = 0; i < puffs; i++)
                    {
                        int side = i % 2 == 0 ? -1 : 1;
                        float spread = _charPx * (0.10f + 0.05f * (i / 2)) + (float)(p * _charPx * 0.16);
                        float r = _charPx * (0.030f + 0.012f * (i / 2)) * (float)(0.6 + p);
                        float y = feet - (float)(p * _charPx * 0.05) - r * 0.6f - (i / 2) * 2f;
                        g.FillEllipse(b, cx + side * spread - r, y - r * 0.7f, r * 2, r * 1.4f);
                    }
                }
            }
            if (_landKind == LandingKind.Shaken && t < Core.Landing.DizzyMs && !HasShakeAssets)
                DrawDizzyStars(g, t, t > Core.Landing.DizzyMs - 400 ? (int)(255 * (Core.Landing.DizzyMs - t) / 400.0) : 255);
            if (t >= Math.Max(Core.Landing.SquashMs, _landKind == LandingKind.Shaken ? Core.Landing.DizzyMs : Core.Landing.DustMs)) _landStartMs = -1;
        }

        /// <summary>Three little stars circling over her head.</summary>
        private void DrawDizzyStars(Graphics g, long t, int alpha)
        {
            float cx = _charPx / 2f;
            {
                float headY = _bubbleH + _charPx * 0.16f;
                double baseAngle = t / 1000.0 * 2 * Math.PI * 0.9;
                using (var star = new SolidBrush(Color.FromArgb(alpha, 255, 205, 60)))
                using (var edge = new Pen(Color.FromArgb(alpha, 200, 140, 20), Math.Max(1f, _charPx / 256f)))
                {
                    for (int i = 0; i < 3; i++)
                    {
                        double a = baseAngle + i * 2 * Math.PI / 3;
                        float sx = cx + (float)Math.Cos(a) * _charPx * 0.13f;
                        float sy = headY + (float)Math.Sin(a) * _charPx * 0.035f;
                        var pts = StarPoints(sx, sy, _charPx * 0.028f);
                        g.FillPolygon(star, pts);
                        g.DrawPolygon(edge, pts);
                    }
                }
            }
        }

        // ---------------- dizzy while shaken ----------------
        private readonly DizzyMeter _dizzy = new DizzyMeter();
        private long _dizzySinceMs, _lastDizzyLineMs;
        private Color? _skin;
        public bool IsDizzy { get { long s; return _dragging && (_dizzy.Dizzy || _episode.PhaseAt(NowMs, out s) == DizzyPhase.Dizzy); } }

        // ---------------- shake → dizzy (drawn pack 角色摇晕反馈_v1) ----------------
        private readonly ShakeDetector _shake = new ShakeDetector();
        private readonly DizzyEpisode _episode = new DizzyEpisode();
        private double _shakeVx256;
        private long _shakeMoveMs = -100000;
        public DizzyPhase ShakePhase { get { long s; return _episode.PhaseAt(NowMs, out s); } }

        private bool HasShakeAssets { get { return _settings.ShakeDizzyEnabled && DragAnim("dizzy_with_stars") != null; } }

        private void TrackShake(long nowMs, int x, long dt)
        {
            if (!HasShakeAssets) return;
            double vx = dt > 0 ? (x - _swingLastX) * 1000.0 / dt * 256.0 / Math.Max(64, _charPx) : 0;
            if (x != _swingLastX) { _shakeVx256 = vx; _shakeMoveMs = nowMs; }
            if (!_shake.Update(nowMs, x, _charPx)) return;
            _shake.Reset();
            if (!_episode.Trigger(nowMs, DragLength("dizzy_recover"), _settings.ShakeDizzyGentle)) return;
            Log.Info("dizzy " + Character.Id + " (shaken left-right)");
            if (nowMs - _lastDizzyLineMs > 3000) { Say(Lines.Pick(LineKind.Dizzy, Character.Id), nowMs, 2400); _lastDizzyLineMs = nowMs; }
            var r = DragAnim("dizzy_recover"); if (r != null) _cache.TryGet(r, _charPx);
        }

        /// <summary>The shake/dizzy animation to show instead of the normal held pose, or null.</summary>
        private AnimationInfo ShakeAnimAt(long nowMs, out long elapsed, out bool loop, out int forcedFrame, long elapsedIn, bool loopIn)
        {
            elapsed = elapsedIn; loop = loopIn; forcedFrame = -1;
            if (!_dragging || !HasShakeAssets) return null;
            long phaseStart;
            var phase = _episode.PhaseAt(nowMs, out phaseStart);
            bool calm = MotionAllowed != null && !MotionAllowed();
            if (phase == DizzyPhase.Dizzy)
            {
                if (calm) { var h = DragAnim("dizzy_hold"); if (h != null) { forcedFrame = 0; return h; } }
                elapsed = nowMs - phaseStart; loop = true;
                return DragAnim("dizzy_with_stars");
            }
            if (phase == DizzyPhase.Recover)
            {
                var r = DragAnim("dizzy_recover");
                if (r != null) { elapsed = nowMs - phaseStart; loop = false; return r; }
                return null;
            }
            if (calm || _settings.ShakeDizzyGentle) return null;
            int f = ShakeFrames.For(_shakeVx256, nowMs - _shakeMoveMs);
            var s = f >= 0 ? DragAnim("shake_move") : null;
            if (s != null) forcedFrame = f;
            return s;
        }
        public double DizzyLevel { get { return _dizzy.Level; } }

        /// <summary>The face to draw swirl eyes on: only for the pack the eye positions were measured on.</summary>
        private DizzyFace SwirlFace(AnimationInfo hold)
        {
            if (hold == null || hold.Directory == null || hold.Directory.IndexOf("角色拖拽反馈_v2", StringComparison.Ordinal) < 0) return null;
            var f = DizzyFaces.For(Character.Id);
            return f != null && f.Frame < hold.FrameCount ? f : null;
        }

        /// <summary>Spiral "@@" eyes over the frame, in the same transform as the frame (so they sway with her).</summary>
        private void DrawSwirlEyes(Graphics g, Bitmap frame, DizzyFace f, long nowMs)
        {
            float s = frame.Width / 512f;
            if (!_skin.HasValue)
            {
                // Skin colour just below the left eye, read once from her own frame.
                int sx = Math.Min(frame.Width - 1, (int)(f.LX * s)), sy = Math.Min(frame.Height - 1, (int)((f.LY + f.R * 1.5) * s));
                var c = frame.GetPixel(sx, sy);
                _skin = Color.FromArgb(255, c.R, c.G, c.B);
            }
            var old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            double spin = nowMs / 1000.0 * 2 * Math.PI * 0.8;
            using (var skin = new SolidBrush(_skin.Value))
            using (var pen = new Pen(Color.FromArgb(255, 70, 45, 60), Math.Max(1.2f, f.R * s / 6.5f)))
            {
                pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round;
                foreach (var e in new[] { new PointF(f.LX * s, _bubbleH + f.LY * s), new PointF(f.RX * s, _bubbleH + f.RY * s) })
                {
                    float r = f.R * s;
                    g.FillEllipse(skin, e.X - r * 1.05f, e.Y - r * 1.2f, r * 2.1f, r * 2.4f);
                    var pts = new List<PointF>();
                    for (double a = 0; a <= 6 * Math.PI; a += 0.15)
                    {
                        double rr = r * 0.95 * a / (6 * Math.PI);
                        pts.Add(new PointF(e.X + (float)(Math.Cos(a + spin) * rr), e.Y + (float)(Math.Sin(a + spin) * rr * 1.1)));
                    }
                    g.DrawLines(pen, pts.ToArray());
                }
            }
            g.SmoothingMode = old;
        }

        private static PointF[] StarPoints(float cx, float cy, float r)
        {
            var pts = new PointF[10];
            for (int i = 0; i < 10; i++)
            {
                double a = -Math.PI / 2 + i * Math.PI / 5;
                float rr = i % 2 == 0 ? r : r * 0.45f;
                pts[i] = new PointF(cx + (float)Math.Cos(a) * rr, cy + (float)Math.Sin(a) * rr);
            }
            return pts;
        }

        /// <summary>Let go (or lost the mouse): release animation once, then the latest status shows again.</summary>
        private void EndDrag(long now, bool sayLine)
        {
            _dragging = false;
            _drag.LetGo(now);
            _lastFrameIndex = -1;
            _landKind = _dizzy.Dizzy || _episode.Active ? LandingKind.Shaken : Core.Landing.Classify(now - _pickedUpMs, _peakSpeed256);
            _dizzy.Reset(); _shake.Reset(); _episode.End();
            _landStartMs = MotionAllowed == null || MotionAllowed() ? now : -1;
            Log.Info("landed " + Character.Id + " " + _landKind + " held=" + (now - _pickedUpMs) + "ms peak=" + (int)_peakSpeed256 + "px/s");
            if (sayLine) Say(Lines.Pick(Core.Landing.LineFor(_landKind), Character.Id), now, 2400);
            var h = DragFinished;
            if (h != null) h(this);
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            // Capture taken away mid-drag (Alt+Tab, a system dialog…): finish the drag cleanly, don't get stuck.
            if (_pressing && !Capture)
            {
                _pressing = false;
                if (_dragging) EndDrag(NowMs, false);
            }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            var h = WheelResize;
            if (h != null && e.Delta != 0) h(this, e.Delta > 0 ? 1 : -1);
        }

        /// <summary>Click without dragging: a line and, when idle, a little hop.</summary>
        private void Poke(long now)
        {
            if (!Say(Lines.Pick(LineKind.Poke, Character.Id), now, 2200)) return;
            if (Status == PetStatus.Running && _script == null && !_walking && _trip == null && _previewState == null)
                PlayScript(new List<Beat> { new Beat { AtMs = 0, DurationMs = 1200, Anim = "idle_bounce" } }, now);
            _nextChatMs = -1;
        }

        public bool IsDragging { get { return _dragging; } }

        // ---------------- autonomy: idle walk + chatter + pair interaction scripts ----------------
        public bool IsWalking { get { return _walking; } }
        public bool InInteraction { get { return _script != null; } }
        public int BubbleH { get { return _bubbleH; } }

        /// <summary>The character's body on screen (for collisions), not the transparent margins or bubble area.</summary>
        public IntRect Body { get { return Collision.Body(Left, Top, _charPx, _bubbleH); } }

        /// <summary>Other pets that block walking (bodies can't overlap).</summary>
        public Func<PetWindow, IEnumerable<PetWindow>> Neighbors;
        /// <summary>Raised when this pet's walk ran into another pet (it stopped in front of it).</summary>
        public event Action<PetWindow, PetWindow> Bumped;

        /// <summary>True while the pet can't take part in a new pair interaction.</summary>
        public bool IsBusy
        {
            get { return _walking || _script != null || _trip != null || _dragging || _drag.Active || _previewState != null || IsClosing || !Visible || IsSleeping; }
        }

        public bool InScript { get { return _script != null; } }
        /// <summary>Dragged, previewing, hidden or closing: can't take part in a group show.</summary>
        public bool Unavailable { get { return _dragging || _drag.Active || _previewState != null || IsClosing || !Visible; } }

        // ---------------- encouragement visits (v4) ----------------
        private bool _visiting;
        public bool IsVisiting { get { return _visiting; } }
        /// <summary>Asks the app whether this idle walk should become a visit to a working companion.</summary>
        public Func<PetWindow, bool> VisitRequest;
        public event Action<PetWindow> VisitArrived;

        /// <summary>Walks next to a working companion (the app chose the spot); on arrival raises VisitArrived.</summary>
        /// <param name="asked">You asked for it: also in stay / follow mode.</param>
        public bool StartVisit(double x, double y, long nowMs, bool asked = false)
        {
            if (!(asked ? CanMove : CanWander) || _walking || _trip != null) return false;
            _walkArea = AreaProvider != null ? AreaProvider(this) : new IntRect(Left - 1000, Top - 1000, Width + 2000, Height + 2000);
            _walkTX = Math.Max(_walkArea.X, Math.Min(_walkArea.Right - Width, x));
            _walkTY = Math.Max(_walkArea.Y, Math.Min(_walkArea.Bottom - Height, y));
            int dir = Walker.Facing(_walkTX - Left, _walkTY - Top, _lastWalkDir != 0 ? _lastWalkDir : 1);
            if (WalkAnim(dir) == null) return false;
            _forcedWalk = asked;
            _visiting = true;
            StartWalk(nowMs, dir);
            if (!_walking) { _visiting = false; return false; }
            if (Math.Abs(_walkTX - Left) < 1 && Math.Abs(_walkTY - Top) < 1)
            {
                // Already there: arrive on the next message-loop turn, after the caller has recorded the visit.
                StopWalk(nowMs, true);
                _visiting = true;
                BeginInvoke(new Action(() => { if (!_visiting || IsDisposed) return; var h = VisitArrived; if (h != null) h(this); }));
            }
            return true;
        }

        /// <summary>Ends a visit (walk or cheering) and returns to the pet's own state.</summary>
        public void CancelVisit(long nowMs)
        {
            if (_visiting && _walking) StopWalk(nowMs, true);
            _visiting = false;
            CancelScript();
            ClearPeek();
        }

        /// <summary>Drops whatever she is doing on her own (walk, trip, nap, script, peeking) because you asked for something else.</summary>
        public void FreeUp(long nowMs)
        {
            CancelTrip(nowMs, null);
            StopWalk(nowMs, true);
            CancelVisit(nowMs);
            WakeUp(nowMs);
        }

        // ---------------- peeking from behind the input box ----------------
        private int _peekClipY = -1;
        private long _peekSinkMs, _peekRiseMs = -1, _peekLiftMs;
        private double _peekLift;
        private bool _peekTyping;
        public bool IsPeeking { get { return _peekClipY >= 0; } }
        public bool PeekRiseDone { get { return _peekRiseMs >= 0 && NowMs - _peekRiseMs >= Peek.RiseMs; } }

        /// <summary>Sinks behind the line <paramref name="boxTopScreen"/> (screen y of the box's top edge).</summary>
        public void BeginPeek(int boxTopScreen, long nowMs)
        {
            _peekEdgeScreen = boxTopScreen; _peekGliding = false;
            _peekClipY = Math.Max(0, Peek.ClipY(boxTopScreen, Top));
            _peekSinkMs = nowMs; _peekRiseMs = -1; _peekLift = 0; _peekLiftMs = nowMs; _peekTyping = false; _typingReact.Reset();
            _lastFrameIndex = -1;
        }

        // The box grew or shrank under her (more lines typed): the edge line jumps there at once, she glides after it.
        private int _peekEdgeScreen;
        private bool _peekGliding;
        private double _peekGX, _peekGY, _peekTX, _peekTY;
        private long _peekGlideMs;

        /// <summary>Moves her (window top-left x, y) to keep peeking over a box edge that is now at screen y <paramref name="edgeScreen"/>.</summary>
        public void MovePeek(double x, double y, int edgeScreen, long nowMs)
        {
            if (_peekClipY < 0) return;
            if (!_peekGliding) { _peekGX = Left; _peekGY = Top; }
            _peekTX = x; _peekTY = y; _peekEdgeScreen = edgeScreen;
            _peekGliding = true; _peekGlideMs = nowMs;
            _peekClipY = Math.Max(0, Peek.ClipY(_peekEdgeScreen, Top));
            _lastFrameIndex = -1;
        }

        private void GlidePeek(long nowMs)
        {
            double dt = nowMs - _peekGlideMs;
            _peekGlideMs = nowMs;
            _peekGX = Peek.Glide(_peekGX, _peekTX, dt);
            _peekGY = Peek.Glide(_peekGY, _peekTY, dt);
            int nx = (int)Math.Round(_peekGX), ny = (int)Math.Round(_peekGY);
            if (nx != Left || ny != Top) Location = new Point(nx, ny);
            _peekClipY = Math.Max(0, Peek.ClipY(_peekEdgeScreen, Top));
            if (_peekGX == _peekTX && _peekGY == _peekTY) _peekGliding = false;
        }

        /// <summary>Climbs back out (then the app ends the visit).</summary>
        public void EndPeek(long nowMs) { if (_peekClipY >= 0 && _peekRiseMs < 0) _peekRiseMs = nowMs; }

        private void ClearPeek() { _peekGliding = false; if (_peekClipY >= 0) { _peekClipY = -1; _peekRiseMs = -1; _lastFrameIndex = -1; } }

        /// <summary>Back to full height at once (the visit is over).</summary>
        public void ClearPeekNow() { ClearPeek(); }

        /// <summary>You are typing into her agent (or stopped): pop up and nod, or settle back.</summary>
        public void SetPeekTyping(bool typing, long nowMs)
        {
            // A line as soon as you start, then one every 5 s while new input keeps coming.
            if (_peekRiseMs < 0 && _typingReact.Due(nowMs, typing))
            {
                string line = Lines.Pick(LineKind.Typing, Character.Id);
                for (int i = 0; i < 4 && line == _lastTypingLine; i++) line = Lines.Pick(LineKind.Typing, Character.Id);
                _lastTypingLine = line;
                Say(line, nowMs, 2600);
                Log.Info("typing reaction " + Character.Id);
                _peekHopMs = nowMs;
            }
            _peekTyping = typing;
        }
        private readonly TypingReactions _typingReact = new TypingReactions();
        private long _peekHopMs = -100000;
        private string _lastTypingLine;

        private double PeekOffset(long nowMs)
        {
            _peekLift = Peek.StepLift(_peekLift, _peekTyping, _charPx, nowMs - _peekLiftMs);
            _peekLiftMs = nowMs;
            // Each reaction: a quick extra hop on top of the typing lift.
            double hop = Peek.Hop(nowMs - _peekHopMs, _charPx);
            return Peek.Offset(nowMs, _peekSinkMs, _peekRiseMs, Peek.SinkDepth(_charPx), _peekLift + hop, _charPx, _peekTyping);
        }

        /// <summary>Movement is allowed only for an idle, visible, unlocked, undragged pet with motion allowed.</summary>
        public bool CanMove
        {
            get
            {
                return Status == PetStatus.Running && _previewState == null && _poofStartMs < 0 && !_dragging && !_drag.Active && !_settings.LockPosition
                    && Visible && !IsClosing && _script == null && _fadeDir == 0
                    && (MotionAllowed == null || MotionAllowed());
            }
        }

        public bool CanWander { get { return CanMove && _settings.ModeFor(Instance.AgentType) == MoveModes.Wander; } }
        private bool CanFollow { get { return CanMove && _settings.ModeFor(Instance.AgentType) == MoveModes.Follow; } }

        /// <summary>Follow mode: where this pet should stand now (window position and the work area under the cursor), or null.</summary>
        public Func<PetWindow, FollowGoal> FollowTarget;
        private bool _following;
        public bool IsFollowing { get { return _following; } }
        private long _followRetryMs;
        private double[] _followBlockedAt;

        // ---------------- picked up by the mouse ----------------
        private DragSequence _drag;
        private readonly DragSwing _swing = new DragSwing();
        private double _drawnSwing;
        private long _swingLastMs;
        private int _swingLastX;
        private double _cursorVx;

        private AnimationInfo DragAnim(string state)
        {
            try { return _catalog.HasAnimation(Character.Id, state) ? _catalog.GetAnimation(Character.Id, state) : null; }
            catch (Exception) { return null; }
        }

        private int DragLength(string state)
        {
            var a = DragAnim(state);
            return a != null && a.FrameCount > 0 ? a.TotalDurationMs : -1;
        }

        public bool HasDragAnimations { get { return DragAnim(DragSequence.Hold) != null; } }
        /// <summary>The drag animation playing now (drag_start / drag_hold / drag_release), or null.</summary>
        public string DragState { get { long s; bool l; return _drag.StateAt(NowMs, out s, out l); } }
        public double SwingAngle { get { return _swing.Angle; } }

        private void UpdateSwing(long nowMs)
        {
            if (!_dragging) { if (!_drag.Active) return; _cursorVx = 0; }
            else
            {
                int x = Cursor.Position.X;
                long dt = nowMs - _swingLastMs;
                if (dt > 0 && _swingLastMs > 0) { TrackDragSpeed(nowMs, x, Cursor.Position.Y, dt); TrackShake(nowMs, x, dt); _cursorVx = (x - _swingLastX) * 1000.0 / dt; }
                _swingLastX = x;
            }
            long d = _swingLastMs > 0 ? nowMs - _swingLastMs : 0;
            _swingLastMs = nowMs;
            var hold = DragAnim(DragSequence.Hold);
            _swing.Update(hold != null ? hold.Personality : null, _cursorVx, d, _charPx);
        }

        /// <summary>
        /// The walk cycle for a heading: walk_up (back view) / walk_down (front view) when <paramref name="vert"/> asks
        /// for one and the pack has it (v6 上下行走增补), otherwise walk_left / walk_right by <paramref name="dir"/>.
        /// </summary>
        private AnimationInfo WalkAnim(int dir, int vert = 0)
        {
            if (vert != 0)
            {
                var up = vert < 0 ? "walk_up" : "walk_down";
                try { if (_catalog.HasAnimation(Character.Id, up)) return _catalog.GetAnimation(Character.Id, up); }
                catch (Exception) { }
            }
            var state = dir < 0 ? "walk_left" : "walk_right";
            try { return _catalog.HasAnimation(Character.Id, state) ? _catalog.GetAnimation(Character.Id, state) : null; }
            catch (Exception) { return null; }
        }

        private bool Ready(AnimationInfo a)
        {
            return a != null && (_cache.TryGet(a, _charPx) != null || _cache.HasFailed(a, _charPx));
        }

        private double WalkSpeed(AnimationInfo a)
        {
            // walk_up / walk_down carry no speed of their own: keep the side walk's pace so turning doesn't change it.
            if (a.RecommendedSpeedPxPerSec <= 0) { var side = WalkAnim(_walkDir != 0 ? _walkDir : 1); if (side != null && side != a) a = side; }
            return Walker.SpeedPxPerSec(a.RecommendedSpeedPxPerSec, a.Width, _charPx) * _settings.WalkSpeedScale
                * (_following ? FollowPlanner.SpeedFactor : 1.0);
        }

        /// <summary>Bodies of the other visible pets, except ones this pet already overlaps (so it can walk away from them).</summary>
        private List<KeyValuePair<PetWindow, IntRect>> Obstacles(IntRect myBody)
        {
            var list = new List<KeyValuePair<PetWindow, IntRect>>();
            if (Neighbors == null) return list;
            foreach (var o in Neighbors(this))
            {
                if (o == this || o.IsClosing || !o.Visible) continue;
                var b = o.Body;
                if (!Collision.Overlaps(myBody, b)) list.Add(new KeyValuePair<PetWindow, IntRect>(o, b));
            }
            return list;
        }

        private long _nextChatMs = -1;

        private void UpdateChatter(long nowMs)
        {
            if (!_settings.IdleChatEnabled || _settings.PauseAll || Status != PetStatus.Running || _dragging || !Visible || IsClosing) { _nextChatMs = -1; return; }
            if (_nextChatMs < 0) { _nextChatMs = nowMs + 20000 + _rngFacing.Next(40000); return; }   // 20–60 s
            if (nowMs < _nextChatMs) return;
            _nextChatMs = nowMs + 20000 + _rngFacing.Next(40000);
            if (HasTransientBubble(nowMs) || _rngFacing.NextDouble() > 0.6) return;
            Say(Lines.Pick(LineKind.Idle, Character.Id, DateTime.Now.Hour), nowMs, 3200);
        }

        private void UpdateAutonomy(long nowMs)
        {
            UpdateChatter(nowMs);
            if (_script != null) { UpdateScript(nowMs); return; }
            if (_trip != null && _trip.Posing) { UpdatePose(nowMs); return; }

            _walkSched.Probability = _settings.WalkProbability;
            _walkSched.MinIdleSeconds = _settings.WalkMinIdleSeconds;
            _walkSched.MaxIdleSeconds = _settings.WalkMaxIdleSeconds;

            if (_walking)
            {
                if (!(_trip != null ? CanTrip : _following ? CanFollow : _forcedWalk ? CanMove : CanWander)) { CancelTrip(nowMs, null); StopWalk(nowMs, true); return; }
                if (_following && !UpdateFollowTarget(nowMs)) return;
                AdvanceWalk(nowMs);
                if (nowMs >= _walkUntilMs) StopWalk(nowMs, true);
                return;
            }
            if (CanFollow) { TryStartFollow(nowMs); return; }
            if (!CanWander) { _nextWalkCheckMs = -1; _plannedDir = 0; return; }   // the 15–45 s idle timer restarts afterwards
            if (IsSleeping) { _nextWalkCheckMs = -1; _plannedDir = 0; return; }   // let her sleep; walks resume after
            if (_nextWalkCheckMs < 0) { _nextWalkCheckMs = nowMs + _walkSched.NextDelayMs(); return; }
            if (nowMs < _nextWalkCheckMs) return;
            if (_plannedDir == 0)
            {
                // Roll once; on success pick a destination (any direction, also up/down) whose path doesn't run
                // into another pet, then decode only the walk animation that faces it before stepping off.
                bool forced = _lookThenWalk; _lookThenWalk = false;
                if (!forced && !_walkSched.Roll()) { _nextWalkCheckMs = nowMs + _walkSched.NextDelayMs(); return; }
                // Some walks go to a working companion to cheer them on (the app picks who and where).
                if (VisitRequest != null && VisitRequest(this)) { _nextWalkCheckMs = -1; return; }
                // Some walks go to the desktop shortcut instead (the app checks it is visible and reachable).
                if (IconTripRequest != null && _rngFacing.NextDouble() < _settings.IconVisitShare && IconTripRequest(this)) { _nextWalkCheckMs = -1; return; }
                _walkArea = AreaProvider != null ? AreaProvider(this) : new IntRect(Left - 1000, Top - 1000, Width + 2000, Height + 2000);
                var probe = WalkAnim(1) ?? WalkAnim(-1);
                if (probe == null) { _nextWalkCheckMs = nowMs + _walkSched.NextDelayMs(); return; }
                double travel = WalkSpeed(probe) * _walkSched.NextWalkMs() / 1000.0;
                var obstacles = Obstacles(Body).Select(kv => kv.Value).ToList();
                double[] target = null;
                for (int i = 0; i < 8 && target == null; i++)
                {
                    var t = _walkSched.PickTarget(Left, Top, Width, Height, _walkArea, _lastWalkDir, travel);
                    if (!Collision.PathBlocked(Left, Top, t[0], t[1], _charPx, _bubbleH, obstacles)) target = t;
                }
                if (target == null) { _nextWalkCheckMs = nowMs + _walkSched.NextDelayMs(); return; }   // boxed in: try later
                _walkTX = target[0]; _walkTY = target[1];
                _plannedDir = Walker.Facing(_walkTX - Left, _walkTY - Top, _lastWalkDir != 0 ? _lastWalkDir : (_rngFacing.NextDouble() < 0.5 ? -1 : 1));
            }
            var walk = WalkAnim(_plannedDir, Walker.Vertical(_walkTX - Left, _walkTY - Top, 0));
            if (walk != null && !Ready(walk) && nowMs - _nextWalkCheckMs < 3000) return;   // still decoding
            _forcedWalk = false;
            StartWalk(nowMs, _plannedDir);
        }

        private int _plannedDir, _lastWalkDir;
        private bool _lookThenWalk;
        public const double LookThenWalkChance = 0.7;
        private double _walkTX, _walkTY, _walkY;
        private bool _forcedWalk;
        private readonly Random _rngFacing = new Random();

        /// <summary>Walks to a given spot now (used to step out of another pet's way). Only for an idle, movable pet.</summary>
        public bool WalkTo(double tx, double ty, long nowMs)
        {
            if (!CanMove || _walking) return false;
            _walkArea = AreaProvider != null ? AreaProvider(this) : new IntRect(Left - 1000, Top - 1000, Width + 2000, Height + 2000);
            _walkTX = Math.Max(_walkArea.X, Math.Min(_walkArea.Right - Width, tx));
            _walkTY = Math.Max(_walkArea.Y, Math.Min(_walkArea.Bottom - Height, ty));
            int dir = Walker.Facing(_walkTX - Left, _walkTY - Top, _lastWalkDir != 0 ? _lastWalkDir : 1);
            if (WalkAnim(dir) == null) return false;
            _forcedWalk = true;
            StartWalk(nowMs, dir);
            return _walking;
        }

        /// <summary>Ends a walk or icon visit in progress (e.g. after the move mode changed).</summary>
        public void StopMoving(long nowMs)
        {
            CancelTrip(nowMs, null);
            if (_walking && !_forcedWalk) StopWalk(nowMs, true);
            _plannedDir = 0; _lookThenWalk = false; _nextWalkCheckMs = -1;
        }

        private void TryStartFollow(long nowMs)
        {
            _plannedDir = 0;
            if (nowMs < _followRetryMs || FollowTarget == null) return;
            var g = FollowTarget(this);
            if (g == null || !FollowPlanner.ShouldStart(Left, Top, g.X, g.Y, _charPx)) return;
            // Stopped by another pet on the way to this same goal: stay there until the mouse really moves.
            if (_followBlockedAt != null && !FollowPlanner.ShouldStart(_followBlockedAt[0], _followBlockedAt[1], g.X, g.Y, _charPx)) return;
            _followBlockedAt = null;
            _walkArea = g.Area ?? (AreaProvider != null ? AreaProvider(this) : new IntRect(Left - 1000, Top - 1000, Width + 2000, Height + 2000));
            _walkTX = g.X; _walkTY = g.Y;
            int dir = Walker.Facing(_walkTX - Left, _walkTY - Top, _lastWalkDir != 0 ? _lastWalkDir : 1);
            if (WalkAnim(dir) == null) return;
            _following = true;
            _forcedWalk = false;
            StartWalk(nowMs, dir);
            if (!_walking) _following = false;
        }

        /// <summary>While following, the goal moves with the mouse: re-aim every tick and turn when it switches sides.</summary>
        private bool UpdateFollowTarget(long nowMs)
        {
            var g = FollowTarget != null ? FollowTarget(this) : null;
            if (g == null) { StopWalk(nowMs, true); return false; }
            _walkTX = g.X; _walkTY = g.Y;
            if (g.Area != null) _walkArea = g.Area;
            _walkUntilMs = nowMs + 60000;   // AdvanceWalk turns her toward the new goal
            return true;
        }

        private void StartWalk(long nowMs, int dir)
        {
            _plannedDir = 0;
            _walkDir = dir;
            _walkVert = Walker.Vertical(_walkTX - Left, _walkTY - Top, 0);
            var anim = WalkAnim(_walkDir, _walkVert);
            if (anim == null) { _nextWalkCheckMs = nowMs + _walkSched.NextDelayMs(); return; }
            PreloadWalks();
            _walking = true;
            _walkX = Left;
            _walkY = Top;
            _lastMoveMs = nowMs;
            _overlay = null;
            _overlayMirror = false;   // a mirrored wave / high-five / cheer must not flip the walk (she'd walk backwards)
            // Time cap only as a safety net; normally the walk ends on arrival.
            double speed = WalkSpeed(anim);
            double dist = Math.Sqrt((_walkTX - Left) * (_walkTX - Left) + (_walkTY - Top) * (_walkTY - Top));
            _walkUntilMs = nowMs + (long)(dist / Math.Max(1, speed) * 1000) + (_following ? 60000 : 5000);
            Log.Info("walk start " + Instance.AgentType + " pid=" + Instance.Pid + " from " + Left + "," + Top + " to " + (int)_walkTX + "," + (int)_walkTY + " facing=" + _walkDir + " anim=" + anim.State + (_trip != null ? " (icon visit)" : _visiting ? " (visit)" : _following ? " (follow)" : _forcedWalk ? " (make room)" : ""));
        }

        private int _walkVert;   // -1 walk_up, +1 walk_down, 0 side walk

        /// <summary>The walk cycle for the way she is heading now (re-aimed every step, so a moving goal turns her too).</summary>
        private AnimationInfo CurrentWalkAnim()
        {
            double dx = _walkTX - _walkX, dy = _walkTY - _walkY;
            int dir = Walker.Facing(dx, dy, _walkDir), vert = Walker.Vertical(dx, dy, _walkVert);
            var cur = WalkAnim(_walkDir, _walkVert);
            if (dir == _walkDir && vert == _walkVert) return cur;
            var next = WalkAnim(dir, vert);
            if (next == null) return cur;
            // Turn at once. If the new cycle isn't decoded yet, AdvanceWalk waits for it (Ready() starts the decode)
            // instead of carrying on with the old cycle — that showed her walking backwards for a moment.
            if (_settings.TraceEvents) Log.Info("walk turn " + Instance.AgentType + " -> " + next.State + (Ready(next) ? "" : " (waiting for frames)"));
            _walkDir = dir; _walkVert = vert;
            return next;
        }

        /// <summary>Starts decoding every walk cycle, so turning mid-walk (a moving goal, following the mouse) is instant.</summary>
        private void PreloadWalks()
        {
            foreach (var a in new[] { WalkAnim(-1), WalkAnim(1), WalkAnim(1, -1), WalkAnim(1, 1) })
                if (a != null) _cache.TryGet(a, _charPx);
        }

        private void AdvanceWalk(long nowMs)
        {
            var anim = CurrentWalkAnim();
            if (!Ready(anim)) { _lastMoveMs = nowMs; return; }   // wait for frames; don't slide a still pose
            if (_overlay != anim) { _overlay = anim; _overlayStill = false; _overlayMirror = false; _overlayStartMs = nowMs; }
            double x = _walkX, y = _walkY;
            bool arrived = Walker.StepToward(ref x, ref y, _walkTX, _walkTY, WalkSpeed(anim), (nowMs - _lastMoveMs) / 1000.0, _walkArea, Width, Height);
            _lastMoveMs = nowMs;
            // Bodies don't pass through each other: stop in front of a pet that wasn't already overlapping.
            var next = Collision.Body(x, y, _charPx, _bubbleH);
            foreach (var kv in Obstacles(Body))
            {
                if (!Collision.Overlaps(next, kv.Value)) continue;
                if (_visiting) continue;   // on her way to a companion or her input box: squeeze past instead of stopping
                CancelTrip(nowMs, null);
                bool wasFollowing = _following;
                StopWalk(nowMs, true);
                if (wasFollowing) { _followRetryMs = nowMs + 1500; _followBlockedAt = new[] { _walkTX, _walkTY }; return; }   // no bump scene
                var h = Bumped;
                if (h != null) h(this, kv.Key);
                return;
            }
            _walkX = x; _walkY = y;
            int nx = (int)Math.Round(_walkX), ny = (int)Math.Round(_walkY);
            if (nx != Left || ny != Top) Location = new Point(nx, ny);
            if (arrived)
            {
                bool wasVisit = _visiting;
                StopWalk(nowMs, true);
                if (_trip != null) BeginPose(nowMs);
                if (wasVisit) { var vh = VisitArrived; if (vh != null) vh(this); }
            }
        }

        private void StopWalk(long nowMs, bool notify)
        {
            if (!_walking) return;
            _walking = false;
            _following = false;
            _visiting = false;
            _lastWalkDir = _walkDir;
            if (_script == null) _overlay = null;
            _nextWalkCheckMs = -1;
            _lastFrameIndex = -1;
            Log.Info("walk end " + Instance.AgentType + " pid=" + Instance.Pid + " at " + Left + "," + Top);
            if (notify)
            {
                var h = WalkFinished;
                if (h != null) h(this);
            }
        }

        // ---------------- icon visits (stage 4) and icon operations (phase 3) ----------------
        private const int PhasePose = 0, PhasePush = 1, PhasePlace = 2, PhaseAsk = 3, PhaseClick = 4;

        private class IconTrip
        {
            public IconTripKind Kind = IconTripKind.Visit;
            public string Target;          // desktop item path (identity)
            public IntRect Icon;           // where the icon was when the trip started
            public bool Mirror;
            public AnimationInfo PoseAnim; // visit: inspect / lean; push: push_icon; open: click_icon
            public bool Posing;
            public long PoseUntilMs;
            public int Phase;
            public long PhaseStartMs;
            public PushPlan Push;
            public AnimationInfo PlaceAnim, AskAnim;
            public double PushX;
            public long LastStepMs, LastMoveMs;
            public bool NeedAsk, ClickFired, ClickOk;
            public int Answer;             // 0 waiting, 1 allowed, -1 refused
        }

        private IconTrip _trip;
        /// <summary>Asks the app to start an icon visit for this pet; returns true if it did.</summary>
        public Func<PetWindow, bool> IconTripRequest;
        public event Action<PetWindow, string> IconTripEnded;
        /// <summary>During a push: move the real icon to this view x now. False = stop (refused / failed).</summary>
        public Func<PetWindow, int, bool> IconPushStep;
        /// <summary>She arrived to open a shortcut that needs your OK: show the ask card (answer with AnswerAsk).</summary>
        public event Action<PetWindow> IconAskNeeded;
        /// <summary>The double-click lands: open the shortcut now (the app re-checks the permission). False = failed.</summary>
        public Func<PetWindow, bool> IconOpenNow;

        public bool OnIconTrip { get { return _trip != null; } }
        public IconTripKind IconTripKind { get { return _trip == null ? IconTripKind.Visit : _trip.Kind; } }
        public string IconTripTarget { get { return _trip == null ? null : _trip.Target; } }
        public IntRect IconTripIcon { get { return _trip == null ? null : _trip.Icon; } }
        /// <summary>Pushing: the icon is expected to move, so the 1 s "still in place" check must skip it.</summary>
        public bool IconMovingNow { get { return _trip != null && _trip.Kind == IconTripKind.Push && _trip.Posing; } }
        public bool AnsweredYes { get { return _trip != null && _trip.Answer > 0; } }
        public bool AskingNow { get { return _trip != null && _trip.Posing && _trip.Phase == PhaseAsk && _trip.Answer == 0; } }

        /// <summary>Icon visits are allowed while idle or right after finishing a task.</summary>
        public bool CanTrip
        {
            get
            {
                return (Status == PetStatus.Running || Status == PetStatus.Done) && _previewState == null && !_dragging
                    && !_settings.LockPosition && Visible && !IsClosing && _script == null && _fadeDir == 0
                    && (MotionAllowed == null || MotionAllowed());
            }
        }

        /// <summary>Walks to the spot computed from the pose's iconAnchor, then plays the pose. Nothing touches the icon.</summary>
        public bool StartIconTrip(string target, IntRect icon, IconSpot spot, AnimationInfo pose, IntRect area, long nowMs)
        {
            if (pose == null) return false;
            return BeginTripWalk(new IconTrip { Target = target, Icon = icon, Mirror = spot.Mirror, PoseAnim = pose }, spot, area, nowMs);
        }

        /// <summary>Walks to the icon's edge, then pushes it along (the app moves the real icon step by step) and pats it in place.</summary>
        public bool StartIconPush(string target, IntRect icon, PushPlan plan, AnimationInfo push, AnimationInfo place, IntRect area, long nowMs)
        {
            if (push == null || plan == null) return false;
            var t = new IconTrip { Kind = IconTripKind.Push, Target = target, Icon = icon, Mirror = plan.Dir < 0, PoseAnim = push, PlaceAnim = place, Push = plan };
            if (place != null) _cache.TryGet(place, _charPx);
            return BeginTripWalk(t, plan.Start, area, nowMs);
        }

        /// <summary>Walks to the shortcut; asks first if needed (ask_permission + the app's card), then double-clicks it.</summary>
        public bool StartIconOpen(string target, IntRect icon, IconSpot spot, AnimationInfo click, AnimationInfo ask, bool needAsk, IntRect area, long nowMs)
        {
            if (click == null) return false;
            var t = new IconTrip { Kind = IconTripKind.Open, Target = target, Icon = icon, Mirror = spot.Mirror, PoseAnim = click, AskAnim = ask, NeedAsk = needAsk };
            if (ask != null) _cache.TryGet(ask, _charPx);
            return BeginTripWalk(t, spot, area, nowMs);
        }

        /// <summary>Your answer on the ask card.</summary>
        public void AnswerAsk(bool allow)
        {
            if (_trip != null && _trip.Phase == PhaseAsk && _trip.Answer == 0) _trip.Answer = allow ? 1 : -1;
        }

        private bool BeginTripWalk(IconTrip trip, IconSpot spot, IntRect area, long nowMs)
        {
            if (!CanTrip || _trip != null) return false;
            StopWalk(nowMs, false);
            _trip = trip;
            _cache.TryGet(trip.PoseAnim, _charPx);
            // The window may hang past the work-area edge (only its transparent margin): let the walk reach the spot.
            _walkArea = new IntRect(area.X - Width, area.Y - Height, area.Width + 2 * Width, area.Height + 2 * Height);
            _walkTX = spot.X; _walkTY = spot.Y;
            int dir = Walker.Facing(_walkTX - Left, _walkTY - Top, _lastWalkDir != 0 ? _lastWalkDir : 1);
            if (WalkAnim(dir) == null) { _trip = null; return false; }
            _forcedWalk = true;
            if (Math.Abs(_walkTX - Left) < 2 && Math.Abs(_walkTY - Top) < 2) { BeginPose(nowMs); return true; }   // already there
            StartWalk(nowMs, dir);
            if (!_walking) { _trip = null; return false; }
            return true;
        }

        private void BeginPose(long nowMs)
        {
            _trip.Posing = true;
            _trip.PhaseStartMs = nowMs;
            _overlayStill = false;
            _overlayStartMs = nowMs;
            _lastFrameIndex = -1;
            if (_trip.Kind == IconTripKind.Push)
            {
                _trip.Phase = PhasePush;
                _trip.PushX = Left;
                _trip.LastMoveMs = nowMs;
                _trip.LastStepMs = 0;
                _overlay = Ready(_trip.PoseAnim) ? _trip.PoseAnim : null;
                Say(PushLines[_rngFacing.Next(PushLines.Length)], nowMs, 2200);
                return;
            }
            if (_trip.Kind == IconTripKind.Open)
            {
                if (_trip.NeedAsk) { EnterPhase(PhaseAsk, _trip.AskAnim, nowMs); var h = IconAskNeeded; if (h != null) h(this); }
                else EnterPhase(PhaseClick, _trip.PoseAnim, nowMs);
                return;
            }
            _trip.Phase = PhasePose;
            _trip.PoseUntilMs = nowMs + 4800 + _rngFacing.Next(2400);   // 2–3 loops of the 2.4 s pose
            _overlay = Ready(_trip.PoseAnim) ? _trip.PoseAnim : null;
            Say(Lines.Pick(LineKind.IconLook, Character.Id), nowMs, 2400);
        }

        private static readonly string[] PushLines = { "嘿咻～", "推一推～", "让它挪个窝！", "一、二、推！" };
        private static readonly string[] PlaceLines = { "放好啦～", "完美！", "拍拍，搞定", "就放这儿吧" };

        private void EnterPhase(int phase, AnimationInfo anim, long nowMs)
        {
            _trip.Phase = phase;
            _trip.PhaseStartMs = nowMs;
            _overlay = anim != null && Ready(anim) ? anim : null;
            _overlayStartMs = nowMs;
            _lastFrameIndex = -1;
        }

        /// <summary>The animation the current phase wants on screen (shown once its frames are decoded).</summary>
        private AnimationInfo PhaseAnim()
        {
            switch (_trip.Phase)
            {
                case PhasePlace: return _trip.PlaceAnim;
                case PhaseAsk: return _trip.AskAnim;
                default: return _trip.PoseAnim;
            }
        }

        private void UpdatePose(long nowMs)
        {
            if (!CanTrip) { CancelTrip(nowMs, null); return; }
            var want = PhaseAnim();
            if (_overlay == null && want != null && Ready(want)) { _overlay = want; _overlayStartMs = nowMs; _lastFrameIndex = -1; }
            long t = nowMs - _trip.PhaseStartMs;
            switch (_trip.Phase)
            {
                case PhasePose:
                    if (nowMs >= _trip.PoseUntilMs) EndTrip(nowMs, "done");
                    return;
                case PhasePush:
                    UpdatePush(nowMs);
                    return;
                case PhasePlace:
                    if (_trip.PlaceAnim == null || t >= Math.Max(600, _trip.PlaceAnim.TotalDurationMs) + 300)
                    {
                        Say(PlaceLines[_rngFacing.Next(PlaceLines.Length)], nowMs, 2200);
                        EndTrip(nowMs, "pushed");
                    }
                    return;
                case PhaseAsk:
                    if (_trip.Answer > 0) { EnterPhase(PhaseClick, _trip.PoseAnim, nowMs); return; }
                    if (_trip.Answer < 0 || t > 60000) { Say(_trip.Answer < 0 ? "好，那就不打开啦" : "没等到回答，先不打开了", nowMs, 2400); EndTrip(nowMs, "refused"); }
                    return;
                case PhaseClick:
                    int len = _trip.PoseAnim != null ? Math.Max(800, _trip.PoseAnim.TotalDurationMs) : 1000;
                    if (!_trip.ClickFired && (t >= len / 2 || _overlay == null && t > 1500))
                    {
                        _trip.ClickFired = true;
                        _trip.ClickOk = IconOpenNow != null && IconOpenNow(this);
                        if (_trip == null) return;   // the handler cancelled the trip
                    }
                    if (_trip.ClickFired && t >= len + 200)
                    {
                        Say(_trip.ClickOk ? "打开啦～" : "打不开…", nowMs, 2400);
                        EndTrip(nowMs, _trip.ClickOk ? "opened" : "failed");
                    }
                    return;
            }
        }

        private void UpdatePush(long nowMs)
        {
            var p = _trip.Push;
            var walk = WalkAnim(p.Dir) ?? _trip.PoseAnim;
            double speed = WalkSpeed(walk) * 0.6;
            double dt = Math.Min(0.2, (nowMs - _trip.LastMoveMs) / 1000.0);
            _trip.LastMoveMs = nowMs;
            if (_overlay == null) return;   // push frames still decoding: don't slide a still pose
            _trip.PushX += p.Dir * speed * dt;
            bool end = p.Dir > 0 ? _trip.PushX >= p.EndX : _trip.PushX <= p.EndX;
            if (end) _trip.PushX = p.EndX;
            int nx = (int)Math.Round(_trip.PushX);
            if (nx != Left) Location = new Point(nx, Top);
            // The real icon follows her hands, a few times a second (each step is one call into Explorer).
            if (end || nowMs - _trip.LastStepMs >= 150)
            {
                _trip.LastStepMs = nowMs;
                if (IconPushStep != null && !IconPushStep(this, IconHands.IconViewX(p, _trip.PushX)))
                {
                    if (_trip != null) EndTrip(nowMs, "failed");
                    return;
                }
                if (_trip == null) return;
            }
            if (end) EnterPhase(PhasePlace, _trip.PlaceAnim, nowMs);
        }

        private void EndTrip(long nowMs, string reason)
        {
            if (_trip == null) return;
            _trip = null;
            _overlay = null;
            _nextWalkCheckMs = -1;
            _lastFrameIndex = -1;
            var h = IconTripEnded;
            if (h != null) h(this, reason);
        }

        /// <summary>Stops an icon visit (icon hidden / moved / covered, Explorer restarted, drag, status...).</summary>
        public void CancelTrip(long nowMs, string line)
        {
            if (_trip == null) return;
            if (_walking) StopWalk(nowMs, true);
            if (line != null) Say(line, nowMs, 2400);
            EndTrip(nowMs, "cancelled");
        }

        /// <summary>Plays a short pair-interaction script over the current status. Waiting / Error never get one.</summary>
        public bool PlayScript(List<Beat> beats, long nowMs)
        {
            if (beats == null || beats.Count == 0 || Status == PetStatus.Waiting || Status == PetStatus.Error || IsClosing) return false;
            StopWalk(nowMs, true);
            _script = beats;
            _scriptStartMs = nowMs;
            _scriptLenMs = InteractionCoordinator.ScriptLengthMs(beats);
            _bubbleFired = new bool[beats.Count];
            foreach (var b in beats) { var ba = BeatAnim(b); if (ba != null) _cache.TryGet(ba, _charPx); }   // bubble-only beats have no animation
            return true;
        }

        private AnimationInfo BeatAnim(Beat b)
        {
            if (b.Face != 0) return WalkAnim(b.Face);
            if (b.Anim == null || !_catalog.HasAnimation(Character.Id, b.Anim)) return null;
            try { return _catalog.GetAnimation(Character.Id, b.Anim); } catch (Exception) { return null; }
        }

        private void UpdateScript(long nowMs)
        {
            long t = nowMs - _scriptStartMs;
            if (t >= _scriptLenMs) { CancelScript(); _nextWalkCheckMs = -1; return; }
            Beat active = null;
            for (int i = 0; i < _script.Count; i++)
            {
                var b = _script[i];
                if (b.Bubble != null && !_bubbleFired[i] && t >= b.AtMs)
                {
                    _bubbleFired[i] = true;
                    ShowBubble(b.Bubble, nowMs, b.BubbleMs, BubbleKind.Info, false);
                }
                if (t >= b.AtMs && t < b.EndMs) active = b;
            }
            var anim = active == null ? null : BeatAnim(active);
            if (anim != null && !Ready(anim)) anim = null;   // not decoded yet: keep the status animation
            if (anim != _overlay)
            {
                _overlay = anim;
                _overlayStill = active != null && active.Face != 0;
                _overlayMirror = active != null && active.Mirror;
                _overlayStartMs = nowMs;
            }
        }


        private void CancelScript()
        {
            if (_script == null) return;
            _script = null;
            _overlay = null;
            _overlayMirror = false;
            _lastFrameIndex = -1;
        }

        /// <summary>Forces a redraw at the current position (after move/resize).</summary>
        public void ForceRedraw()
        {
            _lastFrameIndex = -1;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _canvas != null) { _canvas.Dispose(); _canvas = null; }
            base.Dispose(disposing);
        }
    }
}

namespace AgentPet.App
{
    internal enum BubbleKind { Info, Warn, Ok, Error }
}

namespace AgentPet.App
{
    internal enum IconTripKind { Visit, Push, Open }
}

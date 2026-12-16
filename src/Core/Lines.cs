using System;
using System.Collections.Generic;
using System.Linq;

namespace AgentPet.Core
{
    public enum LineKind { DragStart, DragLong, Drop, Poke, Idle, Bump, Squeeze, Done, IconLook, IconGone, DropLong, DropShaken, Dizzy, InputBox, Typing }

    /// <summary>
    /// Local, hand-written lines for bubbles (no model calls). Each character has a few lines of its own on top of
    /// the shared ones; the picker avoids repeating the last few lines of a kind.
    /// </summary>
    public class LinePicker
    {
        private static readonly Dictionary<LineKind, string[]> Common = new Dictionary<LineKind, string[]>
        {
            { LineKind.DragStart, new[] { "哇啊，要去哪？", "别弄乱我的头发！", "飞起来啦～", "轻点轻点！", "诶诶诶？", "我自己会走啦！", "抓到我了…", "举高高！" } },
            { LineKind.DragLong, new[] { "有点晕…", "还没到吗？", "风好大！", "放我下来嘛～", "这里风景不错" } },
            { LineKind.Drop, new[] { "安全着陆！", "新地盘～", "这里不错！", "呼，站稳了", "下次提前说一声嘛" } },
            { LineKind.Poke, new[] { "戳我干嘛～", "嗯？", "好痒！", "在呢在呢", "有事找我？", "再戳要收费了哦", "嘿嘿" } },
            { LineKind.Idle, new[] { "今天也要加油～", "有点无聊…", "要不要休息一下？", "喝口水吧", "我在这儿陪你", "伸个懒腰～", "啦啦啦～", "有活儿叫我！", "发呆中…", "（哼歌）" } },
            { LineKind.Bump, new[] { "哎呀！", "撞到啦～", "对不起对不起！", "你也在这儿？", "借过一下～" } },
            { LineKind.Squeeze, new[] { "好挤…", "让一让嘛", "我往旁边挪挪" } },
            { LineKind.Done, new[] { "完成啦！", "搞定～", "交差啦！", "收工！" } },
            { LineKind.IconLook, new[] { "这是什么？", "让我看看～", "借我靠一下", "这个图标好可爱", "嗯…有意思" } },
            { LineKind.IconGone, new[] { "咦，图标不见了？", "被挡住了…", "算了，下次再看", "它跑哪去了？" } },
            { LineKind.DropLong, new[] { "终于落地了～", "脚都悬麻了", "腿软了…", "飞了好久呀" } },
            { LineKind.DropShaken, new[] { "头好晕…", "天旋地转～", "眼前冒星星了", "别再甩我啦！" } },
            { LineKind.Dizzy, new[] { "别甩啦～", "晕、晕了…", "转圈圈～", "要吐了…" } },
            { LineKind.Typing, new[] { "在写什么呀？", "嗯嗯，我在看～", "打字好快！", "写给我的吗？", "慢慢写，不着急～", "还有吗还有吗？", "（点头）嗯嗯", "写好了就发吧～", "我等着呢～", "这个我会！" } },
            { LineKind.InputBox, new[] { "输入框归我啦～", "要跟我说什么呀？", "我在这儿等你～", "趴一会儿～", "今天想聊点什么？" } },
        };

        /// <summary>Extra lines by character id (codex / claude / deepseek / gemini).</summary>
        private static readonly Dictionary<string, Dictionary<LineKind, string[]>> PerCharacter = new Dictionary<string, Dictionary<LineKind, string[]>>
        {
            { "codex", new Dictionary<LineKind, string[]> {
                { LineKind.DragStart, new[] { "小心我的角！", "龙是不能随便拎的！" } },
                { LineKind.Drop, new[] { "落地无声～", "嗯，这里挺舒服" } },
                { LineKind.DropShaken, new[] { "龙也会晕的…" } },
                { LineKind.Dizzy, new[] { "龙、龙也会晕…" } },
                { LineKind.Poke, new[] { "龙鳞很硬的哦", "嗷～" } },
                { LineKind.Idle, new[] { "尾巴有点痒", "想吃点心了", "代码跑得怎么样？" } } } },
            { "claude", new Dictionary<LineKind, string[]> {
                { LineKind.DragStart, new[] { "我的花要掉了！", "裙子裙子！" } },
                { LineKind.Drop, new[] { "（合上书）到了吗？", "谢谢你轻轻放下～" } },
                { LineKind.DropShaken, new[] { "书都要掉了…" } },
                { LineKind.Dizzy, new[] { "字、字在转…" } },
                { LineKind.Poke, new[] { "要一起想想吗？", "我在认真听哦" } },
                { LineKind.Idle, new[] { "整理一下思路～", "今天读点什么好呢", "慢慢来，不着急" } } } },
            { "deepseek", new Dictionary<LineKind, string[]> {
                { LineKind.DragStart, new[] { "头饰要歪了！", "女仆不能离岗啦！" } },
                { LineKind.Drop, new[] { "整理一下裙摆～", "就位！" } },
                { LineKind.DropShaken, new[] { "茶要洒了啦！" } },
                { LineKind.Dizzy, new[] { "主人请住手～" } },
                { LineKind.Poke, new[] { "请吩咐～", "需要红茶吗？" } },
                { LineKind.Idle, new[] { "打扫一下桌面～", "随时待命！", "再深入想一想…" } } } },
            { "gemini", new Dictionary<LineKind, string[]> {
                { LineKind.DragStart, new[] { "喵！别拎后颈！", "尾巴！尾巴！" } },
                { LineKind.Drop, new[] { "哼！", "下次不许拎我了！" } },
                { LineKind.DropShaken, new[] { "喵呜…晕了", "哼！生气了！" } },
                { LineKind.Dizzy, new[] { "喵呜呜呜～" } },
                { LineKind.Poke, new[] { "喵～", "呼噜呼噜" } },
                { LineKind.Idle, new[] { "想晒太阳…", "喵～", "看到小鱼干了吗？" } } } },
        };

        private readonly Random _rng;
        private readonly Dictionary<LineKind, Queue<string>> _recent = new Dictionary<LineKind, Queue<string>>();

        public LinePicker(Random rng) { _rng = rng ?? new Random(); }

        public static IList<string> Pool(LineKind kind, string characterId, int hour = -1)
        {
            var list = new List<string>();
            string[] common;
            if (Common.TryGetValue(kind, out common)) list.AddRange(common);
            Dictionary<LineKind, string[]> mine;
            string[] extra;
            if (characterId != null && PerCharacter.TryGetValue(characterId, out mine) && mine.TryGetValue(kind, out extra)) list.AddRange(extra);
            if (kind == LineKind.Idle && hour >= 0) list.AddRange(TimeLines(hour));
            return list;
        }

        /// <summary>A few idle lines that depend on the local hour.</summary>
        public static string[] TimeLines(int hour)
        {
            if (hour >= 5 && hour < 9) return new[] { "早上好！", "早起的鸟儿有虫吃～" };
            if (hour >= 11 && hour < 13) return new[] { "午饭吃什么？", "该吃饭啦" };
            if (hour >= 14 && hour < 16) return new[] { "下午有点困…", "来杯下午茶？" };
            if (hour >= 18 && hour < 20) return new[] { "晚饭时间到～" };
            if (hour >= 23 || hour < 5) return new[] { "夜深了，早点休息哦", "还不睡吗？", "（打哈欠）" };
            return new string[0];
        }

        /// <summary>Random line of the kind; none of the last three picks of that kind repeat if the pool allows.</summary>
        public string Pick(LineKind kind, string characterId, int hour = -1)
        {
            var pool = Pool(kind, characterId, hour);
            if (pool.Count == 0) return null;
            Queue<string> recent;
            if (!_recent.TryGetValue(kind, out recent)) _recent[kind] = recent = new Queue<string>();
            var fresh = pool.Where(l => !recent.Contains(l)).ToList();
            if (fresh.Count == 0) fresh = pool.ToList();
            var line = fresh[_rng.Next(fresh.Count)];
            recent.Enqueue(line);
            while (recent.Count > Math.Min(3, pool.Count - 1)) recent.Dequeue();
            return line;
        }
    }

    /// <summary>Character bodies for collision: the visible middle of the frame, not the transparent margins or bubble area.</summary>
    public static class Collision
    {
        /// <summary>Body box for a pet window whose top-left is (x, y); charPx is the square frame size, bubbleH the area above it.</summary>
        public static IntRect Body(double x, double y, int charPx, int bubbleH)
        {
            int w = (int)Math.Round(charPx * 0.46);
            int h = (int)Math.Round(charPx * 0.62);
            int left = (int)Math.Round(x + (charPx - w) / 2.0);
            int top = (int)Math.Round(y + bubbleH + charPx * 0.92 - h);   // feet sit near 0.9375 of the frame
            return new IntRect(left, top, w, h);
        }

        public static bool Overlaps(IntRect a, IntRect b) { return Placement.Intersects(a, b); }

        /// <summary>True when a body moving from (x0,y0) to (x1,y1) would touch any obstacle on the way (sampled).</summary>
        public static bool PathBlocked(double x0, double y0, double x1, double y1, int charPx, int bubbleH, IList<IntRect> obstacles)
        {
            if (obstacles == null || obstacles.Count == 0) return false;
            double len = Math.Sqrt((x1 - x0) * (x1 - x0) + (y1 - y0) * (y1 - y0));
            int samples = Math.Max(2, (int)Math.Ceiling(len / Math.Max(8, charPx * 0.1)));
            for (int i = 1; i <= samples; i++)
            {
                double t = i / (double)samples;
                var body = Body(x0 + (x1 - x0) * t, y0 + (y1 - y0) * t, charPx, bubbleH);
                foreach (var o in obstacles) if (Overlaps(body, o)) return true;
            }
            return false;
        }

        /// <summary>
        /// Where to step so the body at (x, y) no longer overlaps <paramref name="other"/>: sideways, away from the
        /// other body's centre, plus a small gap; kept inside the area. Returns the new top-left x.
        /// </summary>
        public static double SeparateX(double x, double y, int charPx, int bubbleH, IntRect other, IntRect area, int windowWidth)
        {
            var me = Body(x, y, charPx, bubbleH);
            double myCx = me.X + me.Width / 2.0, otherCx = other.X + other.Width / 2.0;
            int gap = Math.Max(6, charPx / 20);
            double right = x + (other.Right + gap - me.X);    // move so my left edge clears its right edge
            double left = x - (me.Right + gap - other.X);     // move so my right edge clears its left edge
            double maxX = area.Right - windowWidth;
            bool preferRight = myCx >= otherCx;
            bool rightOk = right <= maxX, leftOk = left >= area.X;
            if (preferRight && rightOk) return right;
            if (!preferRight && leftOk) return left;
            if (rightOk) return right;
            if (leftOk) return left;
            return preferRight ? maxX : area.X;
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;

namespace AgentPet.Core
{
    public class IntRect
    {
        public int X, Y, Width, Height;
        public IntRect() { }
        public IntRect(int x, int y, int w, int h) { X = x; Y = y; Width = w; Height = h; }
        public int Right { get { return X + Width; } }
        public int Bottom { get { return Y + Height; } }
        public override string ToString() { return string.Format("({0},{1} {2}x{3})", X, Y, Width, Height); }
    }

    public class IconAnchor
    {
        public string CoordinateSpace;
        public IntRect Rect;
        public int ContactX, ContactY;
    }

    /// <summary>One animation.json. Pivot is in frame PIXELS (e.g. 256,480).</summary>
    public class AnimationInfo
    {
        public string CharacterId;
        public string State;
        public string Name;
        public string Category;
        public string SourceMethod;   // e.g. "v2-puppet-legacy" or "image-api-redrawn-keyframes"; may be null (v2)
        public string Directory;      // absolute folder of the animation
        public int Width, Height;
        public bool Loop;
        public double PivotX, PivotY; // pixels
        public double RecommendedSpeedPxPerSec; // in 512px frame space
        public int RootMotionDirection;
        public List<string> FrameFiles = new List<string>();  // absolute paths
        public List<int> FrameDurationsMs = new List<int>();
        public string SpriteSheetFile;   // absolute
        /// <summary>Set for add-on animations drawn at another size: first frame of the base idle to match (see SizeFit).</summary>
        public string MatchSizeOf;
        public int SheetColumns, SheetRows;
        public IconAnchor IconAnchor;     // only icon_* animations
        public DragPersonality Personality;   // only drag_* animations (optional)
        /// <summary>v7 icon actions: where the hands meet the (separately drawn) icon, in 512 px frame space; null if none.</summary>
        public double[] TargetPoint;

        public int FrameCount { get { return FrameFiles.Count; } }
        public int TotalDurationMs
        {
            get { int t = 0; foreach (var d in FrameDurationsMs) t += d; return t; }
        }
    }

    public class CharacterInfo
    {
        public string Id;
        public string Name;
        public string BaseFront;  // absolute
        public string BaseSide;
        public Dictionary<string, string> AnimationConfigs = new Dictionary<string, string>(); // state -> absolute json path
        public Dictionary<string, string> AnimationCategories = new Dictionary<string, string>();
        public Dictionary<string, string> AnimationNames = new Dictionary<string, string>();     // state -> display name
        public Dictionary<string, string> AnimationSources = new Dictionary<string, string>();   // state -> sourceMethod
        /// <summary>Add-on animations to be fitted to the base pack's size when drawn.</summary>
        public HashSet<string> MatchSize = new HashSet<string>();
        /// <summary>This character's idle pool (only states it really has).</summary>
        public List<string> IdleVariants = new List<string>();

        public string DisplayName(string state)
        {
            string n;
            return AnimationNames.TryGetValue(state, out n) && !string.IsNullOrEmpty(n) ? n : state;
        }

        /// <summary>
        /// The legacy idle_look turns the whole body left/right on the spot; a redrawn idle_look (v4) only turns the
        /// head. Only the former needs the "don't turn round too often" handling.
        /// </summary>
        public bool IsTurnInPlace(string state)
        {
            if (state != "idle_look") return false;
            string src;
            AnimationSources.TryGetValue(state, out src);
            return string.IsNullOrEmpty(src) || src.IndexOf("legacy", StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }

    /// <summary>Reads 角色动作素材_vN/manifest.json and per-animation animation.json lazily.</summary>
    public class AssetCatalog
    {
        public string Root { get; private set; }
        /// <summary>Package version ("version" in the manifest): 2 or 4 so far.</summary>
        public int Version { get; private set; }
        public int CanvasWidth { get; private set; }
        public int CanvasHeight { get; private set; }
        /// <summary>Manifest pivot is NORMALIZED (0..1). Use CanvasPivotPixels() for pixels.</summary>
        public double CanvasPivotNormX { get; private set; }
        public double CanvasPivotNormY { get; private set; }
        public List<string> IdleVariants { get; private set; }
        public Dictionary<string, CharacterInfo> Characters { get; private set; }

        private readonly Dictionary<string, AnimationInfo> _animCache = new Dictionary<string, AnimationInfo>();
        private readonly object _lock = new object();

        public static AssetCatalog Load(string root)
        {
            var manifestPath = Path.Combine(root, "manifest.json");
            if (!File.Exists(manifestPath)) throw new FileNotFoundException("manifest.json not found in asset root", manifestPath);
            var m = Json.ParseObject(File.ReadAllText(manifestPath, System.Text.Encoding.UTF8));
            var cat = new AssetCatalog();
            cat.Root = root;
            cat.Version = (int)Json.Num(m, "version", 0);
            var canvas = Json.Obj(m, "canvas");
            cat.CanvasWidth = (int)Json.Num(canvas, "width", 512);
            cat.CanvasHeight = (int)Json.Num(canvas, "height", 512);
            var pivot = Json.Obj(canvas, "pivot");
            cat.CanvasPivotNormX = Json.Num(pivot, "x", 0.5);
            cat.CanvasPivotNormY = Json.Num(pivot, "y", 0.9375);
            cat.IdleVariants = new List<string>();
            var idle = Json.Arr(m, "idleVariants");
            if (idle != null) foreach (var o in idle) cat.IdleVariants.Add(Convert.ToString(o));
            cat.Characters = new Dictionary<string, CharacterInfo>(StringComparer.OrdinalIgnoreCase);
            var chars = Json.Arr(m, "characters");
            if (chars != null)
            {
                foreach (var co in chars)
                {
                    var c = co as Dictionary<string, object>;
                    if (c == null) continue;
                    var ci = new CharacterInfo();
                    ci.Id = Json.Str(c, "id", null);
                    ci.Name = Json.Str(c, "name", ci.Id);
                    ci.BaseFront = Resolve(root, Json.Str(c, "base", null));
                    ci.BaseSide = Resolve(root, Json.Str(c, "side", null));
                    var anims = Json.Obj(c, "animations");
                    if (anims != null)
                    {
                        foreach (var kv in anims)
                        {
                            var a = kv.Value as Dictionary<string, object>;
                            ci.AnimationConfigs[kv.Key] = Resolve(root, Json.Str(a, "config", null));
                            ci.AnimationCategories[kv.Key] = Json.Str(a, "category", "");
                            ci.AnimationNames[kv.Key] = Json.Str(a, "name", kv.Key);
                            ci.AnimationSources[kv.Key] = Json.Str(a, "sourceMethod", null);
                        }
                    }
                    if (ci.Id != null)
                    {
                        // Idle pool: manifest.idleVariantsByCharacter[id], else character idleVariants + the shared ones.
                        var pool = new List<string>();
                        var byChar = Json.Obj(m, "idleVariantsByCharacter");
                        var own = byChar != null ? Json.Arr(byChar, ci.Id) : null;
                        if (own != null) foreach (var o in own) pool.Add(Convert.ToString(o));
                        else
                        {
                            var ci2 = Json.Arr(c, "idleVariants");
                            if (ci2 != null) foreach (var o in ci2) pool.Add(Convert.ToString(o));
                            pool.AddRange(cat.IdleVariants);
                        }
                        // Never hand a character an idle it doesn't have (no rice bowl for Claude).
                        foreach (var s in pool)
                            if (ci.AnimationConfigs.ContainsKey(s) && !ci.IdleVariants.Contains(s)) ci.IdleVariants.Add(s);
                        cat.Characters[ci.Id] = ci;
                    }
                }
            }
            return cat;
        }

        private static string Resolve(string root, string rel)
        {
            if (string.IsNullOrEmpty(rel)) return null;
            return Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)));
        }

        /// <summary>Converts the manifest's normalized pivot into canvas pixels.</summary>
        public void CanvasPivotPixels(out double x, out double y)
        {
            x = CanvasPivotNormX * CanvasWidth;
            y = CanvasPivotNormY * CanvasHeight;
        }

        public bool HasAnimation(string characterId, string state)
        {
            CharacterInfo c;
            return Characters.TryGetValue(characterId, out c) && c.AnimationConfigs.ContainsKey(state);
        }

        public AnimationInfo GetAnimation(string characterId, string state)
        {
            var key = characterId + "/" + state;
            lock (_lock)
            {
                AnimationInfo cached;
                if (_animCache.TryGetValue(key, out cached)) return cached;
            }
            CharacterInfo c;
            if (!Characters.TryGetValue(characterId, out c)) throw new KeyNotFoundException("unknown character " + characterId);
            string cfg;
            if (!c.AnimationConfigs.TryGetValue(state, out cfg) || cfg == null) throw new KeyNotFoundException("unknown animation " + key);
            var info = ParseAnimation(cfg);
            if (c.MatchSize.Contains(state) && state != "idle_breathe" && c.AnimationConfigs.ContainsKey("idle_breathe"))
            {
                try { var baseIdle = GetAnimation(characterId, "idle_breathe"); if (baseIdle.FrameFiles.Count > 0) info.MatchSizeOf = baseIdle.FrameFiles[0]; }
                catch (Exception) { }
            }
            lock (_lock) { _animCache[key] = info; }
            return info;
        }

        public static AnimationInfo ParseAnimation(string configPath)
        {
            var dir = Path.GetDirectoryName(configPath);
            var j = Json.ParseObject(File.ReadAllText(configPath, System.Text.Encoding.UTF8));
            var a = new AnimationInfo();
            a.Directory = dir;
            a.CharacterId = Json.Str(j, "character", null);
            a.State = Json.Str(j, "state", null);
            a.Name = Json.Str(j, "name", a.State);
            a.Category = Json.Str(j, "category", "");
            a.SourceMethod = Json.Str(j, "sourceMethod", null);
            a.Width = (int)Json.Num(j, "width", 512);
            a.Height = (int)Json.Num(j, "height", 512);
            a.Loop = Json.Bool(j, "loop", true);
            var pivot = Json.Obj(j, "pivot");
            a.PivotX = Json.Num(pivot, "x", a.Width / 2.0);
            a.PivotY = Json.Num(pivot, "y", a.Height * 0.9375);
            var rm = Json.Obj(j, "rootMotion");
            a.RecommendedSpeedPxPerSec = Json.Num(rm, "recommendedSpeedPxPerSec", 0);
            a.RootMotionDirection = (int)Json.Num(rm, "direction", 0);
            int defaultDur = (int)Json.Num(j, "frameDurationMs", 100);
            var frames = Json.Arr(j, "frames");
            if (frames != null)
            {
                foreach (var fo in frames)
                {
                    var f = fo as Dictionary<string, object>;
                    var file = Json.Str(f, "file", null);
                    if (file == null) continue;
                    a.FrameFiles.Add(Path.GetFullPath(Path.Combine(dir, file.Replace('/', Path.DirectorySeparatorChar))));
                    a.FrameDurationsMs.Add(Math.Max(1, (int)Json.Num(f, "durationMs", defaultDur)));
                }
            }
            var sheet = Json.Obj(j, "spriteSheet");
            if (sheet != null)
            {
                // Field names/case are read exactly as they appear in the JSON ("spriteSheet", "file").
                var sf = Json.Str(sheet, "file", null);
                if (sf != null) a.SpriteSheetFile = Path.Combine(dir, sf);
                a.SheetColumns = (int)Json.Num(sheet, "columns", 6);
                a.SheetRows = (int)Json.Num(sheet, "rows", 4);
            }
            var pers = Json.Obj(j, "personality");
            if (pers != null)
                a.Personality = new DragPersonality
                {
                    Label = Json.Str(pers, "label", null),
                    HoldFrameMs = (int)Json.Num(pers, "holdFrameMs", 0),
                    MaxSwing = Json.Num(pers, "maxSwing", 0),
                    Sensitivity = Json.Num(pers, "dragSensitivity", 0),
                };
            var tp = Json.Obj(j, "targetPoint");
            if (tp != null && tp.ContainsKey("x") && tp.ContainsKey("y")) a.TargetPoint = new[] { Json.Num(tp, "x", 0), Json.Num(tp, "y", 0) };
            var ia = Json.Obj(j, "iconAnchor");
            if (ia != null)
            {
                var anchor = new IconAnchor();
                anchor.CoordinateSpace = Json.Str(ia, "coordinateSpace", "frame-pixels");
                var r = Json.Obj(ia, "rect");
                anchor.Rect = new IntRect((int)Json.Num(r, "x", 0), (int)Json.Num(r, "y", 0), (int)Json.Num(r, "width", 64), (int)Json.Num(r, "height", 64));
                var cp = Json.Obj(ia, "contactPoint");
                anchor.ContactX = (int)Json.Num(cp, "x", anchor.Rect.X);
                anchor.ContactY = (int)Json.Num(cp, "y", anchor.Rect.Y);
                a.IconAnchor = anchor;
            }
            return a;
        }

        /// <summary>
        /// The configured folder if it has a manifest; otherwise the newest "角色动作素材_vN" (highest N) found in
        /// startDir or one of its parents.
        /// </summary>
        public static string FindAssetRoot(string configured, string startDir)
        {
            if (!string.IsNullOrEmpty(configured) && File.Exists(Path.Combine(configured, "manifest.json"))) return configured;
            var all = FindAssetRoots(startDir);
            return all.Count > 0 ? all[0] : null;
        }

        /// <summary>v1 used another layout (no per-animation animation.json); the app reads v2 and newer.</summary>
        public const int MinVersion = 2;

        /// <summary>All asset folders (v2+) next to the app (nearest parent that has any), newest version first.</summary>
        public static List<string> FindAssetRoots(string startDir)
        {
            var found = new List<KeyValuePair<int, string>>();
            var d = new DirectoryInfo(startDir);
            while (d != null && found.Count == 0)
            {
                try
                {
                    foreach (var sub in d.GetDirectories("角色动作素材_v*"))
                    {
                        int n;
                        if (!int.TryParse(sub.Name.Substring("角色动作素材_v".Length), out n) || n < MinVersion) continue;
                        if (File.Exists(Path.Combine(sub.FullName, "manifest.json"))) found.Add(new KeyValuePair<int, string>(n, sub.FullName));
                    }
                }
                catch (Exception) { }
                d = d.Parent;
            }
            found.Sort((a, b) => b.Key.CompareTo(a.Key));
            var r = new List<string>();
            foreach (var kv in found) r.Add(kv.Value);
            return r;
        }

        /// <summary>Add-on packages applied on top of the base pack (e.g. 角色拖拽反馈_v2).</summary>
        public List<string> AddonRoots = new List<string>();

        /// <summary>
        /// Newest add-on folder "&lt;prefix&gt;vN" with a manifest.patch.json, searched from startDir upwards
        /// (nearest parent that has one).
        /// </summary>
        public static string FindAddonRoot(string prefix, string startDir)
        {
            var d = new DirectoryInfo(startDir);
            while (d != null)
            {
                int best = -1; string bestDir = null;
                try
                {
                    foreach (var sub in d.GetDirectories(prefix + "v*"))
                    {
                        int n;
                        if (!int.TryParse(sub.Name.Substring(prefix.Length + 1), out n)) continue;
                        if (n > best && File.Exists(Path.Combine(sub.FullName, "manifest.patch.json"))) { best = n; bestDir = sub.FullName; }
                    }
                }
                catch (Exception) { }
                if (bestDir != null) return bestDir;
                d = d.Parent;
            }
            return null;
        }

        /// <summary>
        /// Reads an add-on's manifest.patch.json and adds (or replaces) its animations, read in place from the
        /// add-on folder: the base pack is never modified, and removing the add-on folder undoes it.
        /// Returns the number of animations applied. Characters the base pack doesn't have are ignored.
        /// </summary>
        public int ApplyPatch(string addonRoot, string manifestName = "manifest.patch.json")
        {
            if (string.IsNullOrEmpty(addonRoot)) return 0;
            var path = Path.Combine(addonRoot, manifestName);
            if (!File.Exists(path)) return 0;
            var m = Json.ParseObject(File.ReadAllText(path, System.Text.Encoding.UTF8));
            int n = 0;
            var chars = Json.Arr(m, "characters");
            if (chars == null) return 0;
            foreach (var co in chars)
            {
                var c = co as Dictionary<string, object>;
                CharacterInfo ci;
                if (c == null || !Characters.TryGetValue(Json.Str(c, "id", ""), out ci)) continue;
                var anims = Json.Obj(c, "animations");
                if (anims == null) continue;
                foreach (var kv in anims)
                {
                    var a = kv.Value as Dictionary<string, object>;
                    var cfg = a != null ? Json.Str(a, "config", null) : null;
                    if (cfg == null) continue;
                    var full = Path.GetFullPath(Path.Combine(addonRoot, cfg.Replace('/', Path.DirectorySeparatorChar)));
                    if (!File.Exists(full)) continue;
                    ci.AnimationConfigs[kv.Key] = full;
                    ci.AnimationCategories[kv.Key] = Json.Str(a, "category", "");
                    ci.AnimationNames[kv.Key] = Json.Str(a, "name", kv.Key);
                    ci.AnimationSources[kv.Key] = Json.Str(a, "sourceMethod", null);
                    if (manifestName == ExtensionManifest) ci.MatchSize.Add(kv.Key);
                    lock (_lock) _animCache.Remove(ci.Id + "/" + kv.Key);
                    n++;
                }
            }
            if (n > 0) AddonRoots.Add(addonRoot);
            return n;
        }

        public const string ExtensionManifest = "manifest.extension.json";

        /// <summary>
        /// Newest extension pack "&lt;prefix&gt;vN…" (e.g. 角色动作素材_v5_第二阶段增补) that has a manifest.extension.json,
        /// searched from startDir upwards. Extensions only add animations to the base pack.
        /// </summary>
        public static string FindExtensionRoot(string prefix, string startDir)
        {
            var all = FindExtensionRoots(prefix, startDir);
            return all.Count > 0 ? all[all.Count - 1] : null;
        }

        /// <summary>
        /// Every extension pack "&lt;prefix&gt;vN…" with a manifest.extension.json (nearest parent that has any), oldest
        /// first, so they can all be applied in order (v5 第二阶段增补, then v6 上下行走增补, ...).
        /// </summary>
        public static List<string> FindExtensionRoots(string prefix, string startDir)
        {
            var found = new List<KeyValuePair<int, string>>();
            var d = new DirectoryInfo(startDir);
            while (d != null && found.Count == 0)
            {
                try
                {
                    foreach (var sub in d.GetDirectories(prefix + "v*"))
                    {
                        var rest = sub.Name.Substring(prefix.Length + 1);
                        int len = 0;
                        while (len < rest.Length && char.IsDigit(rest[len])) len++;
                        int n;
                        if (len == 0 || !int.TryParse(rest.Substring(0, len), out n)) continue;
                        if (File.Exists(Path.Combine(sub.FullName, ExtensionManifest))) found.Add(new KeyValuePair<int, string>(n, sub.FullName));
                    }
                }
                catch (Exception) { }
                d = d.Parent;
            }
            found.Sort((a, b) => a.Key != b.Key ? a.Key.CompareTo(b.Key) : string.CompareOrdinal(a.Value, b.Value));
            var r = new List<string>();
            foreach (var kv in found) r.Add(kv.Value);
            return r;
        }

        public static int VersionOfFolder(string root)
        {
            int n;
            var name = Path.GetFileName((root ?? "").TrimEnd(Path.DirectorySeparatorChar));
            return name.StartsWith("角色动作素材_v") && int.TryParse(name.Substring("角色动作素材_v".Length), out n) ? n : 0;
        }
    }

    /// <summary>Maps elapsed time to frame index using per-frame durations (delta-time, not frame counting).</summary>
    public static class AnimationTimeline
    {
        public static int FrameAt(IList<int> durations, long elapsedMs, bool loop)
        {
            if (durations == null || durations.Count == 0) return 0;
            long total = 0;
            foreach (var d in durations) total += d;
            if (elapsedMs < 0) elapsedMs = 0;
            long t;
            if (loop) t = elapsedMs % total;
            else
            {
                if (elapsedMs >= total) return durations.Count - 1;
                t = elapsedMs;
            }
            long acc = 0;
            for (int i = 0; i < durations.Count; i++)
            {
                acc += durations[i];
                if (t < acc) return i;
            }
            return durations.Count - 1;
        }

        public static int LoopsCompleted(IList<int> durations, long elapsedMs)
        {
            long total = 0;
            foreach (var d in durations) total += d;
            if (total <= 0) return 0;
            return (int)(elapsedMs / total);
        }
    }
}

namespace AgentPet.Core
{
    /// <summary>
    /// Newer add-on frames may be drawn a little bigger or lower in the 512 canvas than the base pack. This maps an
    /// animation onto the base size: scale about the horizontal centre, feet kept on the base's feet line.
    /// Rows are content bounds in 512-space (top / bottom of the opaque pixels of a neutral first frame).
    /// </summary>
    public struct SizeFit
    {
        public double Scale, OffsetY;   // y' = y * Scale + OffsetY ; x' = 256 + (x - 256) * Scale
        public bool IsIdentity { get { return Math.Abs(Scale - 1) < 0.02 && Math.Abs(OffsetY) < 2; } }

        public static SizeFit Compute(int refTop, int refBottom, int top, int bottom)
        {
            var f = new SizeFit { Scale = 1, OffsetY = 0 };
            int refH = refBottom - refTop, h = bottom - top;
            if (refH <= 20 || h <= 20) return f;
            f.Scale = Math.Max(0.7, Math.Min(1.3, refH / (double)h));
            f.OffsetY = refBottom - bottom * f.Scale;
            return f;
        }
    }
}

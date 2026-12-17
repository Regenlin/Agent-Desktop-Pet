using System;
using System.IO;
using System.Linq;
using AgentPet.Core;

namespace AgentPet.Tests
{
    public static class TalkAnimTests
    {
        public static void TestSummonOncePerHelper()
        {
            var s = new Supervisor(new Random(1));
            Assert.Equal(1, s.NewlySummoned(new[] { "a" }).Count, "new helper summons");
            Assert.Equal(0, s.NewlySummoned(new[] { "a" }).Count, "same helper doesn't summon again");
            Assert.Equal(1, s.NewlySummoned(new[] { "a", "b" }).Count, "second helper summons");
            s.NewlySummoned(new string[0]);
            Assert.Equal(1, s.NewlySummoned(new[] { "a" }).Count, "after it left, a new summon plays again");
        }

        public static void TestSuperviseTiming()
        {
            var s = new Supervisor(new Random(1));
            Assert.True(!s.Due(0, true), "not right away");
            Assert.True(!s.Due(3000, true), "waits the first delay");
            Assert.True(s.Due(4000, true), "first cheer");
            Assert.True(!s.Due(9000, true), "then a gap");
            Assert.True(s.Due(4000 + s.MaxGapMs, true), "next one within MaxGap");
            Assert.True(!s.Due(100000, false), "nobody working: nothing");
            Assert.True(!s.Due(100001, true), "restarts the first delay");
            Assert.True(s.PickMove(a => a == "supervise_whip") == "supervise_whip", "only moves she has");
            Assert.True(s.PickMove(a => false) == null, "none at all");
        }

        public static void TestSizeFitMatchesBase()
        {
            var f = SizeFit.Compute(68, 476, 14, 488);   // Gemini idle vs. her speaking frame
            Assert.True(f.Scale > 0.85 && f.Scale < 0.87, "shrunk to the base height: " + f.Scale);
            Assert.True(Math.Abs(488 * f.Scale + f.OffsetY - 476) < 0.5, "feet on the base feet line");
            Assert.True(Math.Abs(14 * f.Scale + f.OffsetY - 68) < 1, "head where the base head is");
            Assert.True(SizeFit.Compute(66, 474, 66, 474).IsIdentity, "same size: untouched");
            Assert.True(SizeFit.Compute(0, 0, 10, 400).Scale == 1, "unreadable reference: untouched");
        }

        public static void TestExtensionPackIsFound()
        {
            var root = Path.Combine(Path.GetTempPath(), "agentpet_ext_" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(Path.Combine(root, "角色动作素材_v4"));
                Directory.CreateDirectory(Path.Combine(root, "角色动作素材_v5_第二阶段增补"));
                Directory.CreateDirectory(Path.Combine(root, "角色动作素材_v6_没有清单"));
                File.WriteAllText(Path.Combine(root, "角色动作素材_v5_第二阶段增补", AssetCatalog.ExtensionManifest), "{}");
                var found = AssetCatalog.FindExtensionRoot("角色动作素材_", Path.Combine(root, "角色动作素材_v4"));
                Assert.True(found != null && found.EndsWith("角色动作素材_v5_第二阶段增补"), "newest folder with an extension manifest: " + found);
            }
            finally { try { Directory.Delete(root, true); } catch (Exception) { } }
        }

        public static void TestAllExtensionPacksAreFoundOldestFirst()
        {
            var root = Path.Combine(Path.GetTempPath(), "agentpet_ext_" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(Path.Combine(root, "角色动作素材_v4"));
                foreach (var name in new[] { "角色动作素材_v6_上下行走增补", "角色动作素材_v5_第二阶段增补" })
                {
                    Directory.CreateDirectory(Path.Combine(root, name));
                    File.WriteAllText(Path.Combine(root, name, AssetCatalog.ExtensionManifest), "{}");
                }
                Directory.CreateDirectory(Path.Combine(root, "角色动作素材_v7_没有清单"));
                var all = AssetCatalog.FindExtensionRoots("角色动作素材_", Path.Combine(root, "角色动作素材_v4"));
                Assert.Equal(2, all.Count, "both packs with a manifest");
                Assert.True(all[0].EndsWith("v5_第二阶段增补") && all[1].EndsWith("v6_上下行走增补"), "oldest first: " + string.Join(", ", all));
                Assert.True(AssetCatalog.FindExtensionRoot("角色动作素材_", Path.Combine(root, "角色动作素材_v4")).EndsWith("v6_上下行走增补"), "newest");
            }
            finally { try { Directory.Delete(root, true); } catch (Exception) { } }
        }

        public static void TestRealUpDownWalksLoad()
        {
            var v4 = AssetCatalog.FindAssetRoot(null, AppDomain.CurrentDomain.BaseDirectory);
            if (v4 == null) return;
            var cat = AssetCatalog.Load(v4);
            foreach (var ext in AssetCatalog.FindExtensionRoots("角色动作素材_", Path.GetDirectoryName(v4))) cat.ApplyPatch(ext, AssetCatalog.ExtensionManifest);
            if (!cat.HasAnimation("claude", "walk_up")) return;   // v6 pack not present
            foreach (var c in new[] { "claude", "codex", "deepseek", "gemini" })
                foreach (var a in new[] { "walk_up", "walk_down" })
                {
                    Assert.True(cat.HasAnimation(c, a), c + " has " + a);
                    var info = cat.GetAnimation(c, a);
                    Assert.True(info.FrameCount == 8 && info.Loop, c + " " + a + " loops 8 frames");
                    Assert.True(info.MatchSizeOf != null, c + " " + a + " fitted to the base size");
                }
            Assert.True(cat.HasAnimation("claude", "speaking") && cat.HasAnimation("claude", "walk_left"), "v5 additions and base walks kept");
        }

        public static void TestRealExtensionAddsTalkAnimations()
        {
            var v4 = AssetCatalog.FindAssetRoot(null, AppDomain.CurrentDomain.BaseDirectory);
            if (v4 == null) return;
            var ext = AssetCatalog.FindExtensionRoots("角色动作素材_", Path.GetDirectoryName(v4)).Find(p => p.Contains("v5_"));
            if (ext == null) return;
            var cat = AssetCatalog.Load(v4);
            int n = cat.ApplyPatch(ext, AssetCatalog.ExtensionManifest);
            Assert.True(n >= 15, "all 15 new animations applied: " + n);
            foreach (var c in new[] { "claude", "codex", "deepseek", "gemini" })
                foreach (var a in new[] { "reaction_question", "reaction_surprised", "speaking" })
                    Assert.True(cat.HasAnimation(c, a), c + " has " + a);
            Assert.True(cat.HasAnimation("gemini", "summon_model") && cat.HasAnimation("gemini", "supervise_whip"), "gemini extras");
            Assert.True(cat.GetAnimation("claude", "speaking").FrameCount == 8, "speaking frames load");
            Assert.True(cat.HasAnimation("claude", "idle_breathe"), "base pack kept");
            Assert.True(cat.GetAnimation("gemini", "speaking").MatchSizeOf != null, "new frames are fitted to the base size");
            Assert.True(cat.GetAnimation("gemini", "idle_breathe").MatchSizeOf == null, "base frames are not");
        }
    }
}

namespace AgentPet.Tests
{
    public static class DshAccountTests
    {
        public static void TestFollowsDesktopModel()
        {
            string p, m;
            AgentPet.Core.DshAccount.DesktopModel("- id: ui-chat\n  config:\n    model: nope\n- id: agent-default-model\n  name: x\n  config:\n    provider: deepseek-account\n    model: deepseek-pro\n- id: whale\n  config:\n    model: other\n", out p, out m);
            Assert.Equal("deepseek-account", p, "provider from the desktop profile");
            Assert.Equal("deepseek-pro", m, "model from the agent-default-model entry only");
            AgentPet.Core.DshAccount.DesktopModel(null, out p, out m);
            Assert.Equal("deepseek-flash", m, "default model");
            AgentPet.Core.DshAccount.DesktopModel("- id: agent-default-model\n  config:\n    model: !!js evil()\n", out p, out m);
            Assert.Equal("deepseek-flash", m, "anything but a plain id is ignored");
            var patch = AgentPet.Core.DshAccount.Patch("deepseek-account", "deepseek-pro");
            Assert.True(patch.Contains("dsh-authorization") && patch.Contains("dsh-credentials-local") && patch.Contains("model: deepseek-pro"), "patch turns on sign-in and keeps the model");
            Assert.True(!patch.ToLowerInvariant().Contains("key"), "no key in our file");
        }

        public static void TestSignInRequiredIsAnAuthError()
        {
            var ev = AgentPet.Core.DshStream.Parse("{\"type\":\"status\",\"phase\":\"turn_end\",\"reason\":{\"kind\":\"error\",\"error\":{\"message\":\"Sign in\",\"code\":\"ACCOUNT_SIGN_IN_REQUIRED\"}}}");
            Assert.True(ev.Count == 1 && ev[0].Kind == AgentPet.Core.ConnKind.AuthError && ev[0].Text.Contains("登录"), "tells the user to sign in to DeepSeek");
        }
    }
}

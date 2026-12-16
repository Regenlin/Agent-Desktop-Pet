using System.Collections.Generic;
using AgentPet.Core;

namespace AgentPet.Tests
{
    public static class IconTripTests
    {
        private static readonly IntRect Area = new IntRect(0, 0, 2560, 1392);
        private static readonly IntRect CodexAnchor = new IntRect(304, 387, 64, 64);

        public static void TestSpotAlignsAnchorWithRealIcon()
        {
            // 512 px displayed: scale 1, the anchor rect's top-left lands exactly on the icon's top-left.
            var icon = new IntRect(1200, 900, 64, 64);
            var spot = IconPlacement.Compute(icon, CodexAnchor, 512, 512, 80, Area);
            Assert.True(spot != null && !spot.Mirror, "spot found, not mirrored");
            Assert.Equal(1200 - 304, (int)spot.X, "x");
            Assert.Equal(900 - 387 - 80, (int)spot.Y, "y includes the bubble strip");
        }

        public static void TestSpotScalesWithDisplaySize()
        {
            var icon = new IntRect(2206, 1035, 72, 72);
            var spot = IconPlacement.Compute(icon, CodexAnchor, 512, 288, 86, Area);
            Assert.True(spot != null, "spot");
            Assert.Equal(2035, (int)System.Math.Round(spot.X), "x = 2206 - 304*0.5625");
            Assert.Equal(731, (int)System.Math.Round(spot.Y), "y = 1035 - 387*0.5625 - 86");
        }

        public static void TestIconNearLeftEdgeUsesMirroredPose()
        {
            // The pose stands left of the icon; at x=21 there is no room, so the mirrored pose stands to its right.
            var icon = new IntRect(21, 600, 72, 72);
            var spot = IconPlacement.Compute(icon, CodexAnchor, 512, 288, 86, Area);
            Assert.True(spot != null && spot.Mirror, "mirrored");
            double s = 288 / 512.0;
            // Mirrored frame: the anchor rect's right edge (512-304 from the right) meets the icon's right edge.
            Assert.Equal((int)System.Math.Round(icon.Right - (512 - 304) * s), (int)System.Math.Round(spot.X), "mirrored x");

            var body = Collision.Body(spot.X, spot.Y, 288, 86);
            Assert.True(body.X >= 0, "body inside the work area");
        }

        public static void TestTopRowIconIsSkipped()
        {
            // The character would have to stand above the screen to reach an icon at y=6.
            var icon = new IntRect(400, 6, 72, 72);
            Assert.True(IconPlacement.Compute(icon, CodexAnchor, 512, 288, 86, Area) == null, "no spot");
        }

        public static void TestCalibrationOffsetIsApplied()
        {
            var icon = new IntRect(1200, 900, 64, 64);
            var a = IconPlacement.Compute(icon, CodexAnchor, 512, 512, 80, Area);
            var b = IconPlacement.Compute(icon, CodexAnchor, 512, 512, 80, Area, 5, -3);
            Assert.Equal((int)a.X + 5, (int)b.X, "offset x");
            Assert.Equal((int)a.Y - 3, (int)b.Y, "offset y");
        }

        private static List<DesktopIcon> Desk()
        {
            return new List<DesktopIcon>
            {
                new DesktopIcon { Name = "Microsoft Edge", ParsingName = @"C:\Users\u\Desktop\Microsoft Edge.lnk" },
                new DesktopIcon { Name = "DeepSeek Harness", ParsingName = @"C:\Users\u\Desktop\DeepSeek Harness.lnk" },
                new DesktopIcon { Name = "Gemini", ParsingName = @"C:\Users\u\Desktop\Gemini.lnk" },
                new DesktopIcon { Name = "notes.txt", ParsingName = @"C:\Users\u\Desktop\notes.txt" },
            };
        }

        public static void TestDefaultTargetIsTheAgentsOwnShortcut()
        {
            Assert.Equal("DeepSeek Harness", IconTargets.Resolve("deepseek", null, Desk()).Name, "deepseek");
            Assert.Equal("Gemini", IconTargets.Resolve("gemini", null, Desk()).Name, "gemini");
            Assert.True(IconTargets.Resolve("claude", null, Desk()) == null, "no claude shortcut: no visit");
            Assert.True(IconTargets.Resolve("codex", null, Desk()) == null, "never another agent's shortcut");
        }

        public static void TestChosenTargetWinsAndMustExist()
        {
            Assert.Equal("notes.txt", IconTargets.Resolve("claude", @"c:\users\u\desktop\NOTES.txt", Desk()).Name, "chosen item");
            Assert.True(IconTargets.Resolve("deepseek", @"C:\Users\u\Desktop\gone.lnk", Desk()) == null,
                "a chosen item that is gone cancels, it does not fall back to a guess");
        }

        public static void TestMovedIconIsDetected()
        {
            var a = new IntRect(711, 1035, 72, 72);
            Assert.True(IconTargets.SamePlace(a, new IntRect(712, 1034, 72, 72)), "1 px jitter is the same place");
            Assert.True(!IconTargets.SamePlace(a, new IntRect(826, 1035, 72, 72)), "moved one cell");
            Assert.True(!IconTargets.SamePlace(a, new IntRect(711, 1035, 48, 48)), "icon size changed");
        }

        public static void TestIconGeometryMatchesMeasuredLayout()
        {
            // Measured on this machine (150 %, medium icons): item (21,2) → image (21,6) 72×72.
            var r = DesktopIcons.IconInCell(21, 2, 72);
            Assert.Equal(21, r.X, "x"); Assert.Equal(6, r.Y, "y"); Assert.Equal(72, r.Width, "w");
        }

        public static void TestIconSettingsDefaults()
        {
            var s = PetSettings.CreateDefault();
            Assert.True(s.IconTargets != null && s.IconTargets.Count == 0, "auto target");
            Assert.True(s.IconVisitShare > 0 && s.IconVisitShare <= 0.5, "some walks visit the icon");
            s.IconVisitShare = 3; s.Normalize();
            Assert.True(s.IconVisitShare <= 1, "clamped");
        }

        public static void TestIconLinesExist()
        {
            var p = new LinePicker(new System.Random(1));
            Assert.True(!string.IsNullOrEmpty(p.Pick(LineKind.IconLook, "codex")), "look line");
            Assert.True(!string.IsNullOrEmpty(p.Pick(LineKind.IconGone, "claude")), "gone line");
        }
    }
}

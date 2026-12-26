using System.Text.Json.Nodes;
using OpenRevelare.Core;
using Xunit;

namespace OpenRevelare.Tests;

public sealed class FrameEditVersionTests
{
    [Fact]
    public void Project_versions_share_dust_masks_and_restore_with_current_roll_settings()
    {
        string path = Path.Combine(Path.GetTempPath(), $"frame-history-{Guid.NewGuid():N}.ncproj");
        try
        {
            var mask = new DustMask(8, 8, (0, 0, 1, 1), [new(1, 2, 4)]);
            var state = new FrameParams { ExposureEv = 1.25, DustEnabled = true, AutomaticDustMask = mask,
                Hsl = default(HslSettings).With(HslBand.Orange, new(0.2, -0.15, 0.1)),
                CurvePointsR = [(0.2, 0.15)], CropRect = (0.1, 0.2, 0.7, 0.6) };
            var version = FrameEditVersion.Capture("First", DateTimeOffset.UtcNow, state);
            state.ExposureEv = 2;
            var history = FrameEditVersion.Capture(null, DateTimeOffset.UtcNow, state);
            var active = new FrameParams { OutputSpace = "AdobeRGB", PrintLut = "custom.cube",
                Hsl = default(HslSettings).With(HslBand.Blue, new(0.1, 0.5, 0.3)) };
            Project.Save(path, new Project.Data
            {
                Frames = [new Project.Frame { SourcePath = "frame.tif", Params = active,
                    EditVersions = [version, history] }],
            });

            var json = JsonNode.Parse(File.ReadAllText(path))!;
            Assert.Single(json["frames"]![0]!["edit_dust_masks"]!.AsArray());
            var frame = Assert.Single(Project.Load(path).Frames);
            Assert.Equal(2, frame.EditVersions.Count);
            var restored = frame.EditVersions[0].RestoreTo(frame.Params);
            Assert.Equal(version.CreatedAt, frame.EditVersions[0].CreatedAt);
            Assert.Equal(1.25, restored.ExposureEv);
            Assert.Equal(state.CurvePointsR, restored.CurvePointsR);
            Assert.Equal(active.Hsl, frame.Params.Hsl);
            Assert.Equal(state.Hsl, restored.Hsl);
            var neutralHsl = restored.Clone();
            neutralHsl.Hsl = default;
            Assert.False(FrameEditVersion.SameEdits(restored, neutralHsl));
            Assert.Equal(state.CropRect, restored.CropRect);
            Assert.Equal(mask.ContentHash, restored.AutomaticDustMask?.ContentHash);
            Assert.Equal(active.OutputSpace, restored.OutputSpace);
            Assert.Equal(frame.Params.PrintLut, restored.PrintLut);
        }
        finally { File.Delete(path); }
    }
}

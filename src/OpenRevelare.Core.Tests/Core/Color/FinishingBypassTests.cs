using OpenRevelare.ColorManagement;
using OpenRevelare.Core;
using Xunit;

namespace OpenRevelare.Tests;

public sealed class FinishingBypassTests
{
    [Theory]
    [InlineData(ColorPipelineVersion.LegacyV1, false, 0)]
    [InlineData(ColorPipelineVersion.LegacyV1, true, 0)]
    [InlineData(ColorPipelineVersion.ManagedV2, true, 0)]
    [InlineData(ColorPipelineVersion.ManagedV2, true, 800)]
    public void Each_disabled_module_renders_like_neutral_values_without_resetting_its_settings(
        ColorPipelineVersion version, bool displayReferred, double hdrPeak)
    {
        using var cmm = new LittleCmsEngine();
        var pixels = new ImageBuffer(9, 7);
        for (int i = 0; i < pixels.Data.Length; i++) pixels.Data[i] = 0.025f + 0.37f * (i % 29) / 28;
        var source = new WorkingFrame(pixels, WorkingSpaceId.LinearAcesCgV1,
            WorkingAdmission.LegacyUncharacterizedPassthrough, new SourceDescriptor("finishing", "finishing",
                new UncharacterizedPixelEncoding(CaptureKind.Synthetic, "finishing",
                    CompatibilityPolicy.LegacyTreatNumbersAsWorking, TransferState.Unknown, NumericRange.Extended), "synthetic"));
        var parameters = new FrameParams
        {
            DisplayReferredStage2 = displayReferred, HdrPeakNits = hdrPeak,
            WbGains = [1.12, 0.92, 0.86], ExposureEv = 0.45, Contrast = 0.23, Saturation = 0.31,
            BlackPoint = 0.07, WhitePoint = 0.84, Shadows = 0.27, Highlights = -0.16,
            CurvePointsM = [(0, 0.03), (0.48, 0.57), (1, 0.9)], CurveHasEndpoints = true,
        };
        foreach (HslBand band in Enum.GetValues<HslBand>()) parameters.Hsl = parameters.Hsl.With(band, new(0.4, -0.2, 0.1));
        var active = Pipeline.Render(source, parameters, version, cmm);

        (FinishingModule Module, Action<FrameParams> Neutralize)[] cases =
        [
            (FinishingModule.Exposure, p => p.ExposureEv = 0),
            (FinishingModule.Contrast, p => p.Contrast = 0),
            (FinishingModule.Saturation, p => p.Saturation = 0),
            (FinishingModule.WhiteBalance, p => p.WbGains = [1, 1, 1]),
            (FinishingModule.Tone, p => { p.BlackPoint = p.Shadows = p.Highlights = 0; p.WhitePoint = 1; }),
            (FinishingModule.Curves, p => p.CurvePointsM.Clear()),
            (FinishingModule.Hsl, p => p.Hsl = default),
        ];

        foreach (var (module, neutralize) in cases)
        {
            var neutral = parameters.Clone();
            neutralize(neutral);
            var bypassed = parameters.Clone();
            bypassed.BypassedFinishingModules = module;
            float[] expected = Pipeline.Render(source, neutral, version, cmm).Pixels.Data;
            Assert.False(active.Pixels.Data.AsSpan().SequenceEqual(expected), module.ToString());
            Assert.Equal(expected, Pipeline.Render(source, bypassed, version, cmm).Pixels.Data);
            if (version == ColorPipelineVersion.ManagedV2)
            {
                var film = Pipeline.PrepareFilm(source, bypassed);
                var prepared = Pipeline.PrepareManagedCurves(film, bypassed, cmm);
                Assert.Equal(expected, Pipeline.RenderManagedCurves(prepared, bypassed).Pixels.Data);
            }
            bypassed.BypassedFinishingModules = FinishingModule.None;
            Assert.True(FrameEditVersion.SameEdits(parameters, bypassed));
        }
    }
}

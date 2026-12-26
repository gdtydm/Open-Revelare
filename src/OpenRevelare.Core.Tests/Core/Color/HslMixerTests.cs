using OpenRevelare.ColorManagement;
using OpenRevelare.Core;
using Xunit;

namespace OpenRevelare.Tests;

public sealed class HslMixerTests
{
    [Fact]
    public void Positive_region_selects_the_dominant_band_and_ignores_near_neutral_pixels()
    {
        var image = new ImageBuffer(4, 1, [0.9f, 0.1f, 0.13f, 0.88f, 0.11f, 0.1f,
            0.47f, 0.48f, 0.48f, 0.15f, 0.15f, 0.85f]);
        var positive = Pipeline.DescribeRenderedPixels(image, new FrameParams(), ColorPipelineVersion.ManagedV2);

        Assert.Equal(HslBand.Red, HslMixer.PickBand(positive, (0, 0, 1, 1)));
        Assert.Equal(HslBand.Red, HslMixer.PickBand(positive, (0, 0, 0.25, 1)));
        Assert.Equal(HslBand.Red, HslMixer.PickBand(positive, (0.25, 0, 0.25, 1)));
        Assert.Null(HslMixer.PickBand(positive, (0.5, 0, 0.25, 1)));
        Assert.Equal(HslBand.Blue, HslMixer.PickBand(positive, (0.75, 0, 0.25, 1)));
    }

    [Fact]
    public void Each_adjustment_targets_the_selected_color_and_preserves_neutrals()
    {
        float[] source = [0.8f, 0.2f, 0.2f, 0.2f, 0.2f, 0.8f, 0.4f, 0.4f, 0.4f];
        foreach (var adjustment in new HslAdjustment[] { new(1, 0, 0), new(0, -1, 0), new(0, 0, 1) })
        {
            var p = new FrameParams { Hsl = default(HslSettings).With(HslBand.Red, adjustment) };
            var data = (float[])source.Clone();
            HslMixer.Apply(data, p);
            Assert.False(data.AsSpan(0, 3).SequenceEqual(source.AsSpan(0, 3)));
            Assert.True(data.AsSpan(3).SequenceEqual(source.AsSpan(3)));
            if (adjustment.Hue > 0) Assert.True(data[1] > source[1]);
            if (adjustment.Saturation < 0) Assert.Equal(data[0], data[1]);
            if (adjustment.Lightness > 0) Assert.All(data[..3], value => Assert.InRange(value, 0.99999f, 1.00001f));

            p.Monochrome = true;
            var mono = (float[])source.Clone();
            HslMixer.Apply(mono, p);
            Assert.Equal(source, mono);
        }
    }

    [Theory]
    [InlineData(ColorPipelineVersion.ManagedV2, 0)]
    [InlineData(ColorPipelineVersion.ManagedV2, 1000)]
    [InlineData(ColorPipelineVersion.LegacyV1, 0)]
    public void Red_hsl_targets_the_red_positive_produced_by_inverting_a_cyan_negative(
        ColorPipelineVersion version, double hdrPeak)
    {
        var sourcePixels = new ImageBuffer(1, 1, [0.07f, 0.4f, 0.4f]);
        var encoding = new UncharacterizedPixelEncoding(CaptureKind.Synthetic, "HSL test",
            CompatibilityPolicy.LegacyTreatNumbersAsWorking, TransferState.Unknown, NumericRange.Extended);
        var source = new WorkingFrame(sourcePixels, WorkingSpaceId.LinearAcesCgV1,
            WorkingAdmission.LegacyUncharacterizedPassthrough,
            new SourceDescriptor("hsl-test", "HSL test", encoding, "test RGB"));
        using var cmm = new LittleCmsEngine();
        var p = new FrameParams { HdrPeakNits = hdrPeak, OutputSpace = "sRGB" };
        var original = Pipeline.Render(source, p, version, cmm);
        Assert.True(original.Pixels.Data[0] > original.Pixels.Data[1]);
        p.Hsl = p.Hsl.With(HslBand.Red, new(0, -1, 0));
        var edited = Pipeline.Render(source, p, version, cmm);
        Assert.True(edited.Pixels.Data[0] - edited.Pixels.Data[1] < original.Pixels.Data[0] - original.Pixels.Data[1]);
        var film = Pipeline.PrepareFilm(source, p);
        Assert.Equal(edited.Pixels.Data, Pipeline.RenderPreparedFilm(film, p, version, cmm).Pixels.Data);
        if (version == ColorPipelineVersion.ManagedV2)
        {
            var curves = Pipeline.PrepareManagedCurves(film, p, cmm);
            Assert.Equal(edited.Pixels.Data, Pipeline.RenderManagedCurves(curves, p).Pixels.Data);
        }

        var linear = p.Clone();
        linear.OutputIntent = OutputIntent.None;
        Assert.Equal(film.Pixels.Data, Pipeline.Render(source, linear, version, cmm).Pixels.Data);
    }
}

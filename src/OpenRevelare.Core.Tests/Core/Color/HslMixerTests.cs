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
            if (adjustment.Saturation < 0)
                Assert.All(data[..3], value => Assert.InRange(Math.Abs(value - data[0]), 0, 1f / 255));
            if (adjustment.Lightness > 0)
            {
                Assert.True(data[0] > source[0] && data[1] > source[1]);
                Assert.True(data[0] - data[1] > .4f); // lifting red must not turn it white
            }

            p.Monochrome = true;
            var mono = (float[])source.Clone();
            HslMixer.Apply(mono, p);
            Assert.Equal(source, mono);
        }
    }

    [Theory]
    [InlineData("sRGB")]
    [InlineData("DisplayP3")]
    [InlineData("AdobeRGB")]
    [InlineData("Rec709")]
    public void Lifting_red_preserves_shadow_grain_and_moves_real_red(string space)
    {
        float[] rgb = [10, 10, 10, 12, 10, 10, 17, 10, 10, 180, 30, 30, 66, 14, 16];
        var input = Array.ConvertAll(rgb, v => v / 255);
        var p = new FrameParams { OutputSpace = space };
        p.Hsl = p.Hsl.With(HslBand.Red, new(0, 0, .45));
        HslMixer.Apply(input, p);
        for (int i = 0; i < 9; i++) Assert.InRange(Math.Abs(input[i] * 255 - rgb[i]), 0, 2);
        Assert.True(input[9] * 255 > 190);
        Assert.True(input[12] * 255 > 70);
        Assert.True(input[9] > input[10] + .4f);
    }

    [Theory]
    [InlineData(-.3)]
    [InlineData(-.2)]
    [InlineData(-.1)]
    [InlineData(.1)]
    [InlineData(.2)]
    [InlineData(.3)]
    public void Moderate_edits_leave_lone_pixels_and_neutral_grain_alone_but_keep_lines_and_patches(double value)
    {
        const int w = 17, h = 192;
        foreach (var edit in new HslAdjustment[] { new(value, 0, 0), new(0, value, 0), new(0, 0, value) })
        {
            var p = new FrameParams { Hsl = default(HslSettings).With(HslBand.Red, edit) };
            var data = Enumerable.Repeat(.12f, w * h * 3).ToArray();
            int Offset(int x, int y) => 3 * (y * w + x);
            void Red(int x, int y) => data[Offset(x, y)] = .65f;
            Red(0, 0);
            Red(5, 4);
            for (int i = 0; i < 5; i++)
            {
                Red(12, 62 + i);
                Red(4 + i, 126 + i);
                for (int j = 0; j < 5; j++) Red(3 + i, 62 + j);
            }
            for (int y = 20; y < 28; y++)
            for (int x = 3; x < 12; x++)
                data[Offset(x, y)] += (y + x) % 2 == 0 ? .045f : .025f;
            var original = (float[])data.Clone();
            HslMixer.Apply(data, p, width: w);
            bool Same(int x, int y) => data.AsSpan(Offset(x, y), 3).SequenceEqual(original.AsSpan(Offset(x, y), 3));
            Assert.True(Same(0, 0));
            Assert.True(Same(5, 4));
            Assert.True(Same(6, 24));
            Assert.False(Same(5, 64));
            Assert.False(Same(12, 64));
            Assert.False(Same(6, 128));
            // The cache reads an immutable input while export writes rolling
            // strips in place. The rows at strip boundaries must be identical.
            var input = Pipeline.DescribeRenderedPixels(new ImageBuffer(w, h, original), new FrameParams(), ColorPipelineVersion.ManagedV2);
            var prepared = new HslMixer.Prepared(input, ColorSpaces.Srgb);
            Assert.Equal(data, prepared.Render(p).Pixels.Data);
        }
    }

    [Fact]
    public void Mixed_edits_preserve_the_entire_neutral_axis_and_remain_bounded()
    {
        var p = new FrameParams();
        foreach (var band in Enum.GetValues<HslBand>())
            p.Hsl = p.Hsl.With(band, new(1, 1, ((int)band & 1) == 0 ? 1 : -1));
        var neutral = Enumerable.Range(0, 1025 * 3).Select(i => (i / 3) / 1024f).ToArray();
        var original = (float[])neutral.Clone();
        HslMixer.Apply(neutral, p);
        Assert.Equal(original, neutral);
        var random = new Random(7);
        var samples = Enumerable.Range(0, 3 * 8192).Select(_ => random.NextSingle()).ToArray();
        HslMixer.Apply(samples, p);
        Assert.All(samples, value => Assert.InRange(value, 0, 1));
    }

    [Fact]
    public void Reusing_the_last_table_never_crosses_profiles_or_edits()
    {
        var p = new FrameParams { OutputSpace = "sRGB" };
        p.Hsl = p.Hsl.With(HslBand.Red, new(.45, .2, .45));
        float[] Render()
        {
            float[] data = [.8f, .3f, .25f];
            HslMixer.Apply(data, p);
            return data;
        }
        var srgb = Render();
        p.OutputSpace = "DisplayP3";
        Assert.NotEqual(srgb, Render());
        p.OutputSpace = "sRGB";
        Assert.Equal(srgb, Render());
        p.Hsl = p.Hsl.With(HslBand.Red, new(-.45, .2, .45));
        Assert.NotEqual(srgb, Render());
    }

    [Fact]
    public void Extended_mixer_retains_negative_carriers_and_superwhite_detail()
    {
        var p = new FrameParams();
        p.Hsl = p.Hsl.With(HslBand.Red, new(0, 0, .45));
        float[] data = [1.5f, 1.5f, 1.5f, 1.3f, .15f, .15f, -.12f, .1f, .5f];
        HslMixer.Apply(data, p, 2f);
        Assert.Equal(1.5f, data[0]);
        Assert.True(data[3] > 1 && data[4] > .15f);
        Assert.Equal(-.12f, data[6]);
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

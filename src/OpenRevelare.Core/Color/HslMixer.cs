namespace OpenRevelare.Core;

public enum HslBand { Red, Orange, Yellow, Green, Aqua, Blue, Purple, Magenta }

/// <summary>The three normalized adjustments for one color range.</summary>
public readonly record struct HslAdjustment(double Hue, double Saturation, double Lightness)
{
    public HslAdjustment Clamped() => new(Clamp(Hue), Clamp(Saturation), Clamp(Lightness));

    private static double Clamp(double value) => double.IsFinite(value) ? Math.Clamp(value, -1, 1) : 0;
}

/// <summary>Immutable per-frame finishing settings, with zero adjustments as the default.</summary>
public readonly record struct HslSettings(
    HslAdjustment Red, HslAdjustment Orange, HslAdjustment Yellow, HslAdjustment Green,
    HslAdjustment Aqua, HslAdjustment Blue, HslAdjustment Purple, HslAdjustment Magenta)
{
    public HslAdjustment this[HslBand band] => band switch
    {
        HslBand.Red => Red,
        HslBand.Orange => Orange,
        HslBand.Yellow => Yellow,
        HslBand.Green => Green,
        HslBand.Aqua => Aqua,
        HslBand.Blue => Blue,
        HslBand.Purple => Purple,
        HslBand.Magenta => Magenta,
        _ => throw new ArgumentOutOfRangeException(nameof(band)),
    };

    public HslSettings With(HslBand band, HslAdjustment value)
    {
        value = value.Clamped();
        return band switch
        {
            HslBand.Red => this with { Red = value },
            HslBand.Orange => this with { Orange = value },
            HslBand.Yellow => this with { Yellow = value },
            HslBand.Green => this with { Green = value },
            HslBand.Aqua => this with { Aqua = value },
            HslBand.Blue => this with { Blue = value },
            HslBand.Purple => this with { Purple = value },
            HslBand.Magenta => this with { Magenta = value },
            _ => throw new ArgumentOutOfRangeException(nameof(band)),
        };
    }
}

public static class HslMixer
{
    internal const int HueSampleCount = 361;
    private static readonly int[] BandDegrees = [0, 30, 60, 120, 180, 240, 270, 300, 360];
    private const float NeutralChroma = 0.025f;

    /// <summary>Choose the color range with the strongest contribution in a positive patch.</summary>
    public static HslBand? PickBand(RenderedFrame positive, (double X, double Y, double W, double H) rect)
    {
        var image = positive.Pixels;
        bool extended = positive.Encoding.Range == OpenRevelare.ColorManagement.NumericRange.Extended;
        int left = Math.Clamp((int)Math.Floor(rect.X * image.Width), 0, image.Width);
        int top = Math.Clamp((int)Math.Floor(rect.Y * image.Height), 0, image.Height);
        int right = Math.Clamp((int)Math.Ceiling((rect.X + rect.W) * image.Width), left, image.Width);
        int bottom = Math.Clamp((int)Math.Ceiling((rect.Y + rect.H) * image.Height), top, image.Height);
        int stepX = Math.Max(1, (right - left + 127) / 128);
        int stepY = Math.Max(1, (bottom - top + 127) / 128);
        Span<double> scores = stackalloc double[BandDegrees.Length - 1];
        scores.Clear();

        for (int y = top + stepY / 2; y < bottom; y += stepY)
        for (int x = left + stepX / 2; x < right; x += stepX)
        {
            int index = (y * image.Width + x) * 3;
            float r = image.Data[index], g = image.Data[index + 1], b = image.Data[index + 2];
            if (extended)
            {
                r = Srgb.LinearToSrgbExtended(r);
                g = Srgb.LinearToSrgbExtended(g);
                b = Srgb.LinearToSrgbExtended(b);
            }
            float high = MathF.Max(r, MathF.Max(g, b));
            float chroma = high - MathF.Min(r, MathF.Min(g, b));
            if (!(chroma >= NeutralChroma) || !float.IsFinite(chroma)) continue;

            float degrees = Hue(r, g, b, high, chroma) * 60f;
            int band = 0;
            while (band + 1 < scores.Length && degrees >= BandDegrees[band + 1]) band++;
            float t = BandBlend(degrees, BandDegrees[band], BandDegrees[band + 1]);
            scores[band] += chroma * (1f - t);
            scores[(band + 1) % scores.Length] += chroma * t;
        }

        int best = 0;
        for (int i = 1; i < scores.Length; i++)
            if (scores[i] > scores[best]) best = i;
        return scores[best] > 0 ? (HslBand)best : null;
    }

    internal static void Apply(float[] data, FrameParams parameters, float rangeTop = 1f)
    {
        if (!parameters.HasHslAdjustments) return;
        var adjustments = BuildHueTable(parameters.Hsl);

        ParallelSweep.OverPixels(data.Length / 3, (from, to) =>
        {
            for (int i = from; i < to; i += 3)
            {
                float r = data[i], g = data[i + 1], b = data[i + 2];
                float low = MathF.Min(r, MathF.Min(g, b));
                float high = MathF.Max(r, MathF.Max(g, b));
                float chroma = high - low;
                if (!(chroma > 1e-6f) || !float.IsFinite(chroma)) continue;

                float hue = Hue(r, g, b, high, chroma);
                float degrees = MathF.Min(hue * 60f, 360f);
                int index = Math.Min((int)degrees, 359);
                float blend = degrees - index;
                var (h, s, l) = adjustments[index];
                var next = adjustments[index + 1];
                h += (next.H - h) * blend;
                s += (next.S - s) * blend;
                l += (next.L - l) * blend;
                if (h == 0f && s == 0f && l == 0f) continue;

                // Use the extended perceptual range on HDR. Keep room for negative carrier
                // components and for highlights that will be bounded later in the pipeline.
                float floor = MathF.Min(low, 0f);
                float span = MathF.Max(high, rangeTop) - floor;
                float lightness = ((high - floor) + (low - floor)) / (2f * span);
                float normalizedChroma = chroma / span;
                float saturation = Math.Clamp(normalizedChroma / MathF.Max(1f - MathF.Abs(2f * lightness - 1f), 1e-6f), 0f, 1f);
                // Fade the selected edit into near-neutral pixels where hue is unstable.
                float strength = Math.Clamp(chroma / NeutralChroma, 0f, 1f);
                strength *= strength * (3f - 2f * strength);
                hue += h * 0.5f * strength; // ±30 degrees at the slider limits
                if (hue < 0f) hue += 6f;
                if (hue >= 6f) hue -= 6f;
                saturation = Adjust(saturation, s * strength);
                lightness = Adjust(lightness, l * strength);

                float c = (1f - MathF.Abs(2f * lightness - 1f)) * saturation;
                float x = c * (1f - MathF.Abs(hue % 2f - 1f));
                var (rr, gg, bb) = (int)hue switch
                {
                    0 => (c, x, 0f), 1 => (x, c, 0f), 2 => (0f, c, x),
                    3 => (0f, x, c), 4 => (x, 0f, c), _ => (c, 0f, x),
                };
                float m = lightness - c * 0.5f;
                data[i] = (rr + m) * span + floor;
                data[i + 1] = (gg + m) * span + floor;
                data[i + 2] = (bb + m) * span + floor;
            }
        });
    }

    private static float Adjust(float value, float amount) =>
        Math.Clamp(value + (amount >= 0 ? 1f - value : value) * amount, 0f, 1f);

    private static float Hue(float r, float g, float b, float high, float chroma)
    {
        float hue = high == r ? (g - b) / chroma
            : high == g ? (b - r) / chroma + 2f : (r - g) / chroma + 4f;
        return hue < 0f ? hue + 6f : hue;
    }

    private static float BandBlend(float degrees, int first, int last)
    {
        float t = (degrees - first) / (last - first);
        return t * t * (3f - 2f * t);
    }

    internal static void WritePreviewTable(HslSettings settings, Span<float> output)
    {
        int offset = 0;
        foreach (var (hue, saturation, lightness) in BuildHueTable(settings))
        {
            output[offset++] = hue;
            output[offset++] = saturation;
            output[offset++] = lightness;
        }
    }

    private static (float H, float S, float L)[] BuildHueTable(HslSettings settings)
    {
        var table = new (float, float, float)[HueSampleCount];
        for (int band = 0; band < BandDegrees.Length - 1; band++)
        {
            HslAdjustment a = settings[(HslBand)band].Clamped();
            HslAdjustment b = settings[(HslBand)((band + 1) % 8)].Clamped();
            int first = BandDegrees[band], last = BandDegrees[band + 1];
            for (int degree = first; degree < last; degree++)
            {
                float t = BandBlend(degree, first, last);
                table[degree] = ((float)(a.Hue + (b.Hue - a.Hue) * t),
                    (float)(a.Saturation + (b.Saturation - a.Saturation) * t),
                    (float)(a.Lightness + (b.Lightness - a.Lightness) * t));
            }
        }
        table[^1] = table[0];
        return table;
    }
}

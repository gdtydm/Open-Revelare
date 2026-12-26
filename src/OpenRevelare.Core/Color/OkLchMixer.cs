using System.Numerics;

namespace OpenRevelare.Core;

/// <summary>
/// Perceptual eight-band mixer. Like Lightcraft's mixer stage, drive the
/// response by input OKLCh, fade lightness changes near grey and scale chroma
/// multiplicatively. Our bands and curves are authored for the existing
/// post-tone output stage, not fitted Camera Raw coefficients.
/// </summary>
internal sealed class OkLchMixer
{
    // OKLab hue angles. Unwrap magenta through red to keep 0° continuous.
    private static ReadOnlySpan<float> Centers => [25, 53, 100, 145, 195, 260, 305, 340, 385];
    private readonly ColorSpaceDef _space;
    private readonly OutputRender.SampleDecoder _decoder;
    private readonly Matrix4x4 _toLms, _fromLms;

    public OkLchMixer(ColorSpaceDef space)
    {
        _space = space;
        _decoder = new(space);
        // Ottosson's XYZ D65 -> LMS. Adapt once per output profile, including
        // non-D65 profiles, rather than interpreting their values as sRGB.
        double[,] xyzToLms =
        {
            { .819022438, .361906260, -.128873782 },
            { .032983654, .929286862, .036144667 },
            { .048177189, .264239532, .633547828 },
        };
        var xyz = ColorSpaces.Mul(ColorSpaces.Adaptation(space.White, ColorSpaces.Srgb.White), space.ToXyz());
        var m = ColorSpaces.Mul(xyzToLms, xyz);
        // System.Numerics uses row vectors.
        _toLms = new Matrix4x4(
            (float)m[0,0], (float)m[1,0], (float)m[2,0], 0,
            (float)m[0,1], (float)m[1,1], (float)m[2,1], 0,
            (float)m[0,2], (float)m[1,2], (float)m[2,2], 0,
            0, 0, 0, 1);
        if (!Matrix4x4.Invert(_toLms, out _fromLms)) throw new InvalidOperationException("Invalid mixer primaries.");
    }

    internal readonly record struct Node(Vector3 Rgb, float L, float A, float B, float Chroma,
        int Band, float Blend, float Strength);

    public Node Sample(Vector3 rgb)
    {
        if (rgb.X == rgb.Y && rgb.Y == rgb.Z) return default;
        var linear = new Vector3(_decoder.Decode(rgb.X), _decoder.Decode(rgb.Y), _decoder.Decode(rgb.Z));
        var lms = Vector3.TransformNormal(linear, _toLms);
        float l = MathF.Cbrt(lms.X), m = MathF.Cbrt(lms.Y), s = MathF.Cbrt(lms.Z);
        float light = .210454255f * l + .793617785f * m - .004072047f * s;
        float a = 1.977998495f * l - 2.428592205f * m + .450593710f * s;
        float b = .025904037f * l + .782771766f * m - .808675766f * s;
        float chroma = MathF.Sqrt(a * a + b * b);
        float hue = MathF.Atan2(b, a) * (180 / MathF.PI);
        if (hue < Centers[0]) hue += 360;
        int band = 0;
        while (band < 7 && hue >= Centers[band + 1]) band++;
        // A narrow plateau keeps the center of a band fully selected even
        // when the lattice straddles its nominal hue.
        float t = Math.Clamp((hue - Centers[band] - 3) / (Centers[band + 1] - Centers[band] - 6), 0, 1);
        // Dark grain has unstable hue even at high HSL saturation. Require
        // more absolute chroma there. Bright pastels need a lower threshold.
        float threshold = .085f - .06f * Smooth(Math.Clamp((light - .4f) / .55f, 0, 1));
        float strength = Smooth(Math.Clamp(chroma / threshold, 0, 1));
        // Leave a neutral core in dark tones. The margin includes one LUT
        // cell for interpolation so small channel differences stay untouched.
        float spread = MathF.Max(rgb.X, MathF.Max(rgb.Y, rgb.Z)) - MathF.Min(rgb.X, MathF.Min(rgb.Y, rgb.Z));
        float floor = .094f - .07f * Smooth(Math.Clamp((light - .35f) / .45f, 0, 1));
        strength *= Smooth(Math.Clamp((spread - floor) / .09f, 0, 1));
        return new(rgb, light, a, b, chroma, band, Smooth(t), strength);
    }

    private static float Smooth(float t) => t * t * (3 - 2 * t);

    public Vector3 Adjust(in Node node, Vector3 edit)
    {
        float light = node.L, a = node.A, b = node.B;
        if (edit.X != 0)
        {
            var (sin, cos) = MathF.SinCos(edit.X * node.Strength * (MathF.PI / 6));
            (a, b) = (cos * a - sin * b, sin * a + cos * b);
        }
        // Negative saturation can still fully neutralize a selected hue.
        // Positive saturation never creates color in an achromatic pixel.
        float factor = 1 + edit.Y * node.Strength;
        a *= factor;
        b *= factor;
        // Anchor black and white. At mid-grey +45 gives about +0.05 L
        // for a fully selected chromatic object; grain gets a fraction of it.
        float gain = edit.Z * (.6f + .4f * MathF.Abs(edit.Z));
        light += .60f * gain * node.Strength * light * (1 - light);
        var rgb = ToLinear(light, a, b);
        if (!InGamut(rgb))
        {
            // Find the gamut boundary on the OKLCh ray. Scaling chroma
            // preserves both hue and L, even for a saturated red near black.
            float lo = 0, hi = 1;
            rgb = new Vector3(light * light * light);
            for (int i = 0; i < 10; i++)
            {
                float mid = (lo + hi) * .5f;
                var trial = ToLinear(light, a * mid, b * mid);
                if (InGamut(trial)) { lo = mid; rgb = trial; }
                else hi = mid;
            }
        }
        return new Vector3(Encode(rgb.X), Encode(rgb.Y), Encode(rgb.Z));
    }

    private static bool InGamut(Vector3 rgb) =>
        rgb.X is >= 0 and <= 1 && rgb.Y is >= 0 and <= 1 && rgb.Z is >= 0 and <= 1;

    private Vector3 ToLinear(float light, float a, float b)
    {
        var lms = new Vector3(
            light + .396337778f * a + .215803757f * b,
            light - .105561346f * a - .063854173f * b,
            light - .089484178f * a - 1.291485548f * b);
        return Vector3.TransformNormal(lms * lms * lms, _fromLms);
    }

    private float Encode(float linear) => _space.Transfer switch
    {
        TransferFunction.SrgbPiecewise => Srgb.LinearToSrgb(linear),
        TransferFunction.Linear => Math.Clamp(linear, 0, 1),
        _ => MathF.Pow(Math.Clamp(linear, 0, 1), 1f / (float)_space.Gamma),
    };
}

using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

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
    // Sample the OKLCh operator in the actual encoded output space. Both CPU
    // and Metal interpolate these same RGB *deltas*, including the identity
    // diagonal. A 33³ lattice costs 421 KiB, independent of photo dimensions.
    private const int Steps = 32, Side = Steps + 1;
    private const int Count = Side * Side * Side;
    internal const int TableLength = Count * 3;

    // One immutable basis per active output and one most recent edit. Never
    // retain a lattice per photo, history entry or slider position.
    private sealed record Table(Basis Basis, HslSettings Settings, Vector3[] Delta, int Active);
    private static Table? _last;

    private static Table GetTable(HslSettings settings, ColorSpaceDef space)
    {
        var previous = Volatile.Read(ref _last);
        var basis = previous?.Basis.Space == space ? previous.Basis : new Basis(space);
        if (previous?.Basis == basis && previous.Settings == settings) return previous;

        var delta = new Vector3[Count];
        int active = 0;
        var controls = new Vector3[8];
        for (int i = 0; i < controls.Length; i++)
        {
            var edit = settings[(HslBand)i].Clamped();
            controls[i] = new Vector3((float)edit.Hue, (float)edit.Saturation, (float)edit.Lightness);
            if (controls[i] != Vector3.Zero) active |= 1 << i;
        }
        ParallelSweep.For(0, Side, z =>
        {
            int end = (z + 1) * Side * Side;
            for (int i = z * Side * Side; i < end; i++)
            {
                ref readonly var node = ref basis.Nodes[i];
                if (node.Strength == 0) continue;
                var edit = Vector3.Lerp(controls[node.Band], controls[(node.Band + 1) & 7], node.Blend);
                if (edit == Vector3.Zero) continue;
                delta[i] = basis.Transform.Adjust(node, edit) - node.Rgb;
            }
        });
        var result = new Table(basis, settings, delta, active);
        Volatile.Write(ref _last, result);
        return result;
    }

    internal static void WritePreviewTable(HslSettings settings, ColorSpaceDef space, Span<float> output) =>
        MemoryMarshal.Cast<Vector3, float>(GetTable(settings, space).Delta).CopyTo(output);

    private sealed class Basis
    {
        public readonly ColorSpaceDef Space;
        public readonly OkLchMixer Transform;
        public readonly OkLchMixer.Node[] Nodes = new OkLchMixer.Node[Count];
        public readonly byte[] Bands = new byte[Count];

        public Basis(ColorSpaceDef space)
        {
            Space = space;
            Transform = new(space);
            ParallelSweep.For(0, Side, z =>
            {
                for (int y = 0; y < Side; y++)
                for (int x = 0; x < Side; x++)
                {
                    int i = (z * Side + y) * Side + x;
                    var node = Transform.Sample(new Vector3(x, y, z) / Steps);
                    Nodes[i] = node;
                    if (node.Strength > 0)
                        Bands[i] = (byte)((1 << node.Band) | (1 << ((node.Band + 1) & 7)));
                }
            });
            // Union the eight corners per cell. A single band edit can then
            // skip interpolation entirely for unaffected parts of the image.
            for (int z = 0; z < Steps; z++)
            for (int y = 0; y < Steps; y++)
            for (int x = 0; x < Steps; x++)
            {
                int i = (z * Side + y) * Side + x, j = i + Side * Side;
                Bands[i] |= (byte)(Bands[i+1] | Bands[i+Side] | Bands[i+Side+1]
                                  | Bands[j] | Bands[j+1] | Bands[j+Side] | Bands[j+Side+1]);
            }
        }
    }

    /// <summary>Use exactly the mixer's perceptual bands on the pre-edit image.</summary>
    public static HslBand? PickBand(RenderedFrame positive, (double X, double Y, double W, double H) rect,
        ColorSpaceDef? output = null)
    {
        var image = positive.Pixels;
        bool extended = positive.Encoding.Range == OpenRevelare.ColorManagement.NumericRange.Extended;
        var transform = new OkLchMixer(extended ? ColorSpaces.Srgb : output ?? ColorSpaces.Srgb);
        int left = Math.Clamp((int)Math.Floor(rect.X * image.Width), 0, image.Width);
        int top = Math.Clamp((int)Math.Floor(rect.Y * image.Height), 0, image.Height);
        int right = Math.Clamp((int)Math.Ceiling((rect.X + rect.W) * image.Width), left, image.Width);
        int bottom = Math.Clamp((int)Math.Ceiling((rect.Y + rect.H) * image.Height), top, image.Height);
        int stepX = Math.Max(1, (right - left + 127) / 128);
        int stepY = Math.Max(1, (bottom - top + 127) / 128);
        Span<double> scores = stackalloc double[8];
        scores.Clear();
        for (int y = top + stepY / 2; y < bottom; y += stepY)
        for (int x = left + stepX / 2; x < right; x += stepX)
        {
            int i = (y * image.Width + x) * 3;
            var rgb = new Vector3(image.Data[i], image.Data[i + 1], image.Data[i + 2]);
            if (extended)
            {
                rgb = new Vector3(Srgb.LinearToSrgbExtended(rgb.X), Srgb.LinearToSrgbExtended(rgb.Y),
                    Srgb.LinearToSrgbExtended(rgb.Z));
                rgb = NormalizeExtended(rgb, out _);
            }
            var sample = transform.Sample(rgb);
            if (!(sample.Strength > .05f)) continue;
            float weight = sample.Strength * sample.Chroma;
            scores[sample.Band] += weight * (1f - sample.Blend);
            scores[(sample.Band + 1) & 7] += weight * sample.Blend;
        }
        int best = 0;
        for (int i = 1; i < scores.Length; i++)
            if (scores[i] > scores[best]) best = i;
        return scores[best] > 0 ? (HslBand)best : null;
    }

    // Keep diffuse white fixed across SDR and HDR. Only pixels beyond the
    // cube need a local scale; carry the original offset and headroom through.
    private static Vector3 NormalizeExtended(Vector3 rgb, out float span)
    {
        float floor = MathF.Min(0, MathF.Min(rgb.X, MathF.Min(rgb.Y, rgb.Z)));
        span = MathF.Max(1, MathF.Max(rgb.X, MathF.Max(rgb.Y, rgb.Z))) - floor;
        return (rgb - new Vector3(floor)) / span;
    }

    // CPU-only repeated SDR edits can use the existing edit cache budget
    // for the input plus one scalar per pixel instead of repeating Stage 2.
    public sealed class Prepared
    {
        private readonly ImageBuffer _input;
        private readonly float[] _support;
        private readonly ColorSpaceDef _space;
        public long ResidentBytes => (long)_support.Length * 16;

        public Prepared(RenderedFrame input, ColorSpaceDef space)
        {
            _input = input.Pixels;
            _space = space;
            int width = input.Pixels.Width, height = input.Pixels.Height;
            _support = new float[input.Pixels.PixelCount];
            ParallelSweep.For(0, height, y =>
            {
                var image = MemoryMarshal.Cast<float, Vector3>(input.Pixels.Data);
                var row = image.Slice(y * width, width);
                var above = y > 0 ? image.Slice((y - 1) * width, width) : default;
                var below = y + 1 < height ? image.Slice((y + 1) * width, width) : default;
                for (int x = 0; x < width; x++)
                    _support[y * width + x] = _support.Length == 1 ? 1 : Support(above, row, below, x);
            });
        }

        public RenderedFrame Render(FrameParams p)
        {
            var input = _input;
            var result = new ImageBuffer(input.Width, input.Height).InheritSourceFrom(input);
            if (!p.HasHslAdjustments)
            {
                input.Data.CopyTo(result.Data, 0);
                return Pipeline.DescribeRenderedPixels(result, p, ColorPipelineVersion.ManagedV2);
            }
            var table = GetTable(p.Hsl, _space);
            ParallelSweep.Over(input.PixelCount, (start, end) =>
            {
                var src = MemoryMarshal.Cast<float, Vector3>(input.Data);
                var dst = MemoryMarshal.Cast<float, Vector3>(result.Data);
                for (int i = start; i < end; i++)
                {
                    var rgb = src[i];
                    float support = _support[i];
                    dst[i] = support == 0 ? rgb : rgb + Lookup(table, rgb) * support;
                }
            });
            return Pipeline.DescribeRenderedPixels(result, p, ColorPipelineVersion.ManagedV2);
        }
    }

    internal static void Apply(float[] data, FrameParams parameters, float rangeTop = 1f, int width = 0)
    {
        if (!parameters.HasHslAdjustments || data.Length == 0) return;
        bool extended = rangeTop > 1;
        var table = GetTable(parameters.Hsl, extended ? ColorSpaces.Srgb : parameters.ResolvedOutputSpace);
        // Callers with independent swatches do not supply an image stride.
        if (width == 0 || data.Length == 3)
        {
            foreach (ref var pixel in MemoryMarshal.Cast<float, Vector3>(data))
                pixel += Delta(table, pixel, extended);
            return;
        }

        if (width < 1 || data.Length / 3 % width != 0) throw new ArgumentOutOfRangeException(nameof(width));
        int height = data.Length / 3 / width;
        // Snapshot only the rows shared by workers before anyone writes.
        // Within each strip two rolling rows suffice regardless of image size.
        int strips = ExportExecution.IsSequential ? 1 : Math.Min(Environment.ProcessorCount * 2, (height + 63) / 64);
        int rowLength = width * 3;
        var edges = ArrayPool<float>.Shared.Rent(2 * (strips - 1) * rowLength);
        try
        {
            for (int n = 1; n < strips; n++)
                Array.Copy(data, (n * height / strips - 1) * rowLength, edges, 2 * (n - 1) * rowLength, rowLength * 2);
            ParallelSweep.For(0, strips, n =>
            {
                int start = n * height / strips, end = (n + 1) * height / strips;
                var scratch = ArrayPool<Vector3>.Shared.Rent(width * 2);
                try
                {
                    var image = MemoryMarshal.Cast<float, Vector3>(data);
                    var halos = MemoryMarshal.Cast<float, Vector3>(edges);
                    Span<Vector3> above = scratch.AsSpan(0, width), row = scratch.AsSpan(width, width);
                    if (n > 0) halos.Slice(2 * (n - 1) * width, width).CopyTo(above);
                    else above.Clear();
                    for (int y = start; y < end; y++)
                    {
                        var target = image.Slice(y * width, width);
                        target.CopyTo(row);
                        var below = y + 1 < end ? image.Slice((y + 1) * width, width)
                            : n + 1 < strips ? halos.Slice((2 * n + 1) * width, width) : default;
                        for (int x = 0; x < width; x++)
                        {
                            var rgb = row[x];
                            var delta = Delta(table, rgb, extended);
                            if (delta == Vector3.Zero) continue;
                            target[x] = rgb + delta * Support(above, row, below, x);
                        }
                        var temp = above;
                        above = row;
                        row = temp;
                    }
                }
                finally { ArrayPool<Vector3>.Shared.Return(scratch); }
            });
        }
        finally { ArrayPool<float>.Shared.Return(edges); }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector3 Delta(Table table, Vector3 rgb, bool extended)
    {
        if (!extended) return Lookup(table, rgb);
        var scaled = NormalizeExtended(rgb, out float span);
        return Lookup(table, scaled) * span;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector3 Sum3(ReadOnlySpan<Vector3> row, int x) =>
        (x > 0 ? row[x - 1] : Vector3.Zero) + row[x] + (x + 1 < row.Length ? row[x + 1] : Vector3.Zero);

    // Project the neighbouring chroma onto the center's direction. Two
    // agreeing neighbors preserve even a one-pixel line. An isolated hue in
    // neutral grain gets no edit. Never blend neighbouring RGB into the image.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Support(ReadOnlySpan<Vector3> above, ReadOnlySpan<Vector3> row, ReadOnlySpan<Vector3> below, int x)
    {
        var rgb = row[x];
        var sum = (above.IsEmpty ? Vector3.Zero : Sum3(above, x)) + Sum3(row, x)
            + (below.IsEmpty ? Vector3.Zero : Sum3(below, x)) - rgb;
        float a = rgb.X - rgb.Y, b = rgb.Z - rgb.Y;
        float dot = a * (sum.X - sum.Y) + b * (sum.Z - sum.Y);
        return Math.Clamp((dot / MathF.Max(a * a + b * b, 1e-6f) - .75f) * .8f, 0, 1);
    }

    // Tetrahedral interpolation always includes the grey diagonal of a
    // neutral cell. Sort fractional coordinates to select its other two vertices.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector3 Lookup(Table lookup, Vector3 rgb)
    {
        var p = Vector3.Min(Vector3.Max(rgb, Vector3.Zero), Vector3.One).AsVector128() * Steps;
        var cell = Vector128.Max(Vector128<int>.Zero,
            Vector128.Min(Vector128.ConvertToInt32(p), Vector128.Create(Steps - 1)));
        int origin = cell.GetElement(0) + Side * (cell.GetElement(1) + Side * cell.GetElement(2));
        if ((lookup.Basis.Bands[origin] & lookup.Active) == 0) return Vector3.Zero;
        var table = lookup.Delta;
        var f = (p - Vector128.ConvertToSingle(cell)).AsVector3();
        float a = f.X, b = f.Y, c = f.Z;
        int u = 1, v = Side, w = Side * Side;
        if (a < b) { (a, b) = (b, a); (u, v) = (v, u); }
        if (b < c) { (b, c) = (c, b); (v, w) = (w, v); }
        if (a < b) { (a, b) = (b, a); (u, v) = (v, u); }
        const int diagonal = 1 + Side + Side * Side;
        return table[origin] * (1 - a) + table[origin + u] * (a - b)
             + table[origin + diagonal - w] * (b - c) + table[origin + diagonal] * c;
    }
}

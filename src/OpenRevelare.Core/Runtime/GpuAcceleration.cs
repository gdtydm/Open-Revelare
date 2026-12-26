using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace OpenRevelare.Core;

public enum GpuAccelerationMode { Auto, Off, On }
public sealed record GpuWorkloadMeasurement(string Workload, double CpuMs, double GpuMs, bool Profitable)
{
    public double ColdCpuMs { get; init; }
    public double ColdGpuMs { get; init; }
    public double? LastGpuMs { get; init; }
    public int ConsecutiveSlowRuns { get; init; }

    internal GpuWorkloadMeasurement Observe(double elapsed)
    {
        int slow = elapsed >= CpuMs * 0.9 ? ConsecutiveSlowRuns + 1 : 0;
        return this with { LastGpuMs = elapsed, ConsecutiveSlowRuns = slow, Profitable = Profitable && slow < 2 };
    }
}

/// <summary>
/// OS-native compute for shared image operations. Auto measures complete upload/compute/readback
/// against the CPU once per workload bucket, checks parity, and keeps only profitable routes.
/// An occupied device never makes a foreground caller wait behind an export.
/// </summary>
public static class GpuAcceleration
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, GpuWorkloadMeasurement> Decisions = new();
    private static GpuComputeSession? _session;
    private static volatile bool _unavailable;
    private static string? _failure;
    private static long _gpuRuns;
    private static long _resourceFallbacks;
    private static string? _lastResourceFallback;
    private static string? _previewFailure;
    private static string? _negativePreviewFailure;
    private static string? _hslPreviewFailure;
    private static string? _negativeHslPreviewFailure;
    private static int _releasePreview;
    private static volatile GpuAccelerationMode _mode = Environment.GetEnvironmentVariable("OPENREVELARE_GPU")?.ToLowerInvariant() switch
    {
        "off" => GpuAccelerationMode.Off,
        "on" => GpuAccelerationMode.On,
        _ => GpuAccelerationMode.Auto,
    };

    public static GpuAccelerationMode Mode
    {
        get => _mode;
        set
        {
            if (!Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(value));
            lock (Gate)
            {
                _mode = value;
                Decisions.Clear();
                if (value == GpuAccelerationMode.Off) { _session?.Dispose(); _session = null; }
            }
        }
    }

    /// <summary>Reading diagnostics does not initialize the GPU or compile shaders.</summary>
    public static string Diagnostics => $"{Mode}; backend={Backend}; runs={Interlocked.Read(ref _gpuRuns)}; " +
        $"resourceFallbacks={Interlocked.Read(ref _resourceFallbacks)}; lastResourceFallback={_lastResourceFallback ?? "none"}; " +
        (_failure ?? (_session is null ? "not initialized" : "ready")) +
        (_previewFailure is null ? "" : $"; preview={_previewFailure}") +
        (_negativePreviewFailure is null ? "" : $"; negativePreview={_negativePreviewFailure}") +
        (_hslPreviewFailure is null ? "" : $"; hslPreview={_hslPreviewFailure}") +
        (_negativeHslPreviewFailure is null ? "" : $"; negativeHslPreview={_negativeHslPreviewFailure}") +
        $"; HEIC={HeicIO.EncoderDiagnostics}";
    private static string Backend => OperatingSystem.IsWindows() ? "DirectCompute" : OperatingSystem.IsMacOS() ? "Metal" : "CPU";

    public static void ReleaseResources()
    {
        lock (Gate) { _session?.Dispose(); _session = null; }
    }

    public static GpuWorkloadMeasurement[] Measurements()
    {
        lock (Gate) return Decisions.Values.ToArray();
    }

    /// <summary>Retire the resident preview on the compute lane without blocking a frame switch.</summary>
    public static void ReleasePreview()
    {
        if (!OperatingSystem.IsMacOS()) return;
        Interlocked.Exchange(ref _releasePreview, 1);
        if (!Monitor.TryEnter(Gate)) return;
        try { ReleasePreviewOnLane(); }
        finally { Monitor.Exit(Gate); }
    }

    private static void ReleasePreviewOnLane()
    {
        if (Interlocked.Exchange(ref _releasePreview, 0) != 0 && _session is { } session)
            session.ReleasePreview();
    }

    private enum PreviewPath { None, Grade, Negative, HslGrade, HslNegative }
    private const string HslKeySuffix = ":hsl";

    private static PreviewPath PreviewPathFor(bool negative, bool hsl) => negative
        ? (hsl ? PreviewPath.HslNegative : PreviewPath.Negative)
        : (hsl ? PreviewPath.HslGrade : PreviewPath.Grade);

    private static string PreviewKey(ImageBuffer source, int width, int height, bool reuseInput, bool negative, bool hsl) =>
        $"{(negative ? "metal-negative-preview" : "metal-preview")}:{(reuseInput ? "resident" : "upload")}:{Bucket(source.PixelCount)}:{Bucket((long)width * height)}" +
        (hsl ? HslKeySuffix : "");

    internal static bool CanGradePreview(ImageBuffer source, int width, int height, bool reuseInput, MetalPreviewGrid? grid = null, bool hsl = false)
    {
        var mode = Mode;
        if (!OperatingSystem.IsMacOS() || mode == GpuAccelerationMode.Off || _unavailable
            || ExportExecution.UsesBoundedBuffers || !SupportedDimensions(source) || source.PixelCount > 100_000_000
            || width >= (grid?.Width ?? source.Width) || height >= (grid?.Height ?? source.Height) || width <= 0 || height <= 0
            || (mode == GpuAccelerationMode.Auto && source.PixelCount < 4_000_000)) return false;
        if (!Monitor.TryEnter(Gate)) return false;
        try
        {
            string? failure = PreviewPathFor(grid is not null, hsl) switch
            {
                PreviewPath.HslNegative => _negativeHslPreviewFailure,
                PreviewPath.HslGrade => _hslPreviewFailure,
                PreviewPath.Negative => _negativePreviewFailure,
                _ => _previewFailure,
            };
            return failure is null && (mode != GpuAccelerationMode.Auto
                || !Decisions.TryGetValue(PreviewKey(source, width, height, reuseInput, grid is not null, hsl), out var decision)
                || decision.Profitable);
        }
        finally { Monitor.Exit(Gate); }
    }

    internal static bool TryNegativePreview(ImageBuffer source, bool[]? fill, int width, int height, MetalPreviewGrid grid,
        float[] curves, MetalPreviewGrade grade, float[] tables, float[] negativeGrade, Func<float[]> cpu, out float[] result)
    {
        result = null!;
        if (!CanGradePreview(source, width, height, reuseInput: true, grid, hsl: grade.HasHsl)) return false;
        return TryRun(PreviewKey(source, width, height, reuseInput: true, negative: true, hsl: grade.HasHsl), source.PixelCount,
            () => _session!.GradePreview(source, fill, width, height, true, curves, grade, tables, negativeGrade, grid),
            cpu, out result, exact: true, previewPath: PreviewPathFor(negative: true, grade.HasHsl), warmPreviewInput: true);
    }

    internal static bool TryGradePreview(ImageBuffer source, bool[]? fill, int width, int height, bool reuseInput,
        float[] curves, MetalPreviewGrade grade, Func<float[]> cpu, out float[] result)
    {
        result = null!;
        if (!CanGradePreview(source, width, height, reuseInput, hsl: grade.HasHsl)) return false;
        return TryRun(PreviewKey(source, width, height, reuseInput, negative: false, hsl: grade.HasHsl), source.PixelCount,
            () => _session!.GradePreview(source, fill, width, height, reuseInput, curves, grade),
            cpu, out result, exact: true, previewPath: PreviewPathFor(negative: false, grade.HasHsl), warmPreviewInput: reuseInput);
    }

    internal static bool TryResize(ImageBuffer source, int width, int height, Func<float[]> cpu, out float[] result)
    {
        result = null!;
        if ((long)width * height > 100_000_000 || !SupportedDimensions(source)
            || width > 1_048_560 || height > 1_048_560) return false;
        return TryRun($"resize:{Bucket(source.PixelCount)}:{Bucket((long)width * height)}", source.PixelCount,
            () => _session!.Resize(source, width, height), cpu, out result);
    }

    internal static bool TrySharpen(ImageBuffer source, float[] kernel, float amount, float threshold, float limit,
        Func<float[]> cpu, out float[] result)
    {
        result = null!;
        if (!SupportedDimensions(source)) return false;
        return TryRun($"sharpen:{Bucket(source.PixelCount)}:{kernel.Length}", source.PixelCount,
            () => _session!.Sharpen(source, kernel, amount, threshold, limit), cpu, out result);
    }

    private static bool SupportedDimensions(ImageBuffer source) => source.Width <= 1_048_560 && source.Height <= 1_048_560;

    internal static bool TryResizeSharpen(ImageBuffer source, int width, int height, float[] kernel, float amount,
        float threshold, float limit, Func<float[]> cpu, out float[] result)
    {
        result = null!;
        if (!SupportedDimensions(source) || width > 1_048_560 || height > 1_048_560
            || (long)width * height > 100_000_000) return false;
        return TryRun($"delivery:{Bucket(source.PixelCount)}:{Bucket((long)width*height)}:{kernel.Length}", source.PixelCount,
            () => _session!.ResizeSharpen(source, width, height, kernel, amount, threshold, limit), cpu, out result, minimumPixels: 1_000_000);
    }

    internal static bool TryCubeLut(float[] source, CubeLut lut, float[] parameters, Func<float[]> cpu, out float[] result)
    {
        result = null!;
        if (Mode == GpuAccelerationMode.Off || _unavailable
            || (Mode == GpuAccelerationMode.Auto && source.Length / 3 < 500_000)) return false;
        // CPU cube addressing rejects NaN coordinates. Keep that path's validation
        // rather than let an undefined float-to-int conversion address GPU memory.
        if (source.AsSpan().Contains(float.NaN)) return false;
        return TryRun($"cube-lut:{Bucket(source.Length / 3)}:{lut.ContentIdentity}", source.Length / 3,
            () => _session!.CubeLut(source, lut.Table, lut.Size, parameters), cpu, out result, minimumPixels: 500_000, exact: true);
    }

    private static int Bucket(long size) => System.Numerics.BitOperations.Log2((ulong)Math.Max(1, size));

    private static bool TryRun(string key, long pixels, Func<float[]> gpu, Func<float[]> cpu, out float[] result,
        long minimumPixels = 4_000_000, bool exact = false, PreviewPath previewPath = PreviewPath.None, bool warmPreviewInput = false)
    {
        result = null!;
        bool preview = previewPath != PreviewPath.None;
        bool hslPreview = previewPath is PreviewPath.HslGrade or PreviewPath.HslNegative;
        bool useEncodedTolerance = previewPath is PreviewPath.Negative or PreviewPath.HslGrade or PreviewPath.HslNegative;
        var mode = Mode;
        if (ExportExecution.UsesBoundedBuffers || mode == GpuAccelerationMode.Off || _unavailable
            || (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS())
            || (mode == GpuAccelerationMode.Auto && pixels < minimumPixels)) return false;
        // Bound peak device allocations; very large scans retain the existing CPU route.
        if (pixels > 100_000_000 || !Monitor.TryEnter(Gate)) return false;
        try
        {
            mode = Mode;
            if (_unavailable || mode == GpuAccelerationMode.Off) return false;
            bool calibrated = Decisions.TryGetValue(key, out var decision);
            if (mode == GpuAccelerationMode.Auto && calibrated && !decision!.Profitable) return false;
            GpuWorkloadMeasurement? baseline = null;
            if (!calibrated && hslPreview) Decisions.TryGetValue(key[..^HslKeySuffix.Length], out baseline);

            // A cold negative preview has a CPU-only reference that reads the same immutable
            // input as Metal. Overlap it with device setup and the first upload. Never queue
            // work for a calibrated edit or an HSL extension of an existing calibration.
            bool overlap = !calibrated && baseline is null && Environment.ProcessorCount >= 4
                && previewPath is PreviewPath.Negative or PreviewPath.HslNegative;
            var pending = overlap ? Task.Run(() => Measure(cpu)) : null;
            (float[] Pixels, double Ms)? coldReference = null;
            float[] accelerated;
            double gpuMs;
            try
            {
                _session ??= new GpuComputeSession();
                ReleasePreviewOnLane();
                if (preview && _session.CheckHslPreview() is { } hslFailure && hslPreview)
                {
                    Reject(hslFailure, previewPath);
                    return false;
                }
                (accelerated, gpuMs) = Measure(gpu);
            }
            finally
            {
                // Join even on device failure before the caller may retire source buffers.
                if (pending is not null) coldReference = pending.GetAwaiter().GetResult();
            }

            // A validated HSL kernel can extend a calibrated preview route. Its
            // non-HSL CPU time is a conservative budget, since the CPU would also
            // have to run HSL. Otherwise calibrate the entire render as usual.
            if (baseline is not null && gpuMs < baseline.CpuMs * 0.9)
            {
                Decisions[key] = new(key, baseline.CpuMs, gpuMs, true) { ColdCpuMs = baseline.ColdCpuMs, ColdGpuMs = gpuMs };
                result = accelerated;
                Interlocked.Increment(ref _gpuRuns);
                return true;
            }
            if (!calibrated)
            {
                var (reference, cpuMs) = coldReference ?? Measure(cpu);
                if (!MatchesReference(reference, accelerated, exact, useEncodedTolerance))
                {
                    Reject(useEncodedTolerance ? DescribePreviewMismatch(reference, accelerated)
                        : "GPU output failed CPU parity check", previewPath);
                    result = reference;
                    return true;
                }
                double coldGpuMs = gpuMs, coldCpuMs = cpuMs;
                // An interactive request only needs one CPU reference. A second Metal dispatch
                // measures resident use after the initial upload. Batch calibration warms both.
                if (!preview)
                    (reference, cpuMs) = Measure(cpu);
                if (!preview || warmPreviewInput)
                {
                    (accelerated, gpuMs) = Measure(gpu);
                    if (!MatchesReference(reference, accelerated, exact, useEncodedTolerance))
                    {
                        Reject(useEncodedTolerance ? DescribePreviewMismatch(reference, accelerated)
                            : "GPU output failed warmed CPU parity check", previewPath);
                        result = reference;
                        return true;
                    }
                }
                bool profitable = gpuMs < cpuMs * 0.9;
                Decisions[key] = new(key, cpuMs, gpuMs, profitable) { ColdCpuMs = coldCpuMs, ColdGpuMs = coldGpuMs };
                if (mode == GpuAccelerationMode.Auto && !profitable)
                {
                    result = reference;
                    return true;
                }
            }
            else if (mode == GpuAccelerationMode.Auto)
            {
                // Allocation/driver pressure can change after calibration. Stop
                // using a route after two consecutive unprofitable invocations.
                Decisions[key] = decision!.Observe(gpuMs);
            }
            result = accelerated;
            Interlocked.Increment(ref _gpuRuns);
            return true;
        }
        catch (Exception ex) when (ex is GpuResourceUnavailableException or OutOfMemoryException)
        {
            // Oversized workloads and transient allocation pressure must not poison
            // future small operations or cache an unprofitable calibration decision.
            _lastResourceFallback = ex.Message;
            Interlocked.Increment(ref _resourceFallbacks);
            // Native resource rejection has already released its buffers; keep
            // compiled pipelines for later work. Managed allocation failure may
            // happen before entering native code, so release retained resources.
            if (ex is OutOfMemoryException)
            {
                _session?.Dispose();
                _session = null;
            }
            return false;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException
            or InvalidOperationException)
        {
            Reject(ex.Message, previewPath);
            return false;
        }
        finally
        {
            ReleasePreviewOnLane();
            Monitor.Exit(Gate);
        }
    }

    private static (float[] Pixels, double Ms) Measure(Func<float[]> render)
    {
        long start = Stopwatch.GetTimestamp();
        var pixels = render();
        return (pixels, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    }

    private static void Reject(string reason, PreviewPath path)
    {
        switch (path)
        {
            case PreviewPath.HslNegative: _negativeHslPreviewFailure = reason; break;
            case PreviewPath.HslGrade: _hslPreviewFailure = reason; break;
            case PreviewPath.Negative: _negativePreviewFailure = reason; break;
            case PreviewPath.Grade: _previewFailure = reason; break;
            default: Disable(reason); return;
        }
        _session?.ReleasePreview();
    }

    private static string DescribePreviewMismatch(float[] reference, float[] actual)
    {
        int different = 0;
        float max = 0f;
        for (int i = 0; i < reference.Length; i++)
        {
            if (reference[i].Equals(actual[i])) continue;
            different++;
            max = Math.Max(max, Math.Abs(reference[i] - actual[i]));
        }
        return $"GPU output failed CPU parity check ({different}/{reference.Length} samples, max {max * 65535:F3} levels)";
    }

    private static bool MatchesReference(float[] reference, float[] actual, bool exact, bool useEncodedTolerance)
    {
        if (!useEncodedTolerance) return exact ? reference.AsSpan().SequenceEqual(actual) : Equivalent(reference, actual);
        return PreviewColorMatches(reference, actual);
    }

    internal static bool PreviewColorMatches(float[] reference, float[] actual)
    {
        if (reference.Length != actual.Length) return false;

        // A few samples can round differently when the GPU evaluates the gamut and
        // luma operations. Limit the encoded difference to the largest step of
        // the shared 16-bit linear-to-sRGB table (the step nearest black).
        float tolerance = Srgb.ForwardLut[1] - Srgb.ForwardLut[0] + 1e-7f;
        for (int i = 0; i < reference.Length; i++)
        {
            if (reference[i].Equals(actual[i])) continue;
            if (!(MathF.Abs(reference[i] - actual[i]) <= tolerance)) return false;
        }
        return true;
    }

    private static void Disable(string reason)
    {
        _failure = reason;
        _unavailable = true;
        _session?.Dispose();
        _session = null;
    }

    internal static bool Equivalent(float[] reference, float[] actual)
    {
        if (reference.Length != actual.Length) return false;
        for (int i = 0; i < reference.Length; i++)
        {
            float a = reference[i], b = actual[i];
            if (a.Equals(b)) continue;
            if (!float.IsFinite(a) || !float.IsFinite(b) || MathF.Abs(a - b) > 1e-6f + MathF.Abs(a) * 2e-6f)
                return false;
        }
        return true;
    }
}

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct MetalPreviewGrade(int Flags, float LumaR, float LumaG, float LumaB, float Saturation)
{
    public const int HslFlag = 1024;
    public bool HasHsl => (Flags & HslFlag) != 0;
}

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct MetalPreviewGrid(int Width, int Height, int Origin, int StepX, int StepY);

internal sealed class GpuResourceUnavailableException(string message) : Exception(message);

/// <summary>Calls are serialized by the scheduler. SafeHandle owns the device and cached pipelines.</summary>
internal sealed class GpuComputeSession : SafeHandleZeroOrMinusOneIsInvalid
{
    internal GpuComputeSession() : base(ownsHandle: true)
    {
        var error = new StringBuilder(4096);
        SetHandle(Native.or_gpu_create(error, error.Capacity));
        if (IsInvalid) throw new InvalidOperationException(error.ToString());
    }

    protected override bool ReleaseHandle() { Native.or_gpu_destroy(handle); return true; }

    private static readonly Lazy<float[]> PreviewTransfers = new(() => [.. Srgb.InverseLut, .. Srgb.ForwardLut]);
    private static readonly float[] EmptyNegativeGrade = new float[13];
    private WeakReference<float[]>? _previewPixels;
    private bool[]? _previewMask;
    private ulong _previewId;
    private bool _hslChecked;
    private string? _hslCheckFailure;

    internal string? CheckHslPreview()
    {
        if (_hslChecked) return _hslCheckFailure;
        // Use the preview's actual kernel and resize on a small color lattice.
        // This verifies the added HSL stage once before the current photo is uploaded.
        const int sw = 48, sh = 36, dw = 24, dh = 18;
        float[] codes = [0f, .001f, .015f, .02499f, .0251f, .08f, .193f, .37f, .57f, .821f, .99f, 1f];
        var source = new ImageBuffer(sw, sh);
        int levels = codes.Length;
        for (int i = 0; i < source.PixelCount; i++)
        {
            source.Data[3 * i] = codes[i / (levels * levels)];
            source.Data[3 * i + 1] = codes[i / levels % levels];
            source.Data[3 * i + 2] = codes[i % levels];
        }

        var parameters = new FrameParams();
        foreach (HslBand band in Enum.GetValues<HslBand>())
        {
            double sign = ((int)band & 1) == 0 ? -1.0 : 1.0;
            parameters.Hsl = parameters.Hsl.With(band, new(sign * .91, -sign * .75, sign * .83));
        }
        const int curveLength = Stage2CurveLut.Size * 4;
        var tables = new float[curveLength + HslMixer.TableLength];
        HslMixer.WritePreviewTable(parameters.Hsl, parameters.ResolvedOutputSpace, tables.AsSpan(curveLength));
        var graded = new ImageBuffer(sw, sh, (float[])source.Data.Clone());
        HslMixer.Apply(graded.Data, parameters, width: sw);
        Srgb.ApplyInverseInPlace(graded.Data);
        float[] reference = Resample.ResizeOnCpu(graded, dw, dh);
        Srgb.ApplyForwardInPlace(reference);

        try
        {
            var grade = new MetalPreviewGrade(MetalPreviewGrade.HslFlag, 0f, 0f, 0f, 1f);
            float[] actual = GradePreview(source, null, dw, dh, false, tables, grade);
            if (!GpuAcceleration.PreviewColorMatches(reference, actual))
                _hslCheckFailure = "HSL kernel failed CPU parity check";
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or InvalidOperationException)
        {
            _hslCheckFailure = ex.Message;
        }
        _hslChecked = true;
        return _hslCheckFailure;
    }

    // The resampling footprint only depends on the source grid and output
    // dimensions. Keep one pair on this serialized session during a drag.
    private sealed record PreviewTaps(int Sw, int Sh, int Dw, int Dh,
        int[] Xm, float[] Xw, int[] Ym, float[] Yw);
    private PreviewTaps? _previewTaps;

    // The optional resident mixer input depends on every upstream value,
    // including crop/rotation, the exact curves, matrix and density tables.
    // Never key a cached color transform by a hash alone.
    private sealed record MixerInput(ulong Source, MetalPreviewGrid Grid, MetalPreviewGrade Grade,
        float[] Curves, float[]? NegativeTables, float[]? NegativeGrade);
    private MixerInput? _mixerInput;
    private ulong _mixerId;

    private ulong MixerId(MetalPreviewGrid grid, MetalPreviewGrade grade, float[] curves,
        float[]? negativeTables, float[]? negativeGrade)
    {
        long bytes = 16L * grid.Width * grid.Height;
        if (bytes > (512L << 20) || !PhysicalMemory.TryGetAvailableBytes(out long free)
            || free < (2L << 30) + 2 * bytes)
        {
            _mixerInput = null;
            return 0;
        }
        var prefix = curves.AsSpan(0, Stage2CurveLut.Size * 4);
        if (_mixerInput is not { } last || last.Source != _previewId || grid != last.Grid || grade != last.Grade
            || !prefix.SequenceEqual(last.Curves) || !negativeTables.AsSpan().SequenceEqual(last.NegativeTables)
            || !negativeGrade.AsSpan().SequenceEqual(last.NegativeGrade))
        {
            _mixerInput = new(_previewId, grid, grade, prefix.ToArray(), negativeTables, negativeGrade);
            _mixerId++;
        }
        return _mixerId;
    }

    internal void ReleasePreview()
    {
        _mixerInput = null;
        _previewTaps = null;
        _previewPixels = null;
        _previewMask = null;
        if (!OperatingSystem.IsMacOS()) return;
        try { Native.or_gpu_release_preview(this); }
        catch (EntryPointNotFoundException) { } // Older compute library; its other operations remain available.
    }

    internal unsafe float[] GradePreview(ImageBuffer source, bool[]? fill, int width, int height, bool reuseInput,
        float[] curves, MetalPreviewGrade grade, float[]? negativeTables = null, float[]? negativeGrade = null,
        MetalPreviewGrid? grid = null)
    {
        int sw = grid?.Width ?? source.Width, sh = grid?.Height ?? source.Height;
        if (_previewTaps is not { } taps || (taps.Sw, taps.Sh, taps.Dw, taps.Dh) != (sw, sh, width, height))
        {
            var x = PackTaps(Resample.AxisTaps(sw, width));
            var y = PackTaps(Resample.AxisTaps(sh, height));
            _previewTaps = taps = new(sw, sh, width, height, x.Metadata, x.Weights, y.Metadata, y.Weights);
        }
        var (_, _, _, _, xm, xw, ym, yw) = taps;
        var result = new float[checked(width * height * 3)];
        if (!reuseInput || _previewPixels is null || !_previewPixels.TryGetTarget(out var pixels)
            || !ReferenceEquals(pixels, source.Data) || !ReferenceEquals(fill, _previewMask))
        {
            _previewId++;
            _previewPixels = reuseInput ? new(source.Data) : null;
            _previewMask = reuseInput ? fill : null;
        }

        var error = new StringBuilder(4096);
        fixed (bool* mask = fill)
        {
            int status;
            if (grade.HasHsl)
            {
                var hslGrid = grid ?? new MetalPreviewGrid(source.Width, source.Height, 0, 1, source.Width);
                ulong mixerId = reuseInput ? MixerId(hslGrid, grade, curves, negativeTables, negativeGrade) : 0;
                status = Native.or_gpu_mixer_preview(this, source.Data, (IntPtr)mask, _previewId, source.Width, source.Height,
                    result, width, height, xm, xw, xw.Length, ym, yw, yw.Length, PreviewTransfers.Value, curves,
                    curves.Length, mixerId, in grade, negativeTables, negativeTables?.Length ?? 0, negativeGrade ?? EmptyNegativeGrade, in hslGrid,
                    error, error.Capacity);
            }
            else status = grid is { } negativeGrid
                ? Native.or_gpu_negative_preview(this, source.Data, (IntPtr)mask, _previewId, source.Width, source.Height,
                    result, width, height, xm, xw, xw.Length, ym, yw, yw.Length, PreviewTransfers.Value, curves,
                    in grade, negativeTables!, negativeTables!.Length, negativeGrade!, in negativeGrid, error, error.Capacity)
                : Native.or_gpu_grade_preview(this, source.Data, (IntPtr)mask, _previewId, source.Width, source.Height,
                    result, width, height, xm, xw, xw.Length, ym, yw, yw.Length, PreviewTransfers.Value, curves,
                    in grade, error, error.Capacity);
            CheckStatus(status, error);
        }
        return result;
    }

    internal float[] CubeLut(float[] source, float[] lut, int edge, float[] parameters)
    {
        var result = new float[source.Length];
        var error = new StringBuilder(4096);
        int status = Native.or_gpu_cube_lut(this, source, result, source.Length / 3, lut, edge, parameters, error, error.Capacity);
        if (status != 2) { CheckStatus(status, error); return result; }
        // Pointwise operation: chunks need no overlap and preserve output ordering.
        int pixels = Math.Min(262144, source.Length / 3);
        for (int offset = 0; offset < source.Length;)
        {
            int count = Math.Min(pixels, (source.Length - offset) / 3);
            var input = new float[count * 3];
            var output = new float[input.Length];
            Array.Copy(source, offset, input, 0, input.Length);
            status = Native.or_gpu_cube_lut(this, input, output, count, lut, edge, parameters, error, error.Capacity);
            if (status == 2 && count > 1) { pixels = Math.Max(1, count / 2); continue; }
            CheckStatus(status, error);
            output.CopyTo(result, offset);
            offset += output.Length;
        }
        return result;
    }

    internal float[] Resize(ImageBuffer source, int width, int height)
    {
        var (xm, xw) = PackTaps(Resample.AxisTaps(source.Width, width));
        var (ym, yw) = PackTaps(Resample.AxisTaps(source.Height, height));
        var result = new float[checked(width * height * 3)];
        var error = new StringBuilder(4096);
        int status = Native.or_gpu_resize(this, source.Data, source.Width, source.Height, result, width, height,
            xm, xw, xw.Length, ym, yw, yw.Length, error, error.Capacity);
        CheckStatus(status, error);
        return result;
    }

    internal float[] ResizeSharpen(ImageBuffer source, int width, int height, float[] kernel, float amount, float threshold, float limit)
    {
        var (xm, xw) = PackTaps(Resample.AxisTaps(source.Width, width));
        var (ym, yw) = PackTaps(Resample.AxisTaps(source.Height, height));
        var result = new float[checked(width * height * 3)];
        var error = new StringBuilder(4096);
        CheckStatus(Native.or_gpu_resize_sharpen(this, source.Data, source.Width, source.Height, result, width, height,
            xm, xw, xw.Length, ym, yw, yw.Length, kernel, kernel.Length, amount, threshold, limit, error, error.Capacity), error);
        return result;
    }

    internal float[] Sharpen(ImageBuffer source, float[] kernel, float amount, float threshold, float limit)
    {
        var result = new float[source.Data.Length];
        var error = new StringBuilder(4096);
        int status = Native.or_gpu_sharpen(this, source.Data, result, source.Width, source.Height,
            kernel, kernel.Length, amount, threshold, limit, error, error.Capacity);
        if (status == 2 && source.Height > 1)
        {
            SharpenTiles(source, kernel, amount, threshold, limit, result, Math.Min(256, source.Height / 2));
            return result;
        }
        CheckStatus(status, error);
        return result;
    }

    // Each strip includes the vertical blur's halo. Only its interior is published,
    // so clamping happens at the image boundary, never at a strip seam.
    internal void SharpenTiles(ImageBuffer source, float[] kernel, float amount, float threshold, float limit,
        float[] result, int rows)
    {
        if (rows < 1) throw new ArgumentOutOfRangeException(nameof(rows));
        if (result.Length != source.Data.Length) throw new ArgumentException("Destination size mismatch", nameof(result));
        int radius = kernel.Length / 2;
        int stride = checked(source.Width * 3);
        var error = new StringBuilder(4096);
        for (int y = 0; y < source.Height;)
        {
            int count = Math.Min(rows, source.Height - y);
            int top = Math.Max(0, y - radius);
            int bottom = (int)Math.Min(source.Height, (long)y + count + radius);
            var input = new float[checked((bottom - top) * stride)];
            Array.Copy(source.Data, top * stride, input, 0, input.Length);
            var output = new float[input.Length];
            int status = Native.or_gpu_sharpen(this, input, output, source.Width, bottom - top,
                kernel, kernel.Length, amount, threshold, limit, error, error.Capacity);
            if (status == 2 && count > 1)
            {
                rows = Math.Max(1, count / 2);
                continue;
            }
            CheckStatus(status, error);
            Array.Copy(output, (y - top) * stride, result, y * stride, count * stride);
            y += count;
        }
    }

    private static void CheckStatus(int status, StringBuilder error)
    {
        if (status == 2) throw new GpuResourceUnavailableException(error.ToString());
        if (status != 0) throw new InvalidOperationException(error.ToString());
    }

    private static (int[] Metadata, float[] Weights) PackTaps((int Start, float[] Weights)[] taps)
    {
        var metadata = new int[checked(taps.Length * 3)];
        var weights = new float[taps.Sum(t => t.Weights.Length)];
        int offset = 0;
        for (int i = 0; i < taps.Length; i++)
        {
            metadata[i * 3] = taps[i].Start;
            metadata[i * 3 + 1] = offset;
            metadata[i * 3 + 2] = taps[i].Weights.Length;
            taps[i].Weights.CopyTo(weights, offset);
            offset += taps[i].Weights.Length;
        }
        return (metadata, weights);
    }

    private static class Native
    {
        private const string Library = "OpenRevelare.Compute.Native";
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void or_gpu_release_preview(GpuComputeSession session);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int or_gpu_grade_preview(GpuComputeSession session, float[] input, IntPtr fill,
            ulong sourceId, int sw, int sh, [Out] float[] output, int dw, int dh,
            int[] xm, float[] xw, int xcount, int[] ym, float[] yw, int ycount, float[] transfers,
            float[] curves, in MetalPreviewGrade grade, [Out] StringBuilder error, int size);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int or_gpu_negative_preview(GpuComputeSession session, float[] input, IntPtr fill,
            ulong sourceId, int sw, int sh, [Out] float[] output, int dw, int dh,
            int[] xm, float[] xw, int xcount, int[] ym, float[] yw, int ycount, float[] transfers,
            float[] curves, in MetalPreviewGrade grade, float[] tables, int tableCount, float[] negativeGrade, in MetalPreviewGrid grid,
            [Out] StringBuilder error, int size);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int or_gpu_mixer_preview(GpuComputeSession session, float[] input, IntPtr fill,
            ulong sourceId, int sw, int sh, [Out] float[] output, int dw, int dh,
            int[] xm, float[] xw, int xcount, int[] ym, float[] yw, int ycount, float[] transfers,
            float[] curves, int curveCount, ulong mixerId, in MetalPreviewGrade grade, float[]? tables, int tableCount, float[] negativeGrade, in MetalPreviewGrid grid,
            [Out] StringBuilder error, int size);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int or_gpu_resize_sharpen(GpuComputeSession session, float[] input, int sw, int sh,
            [Out] float[] output, int dw, int dh, int[] xm, float[] xw, int xcount, int[] ym, float[] yw, int ycount,
            float[] kernel, int count, float amount, float threshold, float limit, [Out] StringBuilder error, int size);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int or_gpu_cube_lut(GpuComputeSession session, float[] input, [Out] float[] output,
            int pixels, float[] lut, int edge, float[] parameters, [Out] StringBuilder error, int size);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr or_gpu_create([Out] StringBuilder error, int size);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void or_gpu_destroy(IntPtr session);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int or_gpu_resize(GpuComputeSession session, float[] input, int sw, int sh,
            [Out] float[] output, int dw, int dh, int[] xm, float[] xw, int xcount,
            int[] ym, float[] yw, int ycount, [Out] StringBuilder error, int size);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int or_gpu_sharpen(GpuComputeSession session, float[] input, [Out] float[] output,
            int width, int height, float[] kernel, int count, float amount, float threshold, float limit,
            [Out] StringBuilder error, int size);
    }
}

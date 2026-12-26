namespace OpenRevelare.Core;

/// <summary>
/// Owned, unexposed Stage-1 pixels after source corrections, inversion and geometry, plus the
/// matching layout-fill mask. Finishing always copies the pixels, so repeated creative edits
/// cannot mutate the preparation. Rebuild after any source, calibration or geometry change.
/// </summary>
public sealed class PreparedFilmFrame
{
    internal ImageBuffer Pixels { get; }
    internal bool[]? Fill { get; }
    public long ResidentBytes => (long)Pixels.Data.Length * sizeof(float) + (Fill?.LongLength ?? 0);

    internal PreparedFilmFrame(ImageBuffer pixels, bool[]? fill)
    {
        Pixels = pixels;
        Fill = fill;
    }
}

/// <summary>Full-resolution source corrections and sprocket mask shared by negative endpoint edits.</summary>
public sealed class PreparedNegativeFrame
{
    internal ImageBuffer Pixels { get; }
    internal bool[]? SprocketMask { get; }
    public long ResidentBytes { get; }
    private bool? _fitsDensityTables;

    internal bool FitsDensityTables => _fitsDensityTables ??= FitsDensityTableRange(Pixels.Data);

    private static bool FitsDensityTableRange(float[] pixels)
    {
        // Inversion's lookup rounds values below zero to code zero. Values above one
        // take its direct logarithm route and must not enter the LUT-only shader.
        var samples = pixels.AsSpan();
        return !samples.ContainsAnyExceptInRange(float.MinValue, 1f) && !samples.Contains(float.NaN);
    }

    internal PreparedNegativeFrame(ImageBuffer pixels, bool[]? sprocketMask, bool ownsPixels)
    {
        Pixels = pixels;
        SprocketMask = sprocketMask;
        ResidentBytes = (ownsPixels ? (long)pixels.Data.Length * sizeof(float) : 0) + (sprocketMask?.LongLength ?? 0);
    }
}

/// <summary>Output-transform results for the managed pipeline, with the SDR adjustments through
/// highlights and shadows already applied. The render applies the remaining adjustments and fill.</summary>
public sealed class PreparedCurveFrame
{
    internal ImageBuffer Pixels { get; }
    internal bool[]? Fill { get; }
    public long ResidentBytes => (long)Pixels.Data.Length * sizeof(float);

    internal PreparedCurveFrame(ImageBuffer pixels, bool[]? fill)
    {
        Pixels = pixels;
        Fill = fill;
    }
}

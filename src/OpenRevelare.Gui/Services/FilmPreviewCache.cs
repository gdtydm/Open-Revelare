using OpenRevelare.ColorManagement;
using OpenRevelare.Core;

namespace OpenRevelare.Gui.Services;

/// <summary>Bounded physical-stage preparations for foreground preview edits. Decoded source
/// ownership stays with the decode cache; weak references here cannot pin evicted RAW pixels.</summary>
internal sealed class FilmPreviewCache(Func<long?> availableBytes, long byteLimit = 32L << 20, int countLimit = 2,
    long editByteLimit = 0)
{
    private sealed record Entry(WeakReference<WorkingFrame> Source, SourceStamp? Stamp, string Parameters,
        ColorPipelineVersion Version, PreparedFilmFrame Film);
    private sealed record NegativeStage(WeakReference<WorkingFrame> Source, SourceStamp? Stamp,
        string Parameters, PreparedNegativeFrame Frame);
    private sealed record CurveStage(PreparedFilmFrame Film, string Parameters, IColorManagementEngine Engine, CubeLut? Lut,
        PreparedCurveFrame? Frame = null, HslMixer.Prepared? Mixer = null)
    {
        public long ResidentBytes => Mixer?.ResidentBytes ?? Frame?.ResidentBytes ?? 0;
    }
    private NegativeStage? _negativeStage;
    private CurveStage? _curveStage;
    private readonly object _gate = new();
    private readonly List<Entry> _entries = new();
    private long _generation, _preparations, _hits;
    internal long ResidentBytes
    {
        get
        {
            lock (_gate) return ResidentBytesLocked();
        }
    }
    private long ResidentBytesLocked() => _entries.Sum(e => e.Film.ResidentBytes)
        + (_negativeStage?.Frame.ResidentBytes ?? 0) + (_curveStage?.ResidentBytes ?? 0);

    internal long Preparations => Interlocked.Read(ref _preparations);
    internal long Hits => Interlocked.Read(ref _hits);

    internal RenderedFrame Render(WorkingFrame source, FrameParams parameters, ColorPipelineVersion version,
        IColorManagementEngine cmm, CancellationToken ct, SourceStamp? stamp = null) =>
        Render(source, parameters, version, cmm, ct, stamp, previewEdge: 0, allowCurveMetal: false, out _);

    /// <summary>Try the Metal preview finish. A populated photo size means the returned pixels
    /// are already resized. Otherwise they are the full master from the normal render.</summary>
    internal RenderedFrame RenderPreview(WorkingFrame source, FrameParams parameters, ColorPipelineVersion version,
        IColorManagementEngine cmm, CancellationToken ct, SourceStamp stamp, int previewEdge, bool allowCurveMetal,
        out (int W, int H)? photoSize) =>
        Render(source, parameters, version, cmm, ct, stamp, previewEdge, allowCurveMetal, out photoSize);

    internal bool TryRenderNegativePreview(WorkingFrame source, FrameParams parameters, ColorPipelineVersion version,
        IColorManagementEngine cmm, CancellationToken ct, SourceStamp stamp, int previewEdge,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out RenderedFrame? preview,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out PreparedNegativeFrame? corrected)
    {
        preview = null;
        corrected = null;
        if (version != ColorPipelineVersion.ManagedV2 || !Pipeline.CanTryMetalNegativePreview(source, parameters, previewEdge))
            return false;

        long generation;
        lock (_gate) generation = _generation;
        stamp.RequireCurrent();
        CalibrationSources.RequireCurrent(parameters);
        corrected = PrepareNegative(source, parameters, stamp, generation, ct, residentPreview: true);
        ct.ThrowIfCancellationRequested();
        if (corrected is null || !Pipeline.TryRenderMetalNegativePreview(source, corrected, parameters, cmm, previewEdge, out preview))
            return false;

        ct.ThrowIfCancellationRequested();
        stamp.RequireCurrent();
        CalibrationSources.RequireCurrent(parameters);
        RenderTrace.Count("preview.negative.metal");
        return true;
    }

    internal RenderedRegion? RenderPatch(WorkingFrame source, FrameParams p, ColorPipelineVersion version,
        IColorManagementEngine cmm, CancellationToken ct, SourceStamp stamp, RegionRender.Roi roi)
    {
        if (version != ColorPipelineVersion.ManagedV2 || p.IsPositiveFilm || p.Rotation != 0
            || p.OutputIntent == OutputIntent.None) return null;
        long generation;
        lock (_gate) generation = _generation;
        ct.ThrowIfCancellationRequested();
        var corrected = PrepareNegative(source, p, stamp, generation, ct, residentPreview: true);
        return corrected is null ? null : Pipeline.RenderManagedNegativePatch(corrected, p, roi, cmm, ct);
    }

    internal RenderedFrame? RenderNegativePreviewMaster(WorkingFrame source, FrameParams p,
        ColorPipelineVersion version, CancellationToken ct, SourceStamp stamp)
    {
        if (version != ColorPipelineVersion.ManagedV2 || p.IsPositiveFilm || p.Rotation != 0
            || p.OutputIntent == OutputIntent.None || p.ResolvedOutputTarget.IsExtended
            || !string.IsNullOrWhiteSpace(p.PrintLut)) return null;
        long generation;
        lock (_gate) generation = _generation;
        var corrected = PrepareNegative(source, p, stamp, generation, ct, residentPreview: true);
        return corrected is null ? null : Pipeline.RenderManagedNegativePreviewMaster(corrected, p, ct);
    }

    private RenderedFrame Render(WorkingFrame source, FrameParams parameters, ColorPipelineVersion version,
        IColorManagementEngine cmm, CancellationToken ct, SourceStamp? stamp, int previewEdge, bool allowCurveMetal,
        out (int W, int H)? photoSize)
    {
        photoSize = null;
        ct.ThrowIfCancellationRequested();
        if (version is not (ColorPipelineVersion.LegacyV1 or ColorPipelineVersion.ManagedV2))
            throw new ArgumentOutOfRangeException(nameof(version));
        stamp ??= DecodedSources.For(source);
        stamp?.RequireCurrent();
        CalibrationSources.RequireCurrent(parameters);
        PrintLuts.RequireCurrent(parameters.PrintLut);
        string key = PreviewParametersKey.CreateFilm(parameters);
        PreparedFilmFrame? film = null;
        long generation;
        bool mayRetain;
        var (width, height) = RegionRender.DisplayedSize(source.Pixels.Width, source.Pixels.Height, parameters);
        lock (_gate)
        {
            mayRetain = HasMemory() && countLimit > 0 && (long)width * height * 12 <= byteLimit;
            if (mayRetain)
            {
                _entries.RemoveAll(e => !e.Source.TryGetTarget(out _));
                int index = _entries.FindIndex(e => e.Source.TryGetTarget(out var s) && ReferenceEquals(s, source)
                    && e.Stamp == stamp && e.Parameters == key && e.Version == version);
                if (index >= 0)
                {
                    Entry entry = _entries[index];
                    _entries.RemoveAt(index);
                    _entries.Add(entry);
                    film = entry.Film;
                }
            }
            else
            {
                _curveStage = null;
            }
            generation = _generation;
        }
        ct.ThrowIfCancellationRequested();

        if (!mayRetain)
        {
            // Under pressure use the normal one-shot path: do not allocate a preparation plus
            // an extra finish copy that will never be reused.
            RenderTrace.Count("preview.film.bypass");
            Interlocked.Increment(ref _preparations);
            var fresh = Pipeline.Render(source, parameters, version, cmm);
            ct.ThrowIfCancellationRequested();
            stamp?.RequireCurrent();
            CalibrationSources.RequireCurrent(parameters);
            PrintLuts.RequireCurrent(parameters.PrintLut);
            return fresh;
        }
        if (film is null)
        {
            RenderTrace.Count("preview.film.miss");
            var negative = PrepareNegative(source, parameters, stamp, generation, ct);
            film = Pipeline.PrepareFilm(source, parameters, negative);
            Interlocked.Increment(ref _preparations);
            ct.ThrowIfCancellationRequested();
            stamp?.RequireCurrent();
            CalibrationSources.RequireCurrent(parameters);
            lock (_gate)
            {
                if (HasMemory() && generation == _generation && countLimit > 0 && film.ResidentBytes <= byteLimit)
                {
                    _entries.RemoveAll(e => !e.Source.TryGetTarget(out var s) || ReferenceEquals(s, source));
                    while (_entries.Count > 0 && (_entries.Count >= countLimit
                        || _entries.Sum(e => e.Film.ResidentBytes) + film.ResidentBytes > byteLimit)) _entries.RemoveAt(0);
                    _entries.Add(new(new(source), stamp, key, version, film));
                }
            }
        }
        else
        {
            RenderTrace.Count("preview.film.hit");
            Interlocked.Increment(ref _hits);
        }
        ct.ThrowIfCancellationRequested();
        var stage = GetPreparedCurves(film, parameters, version, cmm, generation, ct);
        var curves = stage?.Frame;
        RenderedFrame? rendered = stage?.Mixer?.Render(parameters);
        bool reuseInput = curves is not null;
        if (rendered is null && allowCurveMetal && previewEdge > 0 && version == ColorPipelineVersion.ManagedV2
            && Pipeline.CanTryManagedMetalPreview(film, parameters, previewEdge, reuseInput))
        {
            curves ??= Pipeline.PrepareManagedCurves(film, parameters, cmm);
            ct.ThrowIfCancellationRequested();
            if (Pipeline.TryRenderManagedMetalPreview(curves, parameters, previewEdge, reuseInput, out rendered, out var full))
            {
                photoSize = full;
                RenderTrace.Count("preview.combined.finish");
            }
        }
        rendered ??= curves is null
            ? Pipeline.RenderPreparedFilm(film, parameters, version, cmm)
            : Pipeline.RenderManagedCurves(curves, parameters);
        ct.ThrowIfCancellationRequested();
        stamp?.RequireCurrent();
        CalibrationSources.RequireCurrent(parameters);
        PrintLuts.RequireCurrent(parameters.PrintLut);
        return rendered;
    }

    private PreparedNegativeFrame? PrepareNegative(WorkingFrame source, FrameParams p, SourceStamp? stamp,
        long generation, CancellationToken ct, bool residentPreview = false)
    {
        if (editByteLimit <= 0 || p.IsPositiveFilm || source.Pixels.PixelCount * 12L > editByteLimit) return null;
        string key = PreviewParametersKey.CreateNegative(p);
        lock (_gate)
        {
            if (generation != _generation) return null;
            if (_negativeStage is { } cached && cached.Stamp == stamp && cached.Parameters == key
                && cached.Source.TryGetTarget(out var existing) && ReferenceEquals(existing, source)
                && (residentPreview || HasEditMemory()))
            {
                if (!residentPreview) _curveStage = null;
                RenderTrace.Count("preview.negative.hit");
                return cached.Frame;
            }
            if (!HasEditMemory()) return null;
            _curveStage = null;
            _negativeStage = null;
        }

        RenderTrace.Count("preview.negative.miss");
        PreparedNegativeFrame prepared = Pipeline.PrepareNegative(source, p);
        ct.ThrowIfCancellationRequested();
        stamp?.RequireCurrent();
        CalibrationSources.RequireCurrent(p);
        lock (_gate)
        {
            if (generation == _generation && prepared.ResidentBytes <= editByteLimit && HasEditMemory())
                _negativeStage = new(new(source), stamp, key, prepared);
        }
        return prepared;
    }

    private CurveStage? GetPreparedCurves(PreparedFilmFrame film, FrameParams p, ColorPipelineVersion version,
        IColorManagementEngine cmm, long generation, CancellationToken ct)
    {
        if (editByteLimit <= 0 || film.ResidentBytes > editByteLimit
            || version != ColorPipelineVersion.ManagedV2 || p.OutputIntent == OutputIntent.None) return null;
        // Reuse the curve slot, never keep a second full-size preparation.
        bool canMix = !p.ResolvedOutputTarget.IsExtended
            && (GpuAcceleration.Mode == GpuAccelerationMode.Off || !OperatingSystem.IsMacOS())
            && film.ResidentBytes / 12 * 16 <= editByteLimit;
        bool mixer = canMix && p.HasHslAdjustments;
        string key = mixer ? PreviewParametersKey.CreateBeforeMixer(p) : PreviewParametersKey.CreateBeforeCurves(p);
        CubeLut? lut = PrintLuts.Resolve(p.PrintLut);
        CurveStage current;
        lock (_gate)
        {
            if (generation != _generation || !HasEditMemory()) return null;
            // Passing through zero during a drag must not evict the preparation.
            if (!mixer && canMix && _curveStage is { Mixer: not null } cached
                && ReferenceEquals(cached.Film, film) && ReferenceEquals(cached.Engine, cmm)
                && ReferenceEquals(cached.Lut, lut) && cached.Parameters == PreviewParametersKey.CreateBeforeMixer(p))
                return cached;
            if (_curveStage is not { } previous || !ReferenceEquals(previous.Film, film)
                || previous.Parameters != key || !ReferenceEquals(previous.Engine, cmm) || !ReferenceEquals(previous.Lut, lut))
            {
                // Normal rendering remains a single pass on the first edit. Prepare another
                // full-size buffer only once a second edit can reuse the same curve input.
                _curveStage = new(film, key, cmm, lut);
                return null;
            }
            if (previous.Frame is not null || previous.Mixer is not null)
            {
                RenderTrace.Count("preview.curves.hit");
                return previous;
            }
            current = previous;
        }

        RenderTrace.Count("preview.curves.prepare");
        CurveStage prepared;
        if (mixer)
        {
            FrameParams before = p.Clone();
            before.Hsl = default;
            var input = Pipeline.RenderPreparedFilm(film, before, version, cmm);
            prepared = current with { Mixer = new HslMixer.Prepared(input, p.ResolvedOutputSpace) };
        }
        else prepared = current with { Frame = Pipeline.PrepareManagedCurves(film, p, cmm) };
        ct.ThrowIfCancellationRequested();
        PrintLuts.RequireCurrent(p.PrintLut);
        lock (_gate)
        {
            if (generation == _generation && ReferenceEquals(_curveStage, current) && HasEditMemory())
            {
                if ((_negativeStage?.Frame.ResidentBytes ?? 0) + prepared.ResidentBytes > editByteLimit)
                    _negativeStage = null;
                _curveStage = prepared;
            }
        }
        return prepared;
    }

    internal void TrimTo(long bytes)
    {
        lock (_gate)
        {
            long used = ResidentBytesLocked();
            if (used <= bytes) return;
            _generation++;
            used -= _curveStage?.ResidentBytes ?? 0;
            _curveStage = null;
            while (_entries.Count > 0 && used > bytes)
            {
                used -= _entries[0].Film.ResidentBytes;
                _entries.RemoveAt(0);
            }
            if (used > bytes) _negativeStage = null;
        }
    }

    internal void Clear()
    {
        lock (_gate)
        {
            _generation++;
            _entries.Clear();
            _negativeStage = null;
            _curveStage = null;
        }
    }

    private bool HasEditMemory()
    {
        if (availableBytes() is not (>= 0 and < (2L << 30))) return true;
        _negativeStage = null;
        _curveStage = null;
        return false;
    }

    private bool HasMemory()
    {
        if (availableBytes() is not (>= 0 and < (1L << 30))) return true;
        Clear();
        return false;
    }
}

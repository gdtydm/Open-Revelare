using OpenRevelare.Core;
using OpenRevelare.Gui.Controls;
using OpenRevelare.Gui.Models;
using OpenRevelare.Gui.Services;
using OpenRevelare.Presentation;

namespace OpenRevelare.Gui.ViewModels;

public partial class MainViewModel
{
    private readonly PreparedPreviewCache _preparedPreviews;
    private readonly FilmPreviewCache _filmPreviews;
    private readonly Func<long?> _previewAvailableBytes;
    internal Task PreviewWarmupTask { get; private set; } = Task.CompletedTask;
    private CancellationTokenSource? _previewWarmCts;
    private readonly SemaphoreSlim _previewRenderLane = new(1, 1);

    private void CancelPreviewWarmup() => _previewWarmCts?.Cancel();

    private PreparedPreviewKey? PreparedKey(RollFrame? frame, SourceStamp? source, string? region, FrameParams p)
    {
        CalibrationSources.RequireCurrent(p);
        PrintLuts.RequireCurrent(p.PrintLut);
        if (frame is null || source is null || region is null) return null;
        SourceStamp? lut = null;
        if (!string.IsNullOrWhiteSpace(p.PrintLut) && !PrintLuts.IsBuiltin(p.PrintLut))
        {
            lut = SourceStamp.TryCapture(p.PrintLut);
        }
        return new(frame, source, region, PreviewParametersKey.Create(p), _colorPipelineVersion, lut);
    }

    // Keep one active full decode so consecutive edits only rerun the affected stages.
    private const long PhotoPreviewCacheBytes = 384L << 20;
    private const long PhotoNegativeCacheBytes = 768L << 20;
    private PhotoSource? _photoPreviewSource;
    private sealed record PhotoMaster(PreparedPreviewKey Key, RenderedFrame Rendered);
    private PhotoMaster? _photoPreviewMaster;

    private void ClearPhotoPreviewBuffers()
    {
        Volatile.Write(ref _photoPreviewSource, null);
        Volatile.Write(ref _photoPreviewMaster, null);
        _filmPreviews.Clear();
        GpuAcceleration.ReleasePreview();
    }

    // Only the active decode may grow beyond the normal film/master budget.
    internal static bool CanKeepPhotoSource(long bytes, long? free)
    {
        if (free is >= 0 and < (2L << 30)) return false;
        long budget = Math.Clamp(free.GetValueOrDefault() / 8, PhotoPreviewCacheBytes, PhotoNegativeCacheBytes);
        return bytes <= budget;
    }

    // Additional managed buffers (film, curves, corrected pixels and the zoom master)
    // share a budget. The active decode has its own admission limit above. Keeping
    // that decode through moderate pressure prevents a decode/evict cycle on every edit.
    internal static long PhotoAuxiliaryBudget(long total, long? free)
    {
        long ceiling = Math.Min(total / 8, 2 * PhotoPreviewCacheBytes + PhotoNegativeCacheBytes);
        if (free is null or < 0) return Math.Min(ceiling, PhotoNegativeCacheBytes);
        return free < (1L << 30) ? 0 : Math.Min(ceiling, free.Value / 4);
    }

    // Called periodically while the window is open, including when editing is idle.
    // Skip a busy lane instead of stalling the UI or disrupting a render in progress.
    internal void TrimIdlePreviewMemory()
    {
        if (_disposed || _interacting || !_previewRenderLane.Wait(0)) return;
        try
        {
            if (_previewAvailableBytes() is not long free || free < 0) return;
            if (free < (2L << 30))
            {
                _previews.TrimToProtected();
                _tiles.TrimResident();
                _preparedPreviews.Clear();
            }
            if (free < (1L << 30))
            {
                // Only request a background collection after dropping a large active
                // decode. An idle window must not trigger repeated collections.
                bool large = Volatile.Read(ref _photoPreviewSource)?.Working.Pixels.PixelCount >= 12_000_000;
                ClearPhotoPreviewBuffers();
                if (large) ReleaseBulkBuffers();
                return;
            }

            long budget = PhotoAuxiliaryBudget(SystemMemory.TotalBytes(), free);
            var master = Volatile.Read(ref _photoPreviewMaster);
            long masterBytes = (master?.Rendered.Pixels.PixelCount ?? 0) * 12L;
            if (free < (2L << 30) || masterBytes + _filmPreviews.ResidentBytes > budget)
                Volatile.Write(ref _photoPreviewMaster, null);
            _filmPreviews.TrimTo(budget);
        }
        finally { _previewRenderLane.Release(); }
    }

    internal (CachedPreviewData Data, RenderedRegion? Patch) PreparePhotoPreview(PreparedPreviewKey key, FrameParams p,
        (double X, double Y, double W, double H)? box, TiffInputAssumption assumption,
        CancellationToken ct, bool retain, RegionRender.Roi? roi = null, bool useMetal = false, bool endpointEdit = false)
    {
        if (retain) Volatile.Write(ref _photoPreviewMaster, null);
        return WithPhotoSource(key, p, box, assumption, ct, retain, (source, boxed, reuseFilm) =>
        {
            (int W, int H)? photoSize = null;
            RenderedRegion? patch = null;
            RenderedFrame Render()
            {
                if (reuseFilm && FilmPreviewCacheEnabled)
                {
                    // Resident Metal only needs preview-sized scratch. The export memory
                    // heuristic budgets several full-frame buffers for the fallback route.
                    if (_filmPreviews.TryRenderNegativePreview(source, boxed, key.Pipeline,
                        ColorManagement, ct, key.Source, PreviewMaxEdge, out var proxy, out var corrected))
                    {
                        photoSize = RegionRender.DisplayedSize(source.Pixels.Width, source.Pixels.Height, boxed);
                        if (roi is { } region)
                            patch = Pipeline.RenderManagedNegativePatch(corrected, boxed, region, ColorManagement, ct,
                                useDisplayTables: true);
                        return proxy;
                    }

                    if (endpointEdit && _filmPreviews.RenderNegativePreviewMaster(source, boxed, key.Pipeline,
                        ct, key.Source) is { } fastMaster)
                    {
                        RenderTrace.Count("preview.negative.endpoint-master");
                        return fastMaster;
                    }

                    if (roi is null)
                        return WithPreviewFallbackMemory(source, () => _filmPreviews.RenderPreview(source, boxed,
                            key.Pipeline, ColorManagement, ct, key.Source, PreviewMaxEdge, useMetal, out photoSize));
                }
                return RenderPhotoMaster(source, boxed, key.Pipeline, ct, key.Source, reuseFilm);
            }
            RenderedFrame master = RenderTrace.Measure("preview.pipeline", Render);
            bool keepMaster = photoSize is null && retain && CanKeepPhotoMaster(master);
            if (photoSize is null && roi is { } bounds && FitsPhotoPatch(bounds, master.Pixels.Width, master.Pixels.Height))
                patch = CropPhotoPatch(master, bounds);
            var data = PrepareDisplayData(master, boxed, ct, preserveMaster: keepMaster);
            if (keepMaster)
                Volatile.Write(ref _photoPreviewMaster, new PhotoMaster(key, master));
            return (photoSize is { } full ? data with { PhotoSize = full } : data, patch);
        });
    }

    private T WithPhotoSource<T>(PreparedPreviewKey key, FrameParams p,
        (double X, double Y, double W, double H)? box, TiffInputAssumption assumption,
        CancellationToken ct, bool retain, Func<WorkingFrame, FrameParams, bool, T> render)
    {
        return ImageIo.RunPhotoExport(ct, () =>
        {
            using var trace = RenderTrace.Scope("preview.export-match");
            key.Source.RequireCurrent();
            key.Lut?.RequireCurrent();
            CalibrationSources.RequireCurrent(p);
            var source = retain ? Volatile.Read(ref _photoPreviewSource) : null;
            if (source is null || source.Stamp != key.Source || source.Box != box
                || source.Pipeline != key.Pipeline || source.Assumption != assumption)
            {
                if (retain) ClearPhotoPreviewBuffers();
                long pixels = EstimatePhotoDecodePixels(key.Source.Path, box, RawDecode.IsRawExtension(key.Source.Path));
                RequireExportMemory(pixels * 48, ct);
                source = DecodePhotoSource(key.Source, box, key.Pipeline, assumption);
                ct.ThrowIfCancellationRequested();
                if (retain && CanKeepPhotoSource(source.Working.Pixels.PixelCount * 12L, _previewAvailableBytes()))
                    Volatile.Write(ref _photoPreviewSource, source);
            }

            RequireExportMemory(source.Working.Pixels.PixelCount * 48L, ct);
            T result = render(source.Working, PhotoParameters(source, p),
                retain && ReferenceEquals(source, Volatile.Read(ref _photoPreviewSource)));
            ct.ThrowIfCancellationRequested();
            key.Source.RequireCurrent();
            key.Lut?.RequireCurrent();
            CalibrationSources.RequireCurrent(p);
            return result;
        });
    }

    private T WithPreviewFallbackMemory<T>(WorkingFrame source, Func<T> render) =>
        PreferLowMemoryExport(source.Pixels.PixelCount, _previewAvailableBytes())
            ? ExportExecution.RunLowMemory(render) : render();

    private CachedPreviewData PrepareDisplayData(RenderedFrame master, FrameParams p,
        CancellationToken ct, bool preserveMaster)
    {
        // Resampling the negative before film inversion changes the colors. Average the
        // finished image in linear light, and use those same pixels for all analysis scopes.
        RenderedFrame rendered = Resample.ResizeRendered(master, p.ResolvedOutputSpace, PreviewMaxEdge, allowUpscale: false,
            preserveSource: preserveMaster);
        ct.ThrowIfCancellationRequested();
        PresentationScene scene = RenderTrace.Measure("preview.scene", () => ConvertPreviewScene(rendered));
        HistogramData histogram = RenderTrace.Measure("preview.histogram",
            () => HistogramData.FromFrame(rendered, p.ResolvedOutputTarget.HighlightHeadroom));
        ct.ThrowIfCancellationRequested();
        return new(rendered, scene, histogram, (master.Pixels.Width, master.Pixels.Height));
    }

    private bool CanKeepPhotoMaster(RenderedFrame master)
    {
        long bytes = master.Pixels.PixelCount * 12L;
        if (bytes > PhotoPreviewCacheBytes) return false;
        long? free = _previewAvailableBytes();
        return free is not (>= 0 and < (3L << 30))
            && bytes + _filmPreviews.ResidentBytes <= PhotoAuxiliaryBudget(SystemMemory.TotalBytes(), free);
    }

    private RenderedFrame RenderPhotoMaster(WorkingFrame source, FrameParams p, ColorPipelineVersion pipeline,
        CancellationToken ct, SourceStamp? sourceStamp, bool reuseFilm)
    {
        ct.ThrowIfCancellationRequested();
        RenderedFrame master = WithPreviewFallbackMemory(source,
            () => reuseFilm && FilmPreviewCacheEnabled
                ? _filmPreviews.Render(source, p, pipeline, ColorManagement, ct, sourceStamp)
                : Pipeline.Render(source, p, pipeline, ColorManagement));
        ct.ThrowIfCancellationRequested();
        return master;
    }

    private static readonly bool FilmPreviewCacheEnabled = Environment.GetEnvironmentVariable("OPENREVELARE_FILM_CACHE") != "0";
    private static readonly bool PreviewWarmupEnabled = Environment.GetEnvironmentVariable("OPENREVELARE_PREVIEW_WARMUP") != "0";
    private bool MayWarmPreview => PreviewWarmupEnabled && !_disposed && !_interacting && !_showingNegative && !_showingBeforeEdits
        && !_cropEditing && !RollAnalysisPending && !ShowProgress && _paramsLoaded
        && _previewAvailableBytes() is not (>= 0 and < (2L << 30));

    private void SchedulePreviewWarmup() => PreviewWarmupTask = WarmPreviewAsync();

    private async Task WarmPreviewAsync()
    {
        CancelPreviewWarmup();
        if (!MayWarmPreview || CurrentFrame is not { } active) return;
        var cts = new CancellationTokenSource();
        _previewWarmCts = cts;
        long generation = _preparedPreviews.Generation;
        int switchToken = _switchToken;
        try
        {
            await Task.Delay(350, cts.Token);
            if (!MayWarmPreview || !ReferenceEquals(CurrentFrame, active)) return;
            int index = Frames.IndexOf(active);
            foreach (int adjacent in new[] { index + 1, index - 1 })
            {
                cts.Token.ThrowIfCancellationRequested();
                if (!MayWarmPreview || adjacent < 0 || adjacent >= Frames.Count) continue;
                RollFrame frame = Frames[adjacent];
                var margin = SplitCropOf(frame);
                string region = PreviewKey(frame.Path, margin);
                // Never launch a RAW decode for speculative work or wait behind import jobs.
                if (_previews.Get(region) is not { Source: { } stamp } entry
                    || RawDecode.IsRawExtension(frame.Path)
                    || (long)entry.SourceWidth * entry.SourceHeight > 4_000_000) continue;
                FrameParams p = frame.Params.Clone();
                PreparedPreviewKey? key = PreparedKey(frame, stamp, region, p);
                if (key is null || _preparedPreviews.Get(key) is not null) continue;
                TiffInputAssumption assumption = _tiffInputAssumption;
                // Foreground owns the lane; background only enters when it is immediately free.
                if (!await _previewRenderLane.WaitAsync(0, cts.Token)) return;
                CachedPreviewData prepared;
                try
                {
                    prepared = await Task.Run(() =>
                    {
                        using var warmTrace = RenderTrace.Scope("preview.warm.prepare");
                        return PreparePhotoPreview(key, p, margin, assumption, cts.Token, retain: false).Data;
                    }, cts.Token);
                }
                finally { _previewRenderLane.Release(); }
                cts.Token.ThrowIfCancellationRequested();
                if (!MayWarmPreview || switchToken != _switchToken || !ReferenceEquals(active, CurrentFrame)
                    || PreparedKey(frame, SourceStamp.TryCapture(frame.Path), PreviewKey(frame.Path, SplitCropOf(frame)),
                        frame.Params) != key)
                { RenderTrace.Count("preview.warm.stale"); continue; }
                if (_preparedPreviews.Put(key, prepared, generation)) RenderTrace.Count("preview.warm.stored");
            }
        }
        catch (OperationCanceledException) { RenderTrace.Count("preview.warm.cancelled"); }
        catch (Exception) { RenderTrace.Count("preview.warm.failed"); } // speculative work never reports a foreground error
    }
}

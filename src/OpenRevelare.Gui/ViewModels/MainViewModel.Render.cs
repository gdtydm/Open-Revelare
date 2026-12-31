using System.Diagnostics;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using OpenRevelare.Core;
using OpenRevelare.Gui.Models;
using OpenRevelare.Gui.Services;

namespace OpenRevelare.Gui.ViewModels;

/// <summary>
/// <see cref="MainViewModel"/> —— 预览渲染：空闲时防抖，拖动时低延迟。
/// </summary>
public partial class MainViewModel
{
    // Every positive preview uses the export rendering path. During a drag there is one
    // active render and one pending request carrying the latest parameters.
    private bool _interacting;
    private Stopwatch? _frameSwitchTrace;
    private bool _interactiveRunning;
    private bool _interactivePending;
    private bool _interactiveEndpointEdit;
    private CancellationTokenSource? _interactiveRenderCts;
    private PreparedPreviewKey? _publishedPreviewKey;
    private (int W, int H) _publishedPhotoSize;
    internal Task InteractiveRenderTask { get; private set; } = Task.CompletedTask;
    internal Task ScheduledRenderTask { get; private set; } = Task.CompletedTask;

    public void BeginInteractive()
    {
        CancelPreviewWarmup();
        CommitUndo();
        _renderCts?.Cancel();
        _interacting = true;
        _interactivePending = false;
    }

    public void EndInteractive()
    {
        if (!_interacting) return;
        _interacting = false;
        ScheduleUndoCommit();

        if (!_suppressRender && _interactiveRunning
            && _interactiveRenderCts is { IsCancellationRequested: false })
        {
            ScheduledRenderTask = InteractiveRenderTask;
            return;
        }

        _interactivePending = false;
        _renderCts?.Cancel();
        RenderNow();
    }

    // Backstop for the whole render path, and the reason all three entry points below are
    // wrapped rather than just the async ones.
    //
    // Property setters request renders without awaiting them. Handle failures here so they
    // reach the status bar and exceptions from RenderNow cannot escape the message loop.
    //
    // The sampling path already learned this (MainWindow's pointer-released backstop and
    // TrySample); a render is exactly as user-triggered and exactly as fatal. Cancellation
    // stays silent — it is the normal outcome of superseding a queued render.
    private void ReportRenderFailure(Exception ex)
    {
        StatusText = Loc.T("渲染失败：") + ex.Message;
        NotifyProjectDependencies();
    }

    private async void ScheduleRender(bool markEdit = true, bool initialLoad = false, bool endpointEdit = false)
    {
        CancelPreviewWarmup();
        if (_suppressRender || _previewLinear is null) return;
        if (!EnsureCurrentPreviewSource()) return;
        // The sprocket overlay is drawn in the FINISHED preview's geometry, so a rotation, a flip
        // or a crop moves it too. Refreshing here catches all of them at once — they each land in
        // this method, and hooking them individually is how one gets missed.
        if (markEdit && !_restoring) MarkEdit();
        // The negative view owns the screen while it is up, so a render must not push a positive
        // into it — rotating mid-sampling did exactly that, replacing the negative being sampled
        // with the finished picture. It is re-derived rather than skipped because the view follows
        // the whole GEOMETRY chain: a turn, a straighten or a crop applied while it is up has to
        // move the negative with it, or the two views stop agreeing the moment one is toggled.
        if (_showingNegative) { RefreshNegativeView(); return; }
        if (_interacting)
        {
            _interactiveEndpointEdit = endpointEdit;
            RenderInteractive();
            return;
        }
        _renderCts?.Cancel();
        var cts = new CancellationTokenSource();
        _renderCts = cts;
        // A first frame has no earlier image to display while waiting for edits to
        // settle. Keep the debounce for subsequent navigation and control changes.
        ScheduledRenderTask = initialLoad && _publishedPreviewKey is null
            ? RunSettlingRenderAsync(cts.Token) : RunScheduledRenderAsync(cts.Token);
        await ScheduledRenderTask;
    }

    private async Task RunScheduledRenderAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(50, ct);
            await RenderPreviewAsync(BuildParams(), ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ReportRenderFailure(ex); }
    }

    /// <summary>Request a preview immediately.</summary>
    private void RenderNow()
    {
        CancelPreviewWarmup();
        if (_suppressRender || _previewLinear is null) return;
        if (!EnsureCurrentPreviewSource()) return;
        if (_showingNegative) { RefreshNegativeView(); return; }
        _renderCts?.Cancel();
        var cts = new CancellationTokenSource();
        _renderCts = cts;
        ScheduledRenderTask = RunSettlingRenderAsync(cts.Token);
    }

    private async Task RunSettlingRenderAsync(CancellationToken ct)
    {
        try { await RenderPreviewAsync(BuildParams(), ct); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ReportRenderFailure(ex); }
    }

    /// <summary>Render the latest drag parameters with bounded background work.</summary>
    private void RenderInteractive()
    {
        _interactivePending = true;
        if (_interactiveRunning || _previewWorking is null) return;
        InteractiveRenderTask = RunInteractiveAsync();
    }

    private async Task RunInteractiveAsync()
    {
        _interactiveRunning = true;
        _renderCts?.Cancel();
        var cts = new CancellationTokenSource();
        _renderCts = cts;
        _interactiveRenderCts = cts;
        WorkingFrame source = _previewWorking!;
        try
        {
            // On release, finish the latest requested render through the same path.
            while (_interactivePending && !cts.IsCancellationRequested
                   && ReferenceEquals(source, _previewWorking) && !_showingNegative)
            {
                _interactivePending = false;
                using var dragTrace = RenderTrace.Scope("drag.total");
                await RenderPreviewAsync(BuildParams(), cts.Token, interactive: true, endpointEdit: _interactiveEndpointEdit);
            }
            if (!cts.IsCancellationRequested && !_interacting) SchedulePreviewWarmup();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ReportRenderFailure(ex); }
        finally
        {
            _interactiveRenderCts = null;
            _interactiveRunning = false;
            if (_interacting && _interactivePending && !_disposed && !_showingNegative)
                RenderInteractive();
        }
    }

    private async Task RenderPreviewAsync(FrameParams p, CancellationToken ct, bool interactive = false, bool endpointEdit = false)
    {
        using var totalTrace = RenderTrace.Scope("preview.total");
        WorkingFrame samplingSource = _previewWorking!;
        p = WithDustReviewPreview(WithFinishingComparison(p)).Clone();

        RollFrame? frame = CurrentFrame;
        SourceStamp? sourceStamp = _previewStamp;
        PreparedPreviewKey? key = PreparedKey(frame, sourceStamp, _previewKey, p);
        if (key is null) return;
        bool wantThumbnail = !_showingBeforeEdits && !RollAnalysisPending && !_cropEditing && !HasDustPreviewOverride;
        bool deferThumbnail = interactive && endpointEdit;
        if (key == _publishedPreviewKey)
        {
            // The last preview may already have landed before pointer release.
            if (!_interacting && wantThumbnail && key != _publishedThumbnailKey && _previewRenderedFrame is { } currentFrame)
                await PublishSettledThumbnailAsync(currentFrame);
            return;
        }

        var box = _previewMargin;
        var assumption = _tiffInputAssumption;
        long generation = _preparedPreviews.Generation;
        bool wantClipping = ShowClipping;

        async Task PublishSettledThumbnailAsync(RenderedFrame rendered)
        {
            FrameParams? tileParams = p.ResolvedOutputTarget.IsExtended ? ForPreview(p).Clone() : null;
            Bitmap tile = await Task.Run(() => BuildTile(rendered, tileParams), ct);
            if (ct.IsCancellationRequested || key != _publishedPreviewKey || !ReferenceEquals(key.Frame, CurrentFrame)
                || !key.Source.IsCurrent || key.Lut is { IsCurrent: false })
            {
                tile.Dispose();
                return;
            }
            SetThumbnail(key.Frame, tile);
            _publishedThumbnailKey = key;
        }

        Bitmap BuildTile(RenderedFrame rendered, FrameParams? tileParams)
        {
            RenderedFrame tileFrame = tileParams is not null
                ? ThumbnailRenderer.Render(samplingSource, tileParams, key.Pipeline, ColorManagement)
                : Resample.ResizeRendered(rendered, p.ResolvedOutputSpace, ThumbnailRenderer.MaxEdge, allowUpscale: false);
            return BuildFallbackBitmap(tileFrame);
        }

        FrameParams? thumbnailParams = wantThumbnail && !deferThumbnail && p.ResolvedOutputTarget.IsExtended
            ? ForPreview(p).Clone() : null;

        SharpPatch? previousPatch = _publishedPreviewKey is { } published
            && ReferenceEquals(published.Frame, key.Frame) && published.Region == key.Region ? Patch : null;
        RegionRender.Roi? roi = previousPatch is { } current ? new(current.X, current.Y, current.W, current.H) : null;

        var (preview, thumbnail, sharp, photoSize) = await Task.Run(async () =>
        {
            await _previewRenderLane.WaitAsync(ct);
            try
            {
                ct.ThrowIfCancellationRequested();
                CachedPreviewData? prepared = _preparedPreviews.Get(key);
                RenderTrace.Count(prepared is null ? "preview.prepared.miss" : "preview.prepared.hit");
                RenderedRegion? patch = null;
                var cachedMaster = Volatile.Read(ref _photoPreviewMaster);
                if (prepared is null || (roi is not null && cachedMaster?.Key != key))
                    (prepared, patch) = PreparePhotoPreview(key, p, box, assumption, ct, retain: true, roi: roi,
                        useMetal: interactive, endpointEdit: endpointEdit);
                else if (roi is { } bounds && cachedMaster?.Key == key
                    && FitsPhotoPatch(bounds, prepared.PhotoSize.W, prepared.PhotoSize.H))
                    patch = CropPhotoPatch(cachedMaster.Rendered, bounds);
                key.Source.RequireCurrent();
                key.Lut?.RequireCurrent();
                CalibrationSources.RequireCurrent(p);
                ct.ThrowIfCancellationRequested();
                _preparedPreviews.Put(key, prepared, generation);

                Bitmap? tile = null;
                SharpPatch? detail = null;
                try
                {
                    if (wantThumbnail && !deferThumbnail) tile = BuildTile(prepared.Rendered, thumbnailParams);
                    if (patch is { } region) detail = PrepareSharpPatch(region);
                    return (PreparePreview(prepared.Rendered, wantClipping, prepared.Scene,
                        histogram: prepared.Histogram), tile, detail, prepared.PhotoSize);
                }
                catch
                {
                    tile?.Dispose();
                    detail?.Image.Dispose();
                    throw;
                }
            }
            finally { _previewRenderLane.Release(); }
        }, ct);

        void Apply()
        {
            using var publishTrace = RenderTrace.Scope("preview.publish");
            if (ct.IsCancellationRequested || !ReferenceEquals(key.Frame, CurrentFrame)
                || !ReferenceEquals(samplingSource, _previewWorking) || _showingNegative
                || (interactive && !_interacting && _interactivePending)
                || !key.Source.IsCurrent || key.Lut is { IsCurrent: false })
            {
                RenderTrace.Count("preview.publish.stale");
                preview.Fallback.Dispose();
                preview.ClippingOverlay?.Dispose();
                thumbnail?.Dispose();
                sharp?.Image.Dispose();
                return;
            }

            _publishedPreviewKey = key;
            _publishedPhotoSize = photoSize;
            CancelSharpPatchRequest();
            UpdatePresentation(() =>
            {
                if (sharp is not null && !ReferenceEquals(Patch, previousPatch))
                {
                    sharp.Image.Dispose();
                    sharp = null;
                }
                Patch = sharp;
                PublishCompletePreview(preview, refreshSprocketMask: true);
                if (ShowClipping != wantClipping) OnShowClippingChanged(ShowClipping);
            });
            if (thumbnail is not null)
            {
                SetThumbnail(key.Frame, thumbnail);
                _publishedThumbnailKey = key;
            }
            if (_frameSwitchTrace is { } switchTrace)
            {
                RenderTrace.Observe("frame.switch.first-publication", switchTrace.Elapsed.TotalMilliseconds);
                _frameSwitchTrace = null;
            }
        }

        if (Dispatcher.UIThread.CheckAccess()) Apply();
        else await Dispatcher.UIThread.InvokeAsync(Apply);
        // On a fast release the final render can still be in flight. Publish the image first.
        if (deferThumbnail && wantThumbnail && !_interacting && !_interactivePending && key == _publishedPreviewKey
            && !ct.IsCancellationRequested)
            await PublishSettledThumbnailAsync(preview.Rendered);
        if (!interactive && !ct.IsCancellationRequested && !HasDustPreviewOverride) SchedulePreviewWarmup();
    }
}

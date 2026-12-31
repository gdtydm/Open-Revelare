using System.Diagnostics.CodeAnalysis;
using OpenRevelare.ColorManagement;

namespace OpenRevelare.Core;

/// <summary>
/// Processing pipeline orchestration — one frame, negative → positive.
///
/// CPU only, and deliberately so. There was a D3D12/ComputeSharp backend behind an
/// <c>IGpuAccelerator</c> hook here; it was removed (2026-08) once measurement showed it had
/// no target left. Its fused kernel covered inversion + black floor + sRGB and bailed out to
/// the CPU whenever Stage 2, geometry, sprocket masking or Path A decoupling was active —
/// i.e. essentially always, in the GUI. Meanwhile the CPU path itself came down to ~20 ms for
/// a 1600 px preview, and the one genuinely heavy operation left, RAW decode, is ~38% serial
/// entropy decoding that no GPU can touch. Re-adding it would mean a stateful frame-resident
/// session, not the stateless per-call upload/download the old interface implied.
/// </summary>
public static class Pipeline
{
    /// <summary>SDR companion of the finished HDR grade. The template chooses SDR brightness;
    /// master chroma survives differing Stage-2 encodings and HDR-only print LUTs.</summary>
    public static RenderedFrame RenderSdrRendition(WorkingFrame source, FrameParams parameters,
        ColorPipelineVersion version, IColorManagementEngine colorManagement, ColorSpaceDef? baseSpace = null)
    {
        ColorSpaceDef space = baseSpace ?? ColorSpaces.Srgb;
        if (version == ColorPipelineVersion.ManagedV2 && parameters.OutputIntent != OutputIntent.None
            && parameters.ResolvedOutputTarget.IsExtended)
            return RenderHdrWithSdrBase(source, parameters, colorManagement, space).SdrBase;
        RenderedFrame master = Render(source, parameters, version, colorManagement);
        if (master.Encoding.Range != NumericRange.Extended) return master;
        RenderedFrame template = Render(source, parameters.SdrRendition(space), version, colorManagement);
        return HdrGainMap.ColourMatchedSdrBase(template, master, space);
    }

    /// <summary>Managed HDR master and its matched SDR base with one physical render and geometry pass.</summary>
    public static (RenderedFrame Master, RenderedFrame SdrBase) RenderHdrWithSdrBase(
        WorkingFrame source, FrameParams parameters, IColorManagementEngine colorManagement,
        ColorSpaceDef baseSpace, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        FrameParams sdr = parameters.SdrRendition(baseSpace);
        PreparedFilmFrame physical = PrepareFilm(source, parameters);
        ct.ThrowIfCancellationRequested();
        RenderedFrame master = RenderPreparedFilm(physical, parameters, ColorPipelineVersion.ManagedV2, colorManagement);
        ct.ThrowIfCancellationRequested();
        // The preparation is local to this call. Once the master owns its copy, finish
        // the preparation's buffer in place for the SDR template.
        FinishManaged(physical.Pixels, physical.Fill, sdr, colorManagement);
        var template = DescribeRenderedPixels(physical.Pixels, sdr, ColorPipelineVersion.ManagedV2);
        ct.ThrowIfCancellationRequested();
        return (master, HdrGainMap.ColourMatchedSdrBase(template, master, baseSpace));
    }
    /// <summary>
    /// Typed render boundary for new callers. M1 deliberately delegates the pixel math to the
    /// frozen v1 implementation below; it adds truthful identity and diagnostics without changing
    /// a single sample. M2 replaces the legacy print-LUT compatibility profile with a real CMM
    /// conversion and computes a versioned fingerprint.
    /// </summary>
    public static RenderedFrame Render(WorkingFrame source, FrameParams cal)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(cal);

        ImageBuffer pixels = ProcessFrame(source.Pixels, cal);
        return DescribeRenderedPixels(pixels, cal, ColorPipelineVersion.LegacyV1);
    }

    /// <summary>
    /// Attaches the canonical output semantics to pixels already produced by the named pipeline.
    /// Full-frame and regional renderers share this boundary so compatibility profiles, effective
    /// LUT identity, mismatch diagnostics and fingerprint availability cannot drift apart.
    /// </summary>
    internal static RenderedFrame DescribeRenderedPixels(
        ImageBuffer pixels,
        FrameParams cal,
        ColorPipelineVersion pipelineVersion)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        ArgumentNullException.ThrowIfNull(cal);

        return pipelineVersion switch
        {
            ColorPipelineVersion.LegacyV1 => DescribeLegacyPixels(pixels, cal),
            ColorPipelineVersion.ManagedV2 => DescribeManagedPixels(pixels, cal),
            _ => throw new ArgumentOutOfRangeException(
                nameof(pipelineVersion), pipelineVersion, "Unknown colour pipeline version."),
        };
    }

    private static RenderedFrame DescribeLegacyPixels(ImageBuffer pixels, FrameParams cal)
    {
        ColorProfileRef requested;
        ColorProfileRef actual;
        ColorReference reference;
        TransferState transfer;
        NumericRange range;
        string gamutPolicy;
        bool mismatch;
        string effectivePrintLut = string.Empty;

        if (cal.OutputIntent == OutputIntent.None)
        {
            requested = actual = BuiltInColorProfiles.LinearAcesCg(ProfileRole.Output);
            reference = ColorReference.SceneReferred;
            transfer = TransferState.LinearInProfilePrimaries;
            range = NumericRange.Extended;
            gamutPolicy = "none (scene-linear ACEScg)";
            mismatch = false;
        }
        else
        {
            ColorSpaceDef selected = cal.ResolvedOutputSpace;
            requested = BuiltInColorProfiles.For(selected, ProfileRole.Output);
            bool hasPrintLut = PrintLuts.Resolve(cal.PrintLut) is not null;
            if (cal.DisplayReferredStage2 && hasPrintLut)
                effectivePrintLut = cal.PrintLut ?? string.Empty;
            actual = !cal.DisplayReferredStage2
                ? BuiltInColorProfiles.LegacyLinearStage2Output(selected)
                : hasPrintLut
                    ? BuiltInColorProfiles.LegacyPrintLutOutput(selected)
                    : requested;
            reference = ColorReference.DisplayReferred;
            transfer = TransferState.ProfileEncoded;
            range = NumericRange.Normalized;
            gamutPolicy = !cal.DisplayReferredStage2
                ? "legacy v1 ACEScg primaries / selected transfer; print LUT ignored"
                : hasPrintLut
                    ? "print-LUT v1 primaries-only exit"
                    : "legacy explicit gamut policy";
            mismatch = actual.Identity != requested.Identity;
        }

        var encoding = new CharacterizedPixelEncoding(
            actual,
            reference,
            transfer,
            range);
        var recipe = new OutputRecipe(
            ColorPipelineVersion.LegacyV1,
            requested,
            RenderingIntent.RelativeColorimetric,
            blackPointCompensation: false,
            gamutPolicy,
            effectivePrintLut,
            mismatch);
        return new RenderedFrame(
            pixels,
            encoding,
            recipe,
            new RenderFingerprint.Unavailable(
                FingerprintUnavailableReason.LegacyPipelineHasNoVersionedRecipe));
    }

    private static RenderedFrame DescribeManagedPixels(ImageBuffer pixels, FrameParams cal)
    {
        ColorProfileRef requested;
        CharacterizedPixelEncoding encoding;
        string gamutPolicy;
        string effectivePrintLut = string.Empty;

        if (cal.OutputIntent == OutputIntent.None)
        {
            requested = BuiltInColorProfiles.LinearAcesCg(ProfileRole.Output);
            encoding = new CharacterizedPixelEncoding(
                requested,
                ColorReference.SceneReferred,
                TransferState.LinearInProfilePrimaries,
                NumericRange.Extended);
            gamutPolicy = "none (scene-linear ACEScg)";
        }
        else
        {
            ColorSpaceDef selected = cal.ResolvedOutputSpace;
            requested = BuiltInColorProfiles.For(selected, ProfileRole.Output);
            OutputTarget target = cal.ResolvedOutputTarget;

            // The same question the render asked, answered by the same function, so the recipe
            // can never claim a cube the render skipped or omit one it ran (D-033). A cube from a
            // file is recorded by what it CONTAINED, not where it was: a path is machine-local and
            // would put a non-portable token into a fingerprint meant to be reproducible.
            (CubeLut Lut, LutContract Contract)? applied = ColorPipeline.PrintLutFor(cal, target);
            if (applied is { } lutUse)
            {
                effectivePrintLut = PrintLuts.IsBuiltin(cal.PrintLut)
                    ? cal.PrintLut!.ToLowerInvariant()
                    : "sha256:" + lutUse.Lut.ContentIdentity;
            }

            if (target.IsExtended)
            {
                // The pixels are LINEAR in the canonical carrier's primaries, so they must be
                // tagged with the carrier's profile and not with the roll's display-referred
                // output selection — an sRGB or Adobe RGB profile asserts a TRC these numbers do
                // not carry, which is exactly the "relabel without converting" failure D-003
                // exists to prevent. The encoding model already had every term for this; it is
                // how OutputIntent.None describes scene-linear ACEScg.
                //
                // An HDR LUT is the rendering (D-033); an SDR print stock is its colour with the
                // analytic family's tone (D-034). Either way the recipe says so, contract
                // included, because the contract changes the pixels.
                requested = BuiltInColorProfiles.LinearExtendedSrgb(ProfileRole.Output);
                encoding = new CharacterizedPixelEncoding(
                    requested,
                    ColorReference.SceneReferred,
                    TransferState.LinearInProfilePrimaries,
                    NumericRange.Extended);
                gamutPolicy = cal.IsPositiveFilm ? "positive RAW viewing map with a luminance toe and highlight roll-off" : applied switch
                {
                    { Contract.IsExtendedOutput: true } hdrLut =>
                        $"print-LUT {hdrLut.Contract} -> PQ decoded at {OutputTarget.ReferenceWhiteNits:0} nits = 1.0, BT.2020 -> carrier unclamped, bounded at {target.HighlightHeadroom:0.###}× diffuse white",
                    { } print =>
                        $"print-LUT {print.Contract} colour x analytic luminance ratio (D-034), shoulder to {target.HighlightHeadroom:0.###}× diffuse white",
                    _ => $"scene-referred extended, unclamped primaries, shoulder to {target.HighlightHeadroom:0.###}× diffuse white",
                };
            }
            else
            {
                gamutPolicy = applied is { } sdrLut
                    ? $"print-LUT {sdrLut.Contract} native {ColorPipeline.NativeSpaceOf(sdrLut.Contract.Output).Name} -> exact output ICC (relative colorimetric, BPC off)"
                    : "managed exact built-in output profile";
                encoding = new CharacterizedPixelEncoding(
                    requested,
                    ColorReference.DisplayReferred,
                    TransferState.ProfileEncoded,
                    NumericRange.Normalized);
            }
        }

        var recipe = new OutputRecipe(
            ColorPipelineVersion.ManagedV2,
            requested,
            RenderingIntent.RelativeColorimetric,
            blackPointCompensation: false,
            gamutPolicy,
            effectivePrintLut,
            pixelProfileMismatch: false);
        return new RenderedFrame(
            pixels,
            encoding,
            recipe,
            () => RenderFingerprint.ComputeManaged(pixels, encoding, recipe));
    }

    /// <summary>
    /// Explicit versioned render boundary. LegacyV1 delegates to the frozen overload above and
    /// never touches the supplied CMM. ManagedV2 converts a print-film look from its declared
    /// native Rec709 encoding to the exact selected profile before Stage 2, so every adjustment
    /// operates in the encoding its controls declare. No process-wide CMM is consulted or created.
    /// </summary>
    public static RenderedFrame Render(
        WorkingFrame source,
        FrameParams cal,
        ColorPipelineVersion pipelineVersion,
        IColorManagementEngine colorManagement)
    {
        if (pipelineVersion == ColorPipelineVersion.LegacyV1)
            return Render(source, cal);
        if (pipelineVersion != ColorPipelineVersion.ManagedV2)
            throw new ArgumentOutOfRangeException(nameof(pipelineVersion), pipelineVersion, "Unknown colour pipeline version.");

        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(cal);
        ArgumentNullException.ThrowIfNull(colorManagement);

        ImageBuffer pixels;

        if (cal.OutputIntent == OutputIntent.None)
        {
            pixels = ProcessFrame(source.Pixels, cal);
        }
        else
        {
            // Reuse every frozen operation through Stage 1 and geometry, stopping at the existing
            // OutputIntent.None gate. Managed step 4 then produces exact target-encoded pixels
            // before Stage 2. This is the intentional v2 migration of old implicit-false projects
            // whose legacy route either bypassed the cube or applied only a target TRC.
            FrameParams scene = cal.Clone();
            scene.OutputIntent = OutputIntent.None;
            // Fill belongs to the finished page, not to the photographed scene. Track it for
            // SDR too: white balance, LUTs and channel curves must never tint sprocket white.
            pixels = ProcessFrame(source.Pixels, scene, trackFill: true, out bool[]? fill);
            FinishManaged(pixels, fill, cal, colorManagement);
        }

        return DescribeRenderedPixels(pixels, cal, ColorPipelineVersion.ManagedV2);
    }

    /// <summary>Prepare the physical and geometric stage. No output look or creative controls
    /// are baked in. The caller must invalidate after any change to those upstream inputs.</summary>
    public static PreparedFilmFrame PrepareFilm(WorkingFrame source, FrameParams cal) =>
        PrepareFilm(source, cal, negative: null);

    /// <summary>Run inversion and geometry with the matching source's prepared negative.</summary>
    public static PreparedFilmFrame PrepareFilm(WorkingFrame source, FrameParams cal, PreparedNegativeFrame? negative)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(cal);
        FrameParams physical = cal.Clone();
        physical.OutputIntent = OutputIntent.None;
        ImageBuffer pixels = ProcessFrame(source.Pixels, physical, trackFill: true, out bool[]? fill, negative);
        return new(pixels, fill);
    }

    /// <summary>Finish a fixed preparation with output/creative parameters only. Upstream fields
    /// on <paramref name="cal"/> do not re-prepare the film; their compatibility is the caller's
    /// responsibility. The preparation is never mutated or exposed through returned pixels.</summary>
    public static RenderedFrame RenderPreparedFilm(PreparedFilmFrame prepared, FrameParams cal,
        ColorPipelineVersion version, IColorManagementEngine colorManagement)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        ArgumentNullException.ThrowIfNull(cal);
        ArgumentNullException.ThrowIfNull(colorManagement);
        if (version is not (ColorPipelineVersion.ManagedV2 or ColorPipelineVersion.LegacyV1))
            throw new ArgumentOutOfRangeException(nameof(version));
        ImageBuffer original = prepared.Pixels;
        var pixels = new ImageBuffer(original.Width, original.Height, (float[])original.Data.Clone())
            .InheritSourceFrom(original);
        if (cal.OutputIntent != OutputIntent.None)
        {
            if (version == ColorPipelineVersion.ManagedV2)
                FinishManaged(pixels, prepared.Fill, cal, colorManagement);
            else
            {
                FrameParams collapsed = Monochrome.Collapse(cal);
                Stage2.ApplyChain(pixels.Data, collapsed, collapsed.ResolvedOutputSpace, encodeExit: true, width: pixels.Width);
                if (prepared.Fill is not null) Sprocket.ApplyMask(pixels.Data, prepared.Fill);
            }
        }
        return DescribeRenderedPixels(pixels, cal, version);
    }

    /// <summary>Source corrections that are independent of the negative's density endpoints.</summary>
    public static PreparedNegativeFrame PrepareNegative(WorkingFrame source, FrameParams cal)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(cal);
        if (cal.IsPositiveFilm) throw new ArgumentException("A positive film uses its endpoints in source calibration.", nameof(cal));
        return PrepareInput(source.Pixels, Monochrome.Collapse(cal));
    }

    /// <summary>Finish a native-resolution patch from the same full-frame corrections as export.
    /// Orientation and crop only permute pixels. Straightening interpolates after inversion,
    /// so it still needs the full render. The preparation must match the source and calibration.</summary>
    public static RenderedRegion? RenderManagedNegativePatch(PreparedNegativeFrame negative, FrameParams cal,
        RegionRender.Roi roi, IColorManagementEngine colorManagement, CancellationToken ct = default,
        bool useDisplayTables = false)
    {
        ImageBuffer input = negative.Pixels;
        if (cal.IsPositiveFilm || cal.Rotation != 0 || cal.OutputIntent == OutputIntent.None
            || RegionRender.MetalPreviewGridFor(input, cal) is not { } grid) return null;

        var (requested, realised) = RegionRender.Realise(input.Width, input.Height, cal, roi);
        var rect = RegionRender.MixerBounds(input.Width, input.Height, cal, requested);
        int width = rect.X1 - rect.X0, height = rect.Y1 - rect.Y0;
        if ((long)width * height > RegionRender.MaxSourcePixels) return null;
        ct.ThrowIfCancellationRequested();
        if (useDisplayTables && RenderManagedNegativeDisplayRegion(negative, cal, grid, rect, ct) is { } display)
        {
            display = RegionRender.TrimMixerBorder(display, rect, requested);
            return new(DescribeRenderedPixels(display, cal, ColorPipelineVersion.ManagedV2), realised);
        }

        var patch = new ImageBuffer(width, height).InheritSourceFrom(input);
        bool[]? mask = negative.SprocketMask;
        bool[]? fill = mask is null ? null : new bool[width * height];
        for (int y = 0; y < height; y++)
        {
            ct.ThrowIfCancellationRequested();
            int src = grid.Origin + (rect.Y0 + y) * grid.StepY + rect.X0 * grid.StepX;
            int dst = y * width;
            if (grid.StepX == 1)
            {
                Array.Copy(input.Data, src * 3, patch.Data, dst * 3, width * 3);
                if (mask is not null) Array.Copy(mask, src, fill!, dst, width);
                continue;
            }
            for (int x = 0; x < width; x++, src += grid.StepX, dst++)
            {
                input.Data.AsSpan(src * 3, 3).CopyTo(patch.Data.AsSpan(dst * 3, 3));
                if (mask is not null) fill![dst] = mask[src];
            }
        }

        FrameParams physical = Monochrome.Collapse(cal);
        Inversion.InvertInPlace(patch, physical, physical.DecoupleChromaAmp, ResolveChromaMatrix(physical));
        if (fill is not null) Sprocket.ApplyMask(patch.Data, fill);
        ct.ThrowIfCancellationRequested();
        FinishManaged(patch, fill, cal, colorManagement);
        patch = RegionRender.TrimMixerBorder(patch, rect, requested);
        return new(DescribeRenderedPixels(patch, cal, ColorPipelineVersion.ManagedV2), realised);
    }

    /// <summary>Render the full managed SDR image from the same density-to-display tables
    /// as Metal. Orientation and crop only select samples, so the lookup can run directly
    /// on the displayed grid and skip two full-frame Cineon passes.</summary>
    public static RenderedFrame? RenderManagedNegativePreviewMaster(PreparedNegativeFrame negative, FrameParams cal,
        CancellationToken ct)
    {
        ImageBuffer input = negative.Pixels;
        if (cal.IsPositiveFilm || cal.OutputIntent == OutputIntent.None || cal.Rotation != 0
            || RegionRender.MetalPreviewGridFor(input, cal) is not { } grid)
            return null;
        var pixels = RenderManagedNegativeDisplayRegion(negative, cal, grid, (0, 0, grid.Width, grid.Height), ct);
        return pixels is null ? null : DescribeRenderedPixels(pixels, cal, ColorPipelineVersion.ManagedV2);
    }

    private static ImageBuffer? RenderManagedNegativeDisplayRegion(PreparedNegativeFrame negative, FrameParams cal,
        MetalPreviewGrid grid, (int X0, int Y0, int X1, int Y1) bounds, CancellationToken ct)
    {
        var target = cal.ResolvedOutputTarget;
        if (target.IsExtended || !string.IsNullOrWhiteSpace(cal.PrintLut) || !negative.FitsDensityTables
            || Inversion.BuildDisplayTables(Monochrome.Collapse(cal)) is not { } tables)
            return null;
        ct.ThrowIfCancellationRequested();
        ImageBuffer input = negative.Pixels;
        int width = bounds.X1 - bounds.X0, height = bounds.Y1 - bounds.Y0;
        var pixels = new ImageBuffer(width, height).InheritSourceFrom(input);
        pixels.SourceQuantisationStep = 0;
        bool[]? mask = negative.SprocketMask;
        bool[]? fill = mask is null ? null : new bool[pixels.PixelCount];
        float[] white = [1f];
        LogEncoding.ToCineon(white);
        ColorPipeline.CineonToDisplay(white);
        int origin = grid.Origin + bounds.Y0 * grid.StepY + bounds.X0 * grid.StepX;
        ParallelSweep.For(0, height, y =>
        {
            if (ct.IsCancellationRequested) return;
            int src = origin + y * grid.StepY;
            int dst = y * width;
            for (int x = 0; x < width; x++, src += grid.StepX, dst++)
            {
                int i = src * 3, j = dst * 3;
                if (mask is not null && mask[src])
                {
                    fill![dst] = true;
                    pixels.Data[j] = pixels.Data[j + 1] = pixels.Data[j + 2] = white[0];
                    continue;
                }
                pixels.Data[j] = tables[Inversion.ToIndex(input.Data[i])];
                pixels.Data[j + 1] = tables[Inversion.LutSize + Inversion.ToIndex(input.Data[i + 1])];
                pixels.Data[j + 2] = tables[2 * Inversion.LutSize + Inversion.ToIndex(input.Data[i + 2])];
            }
        });
        ct.ThrowIfCancellationRequested();
        OutputRender.Convert(pixels.Data, ColorPipeline.Working, target.Space, GamutMapping.Desaturate);
        OutputRender.Encode(pixels.Data, target.Space);
        ct.ThrowIfCancellationRequested();
        FinishManagedTarget(pixels, fill, cal, target, curvesPrepared: false);
        return pixels;
    }

    /// <summary>Prepare the shared input to managed curve edits. In SDR this includes light
    /// scaling, levels, contrast, highlights and shadows. HDR retains its linear target input.</summary>
    public static PreparedCurveFrame PrepareManagedCurves(PreparedFilmFrame film, FrameParams cal,
        IColorManagementEngine colorManagement)
    {
        ImageBuffer original = film.Pixels;
        var pixels = new ImageBuffer(original.Width, original.Height, (float[])original.Data.Clone())
            .InheritSourceFrom(original);
        OutputTarget target = cal.ResolvedOutputTarget;
        RenderManagedTarget(pixels, cal, target, colorManagement);
        if (!target.IsExtended) Stage2.PrepareManagedSdrCurves(pixels.Data, cal, target.Space);
        return new(pixels, film.Fill);
    }

    /// <summary>Finish a prepared managed render with the current curves and saturation.</summary>
    public static RenderedFrame RenderManagedCurves(PreparedCurveFrame prepared, FrameParams cal)
    {
        ImageBuffer original = prepared.Pixels;
        var pixels = new ImageBuffer(original.Width, original.Height, (float[])original.Data.Clone())
            .InheritSourceFrom(original);
        OutputTarget target = cal.ResolvedOutputTarget;
        FinishManagedTarget(pixels, prepared.Fill, cal, target, curvesPrepared: true);
        return DescribeRenderedPixels(pixels, cal, ColorPipelineVersion.ManagedV2);
    }

    /// <summary>Determine whether the managed SDR preview can use the resident Metal finish.</summary>
    public static bool CanTryManagedMetalPreview(PreparedFilmFrame film, FrameParams cal, int longEdge, bool reuseInput)
    {
        if (cal.OutputIntent == OutputIntent.None || cal.ResolvedOutputTarget.IsExtended
            || cal.ResolvedOutputSpace.Transfer != TransferFunction.SrgbPiecewise) return false;
        var pixels = film.Pixels;
        var (width, height) = Resample.LongEdgeSize(pixels.Width, pixels.Height, longEdge, allowUpscale: false);
        return GpuAcceleration.CanGradePreview(pixels, width, height, reuseInput, hsl: cal.HasHslAdjustments);
    }

    /// <summary>Apply the managed curves, saturation and HSL, then resize in linear light on Metal.
    /// Only the encoded preview is read back. Calibration checks it against the CPU rendition.</summary>
    public static bool TryRenderManagedMetalPreview(PreparedCurveFrame prepared, FrameParams cal, int longEdge,
        bool reuseInput, [NotNullWhen(true)] out RenderedFrame? preview, out (int W, int H) fullSize)
    {
        var source = prepared.Pixels;
        fullSize = (source.Width, source.Height);
        preview = null;
        var (width, height) = Resample.LongEdgeSize(source.Width, source.Height, longEdge, allowUpscale: false);
        ColorSpaceDef space = cal.ResolvedOutputSpace;
        if (cal.OutputIntent == OutputIntent.None || cal.ResolvedOutputTarget.IsExtended
            || space.Transfer != TransferFunction.SrgbPiecewise
            || !GpuAcceleration.CanGradePreview(source, width, height, reuseInput, hsl: cal.HasHslAdjustments)) return false;

        if (!PrepareMetalGrade(cal, space, prepared.Fill is not null, 0, out var curves, out var grade)) return false;

        float[] Cpu() => ResizeMetalReference(RenderManagedCurves(prepared, cal).Pixels, space, width, height);

        if (!GpuAcceleration.TryGradePreview(source, prepared.Fill, width, height, reuseInput, curves, grade, Cpu, out var resized))
            return false;
        preview = DescribeRenderedPixels(new ImageBuffer(width, height, resized).InheritSourceFrom(source),
            cal, ColorPipelineVersion.ManagedV2);
        return true;
    }

    /// <summary>Can the fit preview use the endpoint tables and fused managed SDR pass?</summary>
    public static bool CanTryMetalNegativePreview(WorkingFrame source, FrameParams cal, int longEdge)
    {
        if (cal.IsPositiveFilm || cal.OutputIntent == OutputIntent.None
            || cal.ResolvedOutputTarget.IsExtended || cal.ResolvedOutputSpace.Transfer != TransferFunction.SrgbPiecewise
            || !string.IsNullOrWhiteSpace(cal.PrintLut) || cal.Rotation != 0.0)
            return false;

        ImageBuffer pixels = source.Pixels;
        if (RegionRender.MetalPreviewGridFor(pixels, cal) is not { } grid) return false;
        var (width, height) = Resample.LongEdgeSize(grid.Width, grid.Height, longEdge, allowUpscale: false);
        return GpuAcceleration.CanGradePreview(pixels, width, height, reuseInput: true, grid, hsl: cal.HasHslAdjustments);
    }

    /// <summary>Invert the resident corrected negative, grade it and read back only the fit preview.</summary>
    public static bool TryRenderMetalNegativePreview(WorkingFrame source, PreparedNegativeFrame negative,
        FrameParams cal, IColorManagementEngine colorManagement, int longEdge, [NotNullWhen(true)] out RenderedFrame? preview)
    {
        preview = null;
        if (!CanTryMetalNegativePreview(source, cal, longEdge) || !negative.FitsDensityTables) return false;
        FrameParams physical = Monochrome.Collapse(cal);
        if (Inversion.BuildDisplayTables(physical) is not { } tables) return false;

        ImageBuffer input = negative.Pixels;
        if (RegionRender.MetalPreviewGridFor(input, cal) is not { } grid) return false;
        var (width, height) = Resample.LongEdgeSize(grid.Width, grid.Height, longEdge, allowUpscale: false);
        ColorSpaceDef space = cal.ResolvedOutputSpace;
        Stage2OpPlan plan = Stage2OpPlan.From(cal);
        bool beforeCurves = plan.LightScaling.HasAny || plan.DoLevels || plan.DoContrast;
        if (beforeCurves)
        {
            // Generate the separable light/levels/contrast map with the export operations.
            // Its input is the linear-light code addressed by the target's forward TRC.
            const int size = 65536;
            var samples = new float[3 * size];
            float[] forward = Srgb.ForwardLut;
            for (int i = 0; i < size; i++) samples[3*i] = samples[3*i+1] = samples[3*i+2] = forward[i];
            FrameParams separable = cal.Clone();
            separable.Highlights = separable.Shadows = 0.0;
            Stage2.PrepareManagedSdrCurves(samples, separable, space);
            Array.Resize(ref tables, 6 * size);
            for (int i = 0; i < size; i++)
            {
                tables[3*size + i] = samples[3*i];
                tables[4*size + i] = samples[3*i+1];
                tables[5*size + i] = samples[3*i+2];
            }
        }
        int flags = 128 | (beforeCurves ? 256 : 0) | (plan.DoHighlightsShadows ? 512 : 0);
        if (!PrepareMetalGrade(cal, space, negative.SprocketMask is not null, flags,
            out var curves, out var grade)) return false;

        float[] negativeGrade = [.. ColorSpaces.Convert(ColorPipeline.Working, space).Cast<double>().Select(v => (float)v),
            plan.ShadowAmount, plan.ShadowGamma, plan.HighlightAmount, plan.HighlightGamma];
        float[] Cpu()
        {
            // This preparation belongs only to calibration. Its inverted pixels are private,
            // so the export finish and resize may consume them without a second full copy.
            var film = PrepareFilm(source, cal, negative);
            FinishManaged(film.Pixels, film.Fill, cal, colorManagement);
            return ResizeMetalReference(film.Pixels, space, width, height);
        }

        if (!GpuAcceleration.TryNegativePreview(input, negative.SprocketMask, width, height, grid, curves, grade, tables, negativeGrade, Cpu,
            out var resized)) return false;
        preview = DescribeRenderedPixels(new ImageBuffer(width, height, resized).InheritSourceFrom(input),
            cal, ColorPipelineVersion.ManagedV2);
        return true;
    }

    private static bool PrepareMetalGrade(FrameParams cal, ColorSpaceDef space, bool fill, int flags,
        out float[] curves, out MetalPreviewGrade grade)
    {
        Stage2OpPlan plan = Stage2OpPlan.From(cal);
        Stage2Luma luma = Stage2Luma.For(space);
        const int curveLength = Stage2CurveLut.Size * 4;
        bool hsl = cal.HasHslAdjustments;
        curves = new float[curveLength + (hsl ? HslMixer.TableLength : 0)];
        flags |= (plan.PreserveHue ? 16 : 0) | (plan.DoSaturation ? 32 : 0) | (fill ? 64 : 0);
        float[]?[] tables = [plan.LutM, plan.LutR, plan.LutG, plan.LutB];
        for (int i = 0; i < tables.Length; i++)
        {
            if (tables[i] is not { } table) continue;
            flags |= 1 << i;
            table.CopyTo(curves, i * Stage2CurveLut.Size);
        }
        if (hsl)
        {
            flags |= MetalPreviewGrade.HslFlag;
            HslMixer.WritePreviewTable(cal.Hsl, space, curves.AsSpan(curveLength));
        }
        grade = new MetalPreviewGrade(flags, luma.R, luma.G, luma.B, plan.SaturationFactor);
        return float.IsFinite(plan.SaturationFactor) && Array.TrueForAll(curves, float.IsFinite);
    }

    private static float[] ResizeMetalReference(ImageBuffer reference, ColorSpaceDef space, int width, int height)
    {
        OutputRender.Decode(reference.Data, space);
        float[] result = Resample.ResizeOnCpu(reference, width, height);
        OutputRender.Encode(result, space);
        return result;
    }

    private static void FinishManaged(ImageBuffer pixels, bool[]? fill, FrameParams cal,
        IColorManagementEngine colorManagement)
    {
        OutputTarget target = cal.ResolvedOutputTarget;
        RenderManagedTarget(pixels, cal, target, colorManagement);
        FinishManagedTarget(pixels, fill, cal, target, curvesPrepared: false);
    }

    private static void RenderManagedTarget(ImageBuffer pixels, FrameParams cal, OutputTarget target,
        IColorManagementEngine colorManagement) =>
        ColorPipeline.ToOutputTargetFor(pixels.Data, cal, target, ColorPipelineVersion.ManagedV2, colorManagement);

    private static void FinishManagedTarget(ImageBuffer pixels, bool[]? fill, FrameParams cal, OutputTarget target,
        bool curvesPrepared)
    {
        if (target.IsExtended)
        {
            Stage2.ApplyManagedToExtendedTarget(pixels.Data, cal, target.HighlightHeadroom, pixels.Width);
            HighlightRolloff.BoundAbove(pixels.Data, target.HighlightHeadroom);
        }
        else if (curvesPrepared)
        {
            Stage2.ApplyPreparedManagedSdrCurves(pixels.Data, cal, target.Space, pixels.Width, fill);
        }
        else
        {
            Stage2.ApplyManagedAfterTargetEncoding(pixels.Data, cal, target.Space, pixels.Width, fill);
        }
        // Geometry and negative-mask fill are layout white; slides never create a brightness mask.
        if (fill is not null) Sprocket.ApplyMask(pixels.Data, fill);
    }

    /// <summary>
    /// Which chroma matrix the inversion should use.
    ///
    /// Path A wins when present: its matrix is solved for that roll's own narrow-band light
    /// source, so it describes a real measurement of THIS setup, where the C-41 matrix describes
    /// the process in general. They occupy the same slot in the inversion and must not stack.
    /// </summary>
    public static double[,]? ResolveChromaMatrix(FrameParams cal) =>
        cal.DecoupleChromaMatrix ?? (cal.UseC41Crosstalk ? C41Crosstalk.Direction : null);

    /// <summary>Run Stage 1 and, for BASIC intent, the sRGB exit TRC.</summary>
    public static ImageBuffer ProcessFrame(ImageBuffer img, FrameParams cal)
        => ProcessFrame(img, cal, trackFill: cal.OutputIntent == OutputIntent.Basic, out _);

    /// <summary>
    /// <see cref="ProcessFrame(ImageBuffer, FrameParams)"/>, optionally reporting which OUTPUT
    /// pixels are fill rather than picture: the sprocket/light-board mask and the corners the
    /// straighten rotation uncovers, both carried through the same orientation → rotation → crop
    /// the pixels go through. Null when not tracked or when the frame has neither.
    ///
    /// A pixel the rotation's bilinear blends with fill counts as fill: in the linear domain the
    /// fill is far above every picture value, so any share of it dominates the blend.
    /// </summary>
    private static ImageBuffer ProcessFrame(ImageBuffer img, FrameParams cal, bool trackFill, out bool[]? fill,
        PreparedNegativeFrame? negative = null)
    {
        fill = null;
        cal = Monochrome.Collapse(cal);
        var input = negative ?? PrepareInput(img, cal);
        ImageBuffer src = input.Pixels;
        bool[]? sprocketMask = input.SprocketMask;
        double[]? chromaAmp = cal.IsPositiveFilm ? null : cal.DecoupleChromaAmp;
        double[,]? chromaMatrix = cal.IsPositiveFilm ? null : ResolveChromaMatrix(cal);
        // Pre-inversion corrections already own this buffer when they copied or resampled
        // the source. Density inversion reads and writes only the current RGB triplet.
        ImageBuffer result = cal.IsPositiveFilm ? src
            : negative is not null || ReferenceEquals(src, img) ? Inversion.Invert(src, cal, chromaAmp, chromaMatrix)
            : Inversion.InvertInPlace(src, cal, chromaAmp, chromaMatrix);
        if (negative is not null && !ReferenceEquals(src, img))
        {
            result.InheritSourceFrom(src);
            result.SourceQuantisationStep = 0;
        }

        // Apply sprocket mask after inversion + black floor: fill masked pixels white.
        if (sprocketMask != null)
            Sprocket.ApplyMask(result.Data, sprocketMask);

        // ── Geometry (export path): orientation → straighten → crop ───────────
        if (cal.QuarterTurns != 0 || cal.FlipH || cal.FlipV)
            result = Geometry.ApplyOrientation(result, cal.QuarterTurns, cal.FlipH, cal.FlipV);
        if (cal.Rotation != 0.0)
            result = Geometry.ApplyRotation(result, cal.Rotation);
        if (cal.CropRect != null)
            result = Geometry.ApplyCrop(result, cal.CropRect.Value);

        if (trackFill && (sprocketMask != null || cal.Rotation != 0.0))
            fill = MapFillThroughGeometry(sprocketMask, src.Width, src.Height, cal);


        // ── Output intent gate ────────────────────────────────────────────────
        if (cal.OutputIntent == OutputIntent.None)
            return result;

        // ── Step 4 + Stage 2 (BASIC) ──────────────────────────────────────────────
        //    Stage2.ApplyChain performs the step-4 conversion (ACEScg → the roll's output
        //    space, primaries and gamma together) and then runs WB → exposure → levels →
        //    contrast → hi/sh → curves → saturation IN that space, as one fused pass.
        //    The result is display-encoded in cal.ResolvedOutputSpace — which is what both
        //    the preview and the exported file use, so the two agree by construction.
        Stage2.ApplyChain(result.Data, cal, cal.ResolvedOutputSpace, encodeExit: true, width: result.Width);
        if (fill is not null) Sprocket.ApplyMask(result.Data, fill);
        return result;
    }

    private static PreparedNegativeFrame PrepareInput(ImageBuffer img, FrameParams cal)
    {
        // ── Pre-inversion linear-domain corrections (distortion → vignette) ───────
        // Order mirrors pipeline.py: (lensfun) → distortion → (lcc) → vignette → (decouple).
        //
        // THE CALLER'S BUFFER IS NEVER WRITTEN. Every op here except distortion is in-place and
        // so needs a private copy; distortion is not, and that distinction is what decides
        // whether a copy is made at all.
        //
        // It used to clone unconditionally, up front, before asking which ops were active. When
        // distortion was one of them the clone was pure waste: ApplyDistortion resamples OUT OF
        // PLACE — it has to, since a distortion reads source pixels a corrected pixel has already
        // overwritten — so it allocates its own output and the freshly cloned input is read once
        // and dropped. On a 24 MP frame that is a 288 MB allocation plus a full memcpy, thrown
        // away microseconds later, and the export path pays it per frame.
        //
        // So: run distortion FIRST, off the caller's buffer, and let its output be the working
        // copy the in-place ops then need. Clone only when distortion is inactive and an
        // in-place op still has to write somewhere private.
        ImageBuffer src = img;
        if (cal.DustEnabled && cal.AutomaticDustMask is { } automatic)
        {
            src = new ImageBuffer(img.Width, img.Height, (float[])img.Data.Clone()).InheritSourceFrom(img);
            automatic.Repair(src, src.Width, src.Height);
        }

        bool embedded = cal.EmbeddedLens is { IsUsable: true };
        bool lensfun = !embedded && LensfunCorrections.IsActive(cal);
        if (embedded) src = EmbeddedLensCorrections.Apply(src, cal);
        else if (lensfun) src = LensfunCorrections.Apply(src, cal);
        if (cal.DistortionK1 != 0.0)
            src = LensCorrections.ApplyDistortion(src, cal.DistortionK1);

        // Every remaining pre-inversion op writes src.Data IN PLACE, so all of them have to be
        // counted here — including the input-primaries transform further below, which is applied
        // to the same buffer. It is null on every roll today (nothing sets it) but a project file
        // can carry one, and leaving it out of this set would let it write through to the
        // caller's buffer on the one configuration that reaches it.
        double[,]? inputMatrix = InputTransform.ToWorking(cal.InputPrimaries, cal.InputWhitePoint);
        bool inPlaceOps = cal.LccFlatField != null || cal.VignetteAmount != 0.0
                          || (cal.DustEnabled && cal.DustSpots.Count > 0)
                          || cal.DecoupleMatrix != null || inputMatrix != null || cal.Monochrome || cal.IsPositiveFilm
                          || (cal.IsPositiveFilm && cal.PositiveCameraToWorking is not null);
        if (inPlaceOps && ReferenceEquals(src, img))
            src = new ImageBuffer(img.Width, img.Height, (float[])img.Data.Clone())
                      .InheritSourceFrom(img);

        if (inPlaceOps)
        {
            if (cal.LccFlatField != null && !lensfun && !embedded)
                Lcc.Apply(src.Data, src.Width, src.Height, cal.LccFlatField);
            if (cal.VignetteAmount != 0.0)
                LensCorrections.ApplyVignette(src.Data, src.Width, src.Height,
                                              cal.VignetteAmount, cal.VignetteFalloff);
            if (cal.DustEnabled && cal.DustSpots.Count > 0)
                DustRemoval.Apply(src, cal.DustSpots);
        }

        // Sprocket/light-board mask — detected on the raw negative BEFORE decouple
        // (the neutral over-bright board would otherwise skew the chroma statistic).
        bool[]? sprocketMask = null;
        if (!cal.IsPositiveFilm && cal.SprocketEnabled && cal.SprocketThreshold is double thr)
            sprocketMask = Sprocket.MakeMask(src.Data, src.PixelCount, (float)thr);

        // ── Input colour space: declared primaries → WORKING (ACEScg), on the NEGATIVE ──
        // Before the inversion, because that is where t_base and the rest of Stage 1 are
        // calibrated; and before decouple, because decouple's matrix is solved in this space.
        //
        // Skipped entirely when InputPrimaries is null, which is every roll today — nothing
        // sets it. A profiled scanner TIFF is already carried into the working space by
        // IccRead.ReadMatrix at load; RAW and unprofiled TIFF are not, and are treated as
        // working-space data without being converted. That gap does not affect the density
        // inversion (which is self-referential through t_base) but it does affect step 4.
        if (cal.IsPositiveFilm) PositiveFilmCalibration.Apply(src.Data, cal);

        if (inputMatrix != null)
            InputTransform.Apply(src.Data, inputMatrix);

        // ── Path A: RGB-light decoupling (linear domain, after vignette) ──────────
        // Only applies to C-41 negative rolls; positive film (E-6) does not use C-41 dye decoupling.
        if (cal.DecoupleMatrix != null && !cal.IsPositiveFilm)
            Decouple.Apply(src.Data, cal.DecoupleMatrix, cal.DecoupleMode);

        // ── Stage 1: density inversion (chroma_amp / chroma_matrix from decouple) ─
        //
        // NO BLACK-POINT NORMALISATION. Stage 1 used to end by mapping the sampled film base to
        // linear zero — (v - floor)/(1 - floor) — so that the base came out pure black. That was
        // Stage 1 deciding, on the display rendering's behalf, that a calibrated film base is
        // black. In the Cineon workflow it is not: the base lands on code 95, which reads as a
        // GREY, and it only becomes black when a display transform takes it there. Normalising
        // here forced the two exits to disagree — pass-through rendered the base at 0 while a
        // print-film cube rendered code 95 as its own toe — and the only lever a user had to
        // reconcile them was D_min, which is calibration, not rendering.
        //
        // So Stage 1 now stops at 10^D_adj and both exits go through the same Cineon encoding.
        // ── Black and white: one silver image, folded out of three samples ───────
        // After every linear-domain correction (they are per-channel operations on what the sensor
        // saw) and before the density conversion (which is where three channels would start being
        // read as three dye layers). See Monochrome.
        if (cal.Monochrome) Monochrome.FoldInPlace(src.Data);

        return new(src, sprocketMask, ownsPixels: !ReferenceEquals(src, img));
    }

    /// <summary>
    /// The fill mask in OUTPUT coordinates. The mask is known on the source grid; the picture
    /// then goes through the geometry ops, so the mask goes through the very same ops — as a
    /// 1.0/0.0 image, with the rotation's own fill so its corners are counted — rather than
    /// through a second, hand-kept copy of their arithmetic. Any non-zero share of fill after the
    /// rotation's bilinear marks the pixel; see the tracking overload of <c>ProcessFrame</c>.
    /// </summary>
    private static bool[] MapFillThroughGeometry(bool[]? sprocketMask, int width, int height, FrameParams cal)
    {
        var mask = new ImageBuffer(width, height);
        if (sprocketMask != null)
            Sprocket.ApplyMask(mask.Data, sprocketMask);

        if (cal.QuarterTurns != 0 || cal.FlipH || cal.FlipV)
            mask = Geometry.ApplyOrientation(mask, cal.QuarterTurns, cal.FlipH, cal.FlipV);
        if (cal.Rotation != 0.0)
            mask = Geometry.ApplyRotation(mask, cal.Rotation, fill: 1.0f);
        if (cal.CropRect != null)
            mask = Geometry.ApplyCrop(mask, cal.CropRect.Value);

        var fill = new bool[mask.PixelCount];
        float[] data = mask.Data;
        ParallelSweep.Over(fill.Length, (from, to) =>
        {
            for (int p = from; p < to; p++)
                fill[p] = data[p * 3] > 0.0f;
        });
        return fill;
    }
}

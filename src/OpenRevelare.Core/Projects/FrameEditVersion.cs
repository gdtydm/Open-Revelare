namespace OpenRevelare.Core;

/// <summary>A named snapshot or an automatic history entry for one frame.</summary>
public sealed record FrameEditVersion(string? Name, DateTimeOffset CreatedAt, FrameParams Params)
{
    public static FrameEditVersion Capture(string? name, DateTimeOffset createdAt, FrameParams source)
    {
        var state = new FrameParams { SplitCell = source.SplitCell, IsSplitFrame = source.IsSplitFrame,
            IsPositiveFilm = source.IsPositiveFilm, Monochrome = source.Monochrome };
        CopyEdits(source, state);
        return new FrameEditVersion(name, createdAt, state);
    }

    public bool CanRestoreTo(FrameParams target) =>
        (Params.IsSplitFrame, Params.SplitCell, Params.IsPositiveFilm, Params.Monochrome) ==
        (target.IsSplitFrame, target.SplitCell, target.IsPositiveFilm, target.Monochrome);

    public FrameParams RestoreTo(FrameParams target)
    {
        if (!CanRestoreTo(target))
            throw new InvalidOperationException("The saved frame layout or film type has changed.");
        var result = target.Clone();
        CopyEdits(Params, result);
        return result;
    }

    private static void CopyEdits(FrameParams source, FrameParams target)
    {
        target.TBase = (double[])source.TBase.Clone();
        target.DMinPerChannel = (double[])source.DMinPerChannel.Clone();
        target.DMaxPerChannel = (double[])source.DMaxPerChannel.Clone();
        target.ChromaChannelScale = (double[])source.ChromaChannelScale.Clone();
        target.PositiveCalibrated = source.PositiveCalibrated;
        target.PositiveWhiteReferenceSet = source.PositiveWhiteReferenceSet;
        target.PositiveBlackReferenceSet = source.PositiveBlackReferenceSet;
        target.EmbeddedLens = source.EmbeddedLens?.Copy();
        target.Lensfun = source.Lensfun;
        target.LensfunEnabled = source.LensfunEnabled;
        target.LensCorrectionDiagnostic = source.LensCorrectionDiagnostic;
        target.LensCorrectionOrigin = source.LensCorrectionOrigin;
        target.LensCorrectionHasVignette = source.LensCorrectionHasVignette;
        target.DistortionK1 = source.DistortionK1;
        target.VignetteAmount = source.VignetteAmount;
        target.VignetteFalloff = source.VignetteFalloff;
        target.SprocketEnabled = source.SprocketEnabled;
        target.SprocketThreshold = source.SprocketThreshold;
        target.DustEnabled = source.DustEnabled;
        target.DustSpots = new(source.DustSpots);
        target.AutomaticDustMask = source.AutomaticDustMask;
        target.CropRect = source.CropRect;
        target.AutoCropReviewReason = source.AutoCropReviewReason;
        target.AutoCropRecovery = source.AutoCropRecovery;
        target.Rotation = source.Rotation;
        target.QuarterTurns = source.QuarterTurns;
        target.FlipH = source.FlipH;
        target.FlipV = source.FlipV;
        CopyScene(source, target);
    }

    public static void CopyScene(FrameParams source, FrameParams target,
        bool whiteBalance = true, bool exposure = true, bool tone = true, bool curves = true)
    {
        var modules = FinishingModule.None;
        if (whiteBalance) modules |= FinishingModule.WhiteBalance;
        if (exposure) modules |= FinishingModule.Exposure;
        if (tone) modules |= FinishingModule.Tone | FinishingModule.Contrast | FinishingModule.Saturation | FinishingModule.Hsl;
        if (curves) modules |= FinishingModule.Curves;
        target.BypassedFinishingModules = (target.BypassedFinishingModules & ~modules) | (source.BypassedFinishingModules & modules);
        if (whiteBalance) target.WbGains = (double[])source.WbGains.Clone();
        if (exposure) target.ExposureEv = source.ExposureEv;
        if (tone)
        {
            target.BlackPoint = source.BlackPoint;
            target.WhitePoint = source.WhitePoint;
            target.Contrast = source.Contrast;
            target.Highlights = source.Highlights;
            target.Shadows = source.Shadows;
            target.Saturation = source.Saturation;
            target.Hsl = source.Hsl;
        }
        if (curves)
        {
            target.CurvePointsM = new(source.CurvePointsM);
            target.CurvePointsR = new(source.CurvePointsR);
            target.CurvePointsG = new(source.CurvePointsG);
            target.CurvePointsB = new(source.CurvePointsB);
            target.CurvePreserveHue = source.CurvePreserveHue;
            target.CurveHasEndpoints = source.CurveHasEndpoints;
        }
    }

    public static bool SameEdits(FrameParams left, FrameParams right) =>
        (left.IsSplitFrame, left.SplitCell, left.IsPositiveFilm, left.Monochrome,
            left.PositiveCalibrated, left.PositiveWhiteReferenceSet, left.PositiveBlackReferenceSet) ==
        (right.IsSplitFrame, right.SplitCell, right.IsPositiveFilm, right.Monochrome,
            right.PositiveCalibrated, right.PositiveWhiteReferenceSet, right.PositiveBlackReferenceSet)
        && left.TBase.SequenceEqual(right.TBase)
        && left.DMinPerChannel.SequenceEqual(right.DMinPerChannel)
        && left.DMaxPerChannel.SequenceEqual(right.DMaxPerChannel)
        && left.ChromaChannelScale.SequenceEqual(right.ChromaChannelScale)
        && (left.DistortionK1, left.VignetteAmount, left.VignetteFalloff, left.LensfunEnabled,
            left.LensCorrectionDiagnostic, left.LensCorrectionOrigin, left.LensCorrectionHasVignette) ==
           (right.DistortionK1, right.VignetteAmount, right.VignetteFalloff, right.LensfunEnabled,
            right.LensCorrectionDiagnostic, right.LensCorrectionOrigin, right.LensCorrectionHasVignette)
        && left.Lensfun == right.Lensfun && SameEmbeddedLens(left.EmbeddedLens, right.EmbeddedLens)
        && (left.SprocketEnabled, left.SprocketThreshold, left.DustEnabled) ==
           (right.SprocketEnabled, right.SprocketThreshold, right.DustEnabled)
        && left.DustSpots.SequenceEqual(right.DustSpots)
        && MaskKey(left.AutomaticDustMask) == MaskKey(right.AutomaticDustMask)
        && (left.CropRect, left.AutoCropReviewReason, left.AutoCropRecovery, left.Rotation,
            left.QuarterTurns, left.FlipH, left.FlipV) ==
           (right.CropRect, right.AutoCropReviewReason, right.AutoCropRecovery, right.Rotation,
            right.QuarterTurns, right.FlipH, right.FlipV)
        && (left.ExposureEv, left.BlackPoint, left.WhitePoint, left.Contrast, left.Highlights,
            left.Shadows, left.Saturation, left.CurvePreserveHue, left.CurveHasEndpoints) ==
           (right.ExposureEv, right.BlackPoint, right.WhitePoint, right.Contrast, right.Highlights,
            right.Shadows, right.Saturation, right.CurvePreserveHue, right.CurveHasEndpoints)
        && left.Hsl == right.Hsl && left.BypassedFinishingModules == right.BypassedFinishingModules
        && left.WbGains.SequenceEqual(right.WbGains)
        && left.CurvePointsM.SequenceEqual(right.CurvePointsM)
        && left.CurvePointsR.SequenceEqual(right.CurvePointsR)
        && left.CurvePointsG.SequenceEqual(right.CurvePointsG)
        && left.CurvePointsB.SequenceEqual(right.CurvePointsB);

    public static (string Hash, int Width, int Height, (double, double, double, double) Bounds)?
        MaskKey(DustMask? mask) => mask is null ? null : (mask.ContentHash, mask.Width, mask.Height, mask.Bounds);

    public static bool SameEmbeddedLens(EmbeddedLensCalibration? left, EmbeddedLensCalibration? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null) return false;
        static bool Same(double[]? a, double[]? b) =>
            a is null ? b is null : b is not null && a.SequenceEqual(b);

        return (left.Source, left.CenterX, left.CenterY, left.VignetteCenterX, left.VignetteCenterY) ==
               (right.Source, right.CenterX, right.CenterY, right.VignetteCenterX, right.VignetteCenterY)
            && Same(left.DistortionKnots, right.DistortionKnots)
            && Same(left.VignetteKnots, right.VignetteKnots)
            && Same(left.VignettePolynomial, right.VignettePolynomial)
            && (left.Warp is null ? right.Warp is null :
                right.Warp is not null && left.Warp.Length == right.Warp.Length
                && left.Warp.Zip(right.Warp).All(pair => Same(pair.First, pair.Second)));
    }
}

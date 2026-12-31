namespace OpenRevelare.Core;

internal static class FilmBaseRollEstimator
{
    /// <summary>
    /// Film base from a thin BARE-BASE SLIVER at the frame's edge, on a scan with no light board
    /// and no blocking card — the case both other estimators miss.
    ///
    /// A scan trimmed close to the picture can still include a millimetre of unexposed rebate
    /// along one or two edges. That sliver is the real film base and it is the brightest thing on
    /// the negative, but it is far too small for a percentile to find: measured on 图像 001a it is
    /// 0.74% of the frame, so the 99.99th percentile used by <see cref="EstimateTBaseFromRoll"/>'s
    /// no-board branch lands inside it only by accident and the 99th lands in picture highlights.
    /// The returned base then comes back roughly 2.5× too dense (0.43, 0.29, 0.17 against a true
    /// 0.20, 0.12, 0.06), which propagates into every density downstream.
    ///
    /// <see cref="EstimateTBaseByMode"/> cannot help either: it needs a board cut to bound the
    /// base from above, and refuses without one for the reason given in its own remarks.
    ///
    /// Look for a separated bright cluster with an extended, stable edge and an abrupt
    /// transition into the picture. Neither the film dye nor the scanner's channel order
    /// is known in advance. A failed geometry test leaves the content fallback available.
    /// </summary>
    /// <param name="image">Frame to measure, in the raw luma domain.</param>
    /// <param name="valueImage">Optional post-decouple buffer supplying the averaged VALUES while
    /// <paramref name="image"/> supplies the luma. Same split as the other estimators.</param>
    /// <param name="upperLumaCut">Optional raw board cutoff, inclusive.</param>
    /// <param name="scratch">Reusable luma storage for sequential roll analysis.</param>
    internal static double[]? EstimateTBaseFromEdgeSliver(ImageBuffer image,
                                                        ImageBuffer? valueImage = null,
                                                        double? upperLumaCut = null,
                                                        double[]? scratch = null)
    {
        const int Bins = 256;
        // The sliver is small by definition; anything larger is a region of the picture.
        const double MaxShare = 0.08;
        // …but it must be more than dust, or a hot pixel cluster would qualify.
        const double MinShare = 0.0005;
        // Share of the cluster that has to lie in the border band.
        const double MinEdgeShare = 0.70;
        // Width of that band, per side.
        const double EdgeBand = 0.10;

        int w = image.Width, h = image.Height, n = w * h;
        if (n < 400) return null;

        ImageBuffer values = valueImage ?? image;
        if (values.PixelCount != n) values = image;
        float[] s = image.Data, v = values.Data;

        var luma = scratch ?? GC.AllocateUninitializedArray<double>(n);
        var hist = new int[Bins];
        for (int p = 0; p < n; p++)
        {
            int i = p * 3;
            double l = ((double)s[i] + s[i + 1] + s[i + 2]) / 3.0;
            luma[p] = l;
            // Exclude the surround in raw coordinates, even with a corrected value image.
            if (upperLumaCut is not double upper || l <= upper)
                hist[Math.Clamp((int)(l * Bins), 0, Bins - 1)]++;
        }

        // Walk down from the top for the first populated bin, then keep walking while the
        // histogram is still falling away from that cluster. Where it turns back up, the cluster
        // has ended and the picture below has begun — that turning point is the cut.
        double[]? sliver = TryExtractNarrowEdgeSliver(
            luma, hist, v, w, h, n, upperLumaCut, MinShare, MaxShare, MinEdgeShare, EdgeBand);
        if (sliver is not null) return sliver;

        // When no board cut was detected (e.g. a 120 copy-stand negative whose bare margins cover
        // >8% of the frame, or one with a razor-thin graded light-leak slit that Sprocket missed),
        // the narrow-sliver top walk either exceeds MaxShare or catches only the tiny leak tip.
        // Look for a broad, spatially validated bare-rebate mode concentrated in the outer border
        // at the bright ceiling of the central picture.
        if (upperLumaCut is null)
            return EstimateTBaseFromBorderMode(luma, v, w, h);

        return null;
    }

    // Probe up to 64 cross-sections per side. A compact highlight can sit entirely in
    // the border band, but a rebate runs along the edge at a fairly steady depth.
    // Check RGB against the candidate itself, symmetrically under channel permutation.
    private static bool HasStableMargin(double[] luma, float[] values, int w, int h,
        int bx, int by, double low, double high, double r, double g, double b)
    {
        const double RelativeTolerance = 0.12;
        double limit = RelativeTolerance * RelativeTolerance * (r * r + g * g + b * b);
        int step = Math.Max(1, Math.Min(w, h) / 400);

        bool Matches(int p)
        {
            int i = p * 3;
            double dr = values[i] - r, dg = values[i + 1] - g, db = values[i + 2] - b;
            return dr * dr + dg * dg + db * db <= limit;
        }

        bool Along(int origin, int across, int inward, int length, int depth)
        {
            int probes = Math.Min(64, length);
            int required = Math.Max(4, (probes + 3) / 4);
            int support = 0, lastDepth = -1, lastProbe = -1;
            for (int j = 0; j < probes; j++)
            {
                int start = origin + (int)((j + 0.5) * length / probes) * across;
                for (int d = 0, p = start; d < depth; d++, p += inward)
                {
                    double t = luma[p];
                    if (t < low || t > high || !Matches(p)) continue;
                    double next = luma[p + step * inward];
                    if (next >= low || t - next < 0.08 * t) continue;
                    // A graded light leak can have a thin bright tip. Its strongest
                    // drop is farther in, at the actual film, not at the first step.
                    if (next - luma[p + 2 * step * inward] > t - next) continue;
                    if (j - lastProbe > 2 || Math.Abs(d - lastDepth) > 2 * step)
                        support = 0;
                    lastDepth = d;
                    lastProbe = j;
                    if (++support >= required) return true;
                    break;
                }
            }
            return false;
        }

        return (by + 2 * step <= h && (Along(0, 1, w, w, by) || Along((h - 1) * w, 1, -w, w, by)))
            || (bx + 2 * step <= w && (Along(0, w, 1, h, bx) || Along(w - 1, w, -1, h, bx)));
    }

    private static double[]? TryExtractNarrowEdgeSliver(
        double[] luma,
        int[] hist,
        float[] v,
        int w,
        int h,
        int n,
        double? upperLumaCut,
        double minShare,
        double maxShare,
        double minEdgeShare,
        double edgeBand)
    {
        int bins = hist.Length;
        int top = bins - 1;
        while (top > 0 && hist[top] == 0) top--;
        if (top <= 1) return null;

        int cut = top;
        while (cut > 1 && hist[cut - 1] >= hist[cut]) cut--;   // down the cluster's near flank
        while (cut > 1 && hist[cut - 1] <= hist[cut]) cut--;   // across the valley floor
        if (cut <= 1) return null;

        double cutLuma = (double)cut / bins;

        long count = 0, edge = 0;
        int bx = Math.Max(1, (int)(w * edgeBand)), by = Math.Max(1, (int)(h * edgeBand));
        double a0 = 0, a1 = 0, a2 = 0;
        for (int y = 0; y < h; y++)
        {
            bool edgeRow = y < by || y >= h - by;
            for (int x = 0; x < w; x++)
            {
                int p = y * w + x;
                if (luma[p] <= cutLuma
                    || (upperLumaCut is double upper && luma[p] > upper)) continue;
                count++;
                if (edgeRow || x < bx || x >= w - bx) edge++;
                int i = p * 3;
                a0 += v[i]; a1 += v[i + 1]; a2 += v[i + 2];
            }
        }
        if (count == 0) return null;

        double share = (double)count / n;
        if (share < minShare || share > maxShare) return null;
        if ((double)edge / count < minEdgeShare) return null;

        double m0 = a0 / count, m1 = a1 / count, m2 = a2 / count;
        if (!HasStableMargin(luma, v, w, h, bx, by, Math.BitIncrement(cutLuma),
                             upperLumaCut ?? double.PositiveInfinity, m0, m1, m2)) return null;

        var tb = new[] { m0, m1, m2 };
        FilmBaseSampling.Quantise(tb);
        FilmBaseSampling.ClampToPhysicalBase(tb);
        return tb.Any(x => x <= 0) ? null : tb;
    }

    /// <summary>
    /// Boardless bare-rebate mode estimator. Unlike <see cref="EstimateTBaseByMode"/>, this runs
    /// when no light-board cut was found, so it must prove the brightest qualifying dense mode is
    /// physical film margin rather than picture content:
    ///   1. Concentrates heavily in the outer 15% border/inter-frame band (&gt;= 80% of mode pixels);
    ///   2. Sits at the bright ceiling of the central 70%×70% picture (&lt;= 1.5% of interior pixels
    ///      brighter than the mode window), rejecting midtone picture modes on borderless scans;
    ///   3. Spans at least two border sides (or a strong full-edge strip) with stable transmission.
    /// Small bright stray-light clusters (&lt; 8% of the frame, such as a thin unmasked copy-stand
    /// light-leak strip — smeared or clipped) that fail the carrier gates are stepped past so the
    /// underlying bare rebate peak can be evaluated without an exposure-dependent luma threshold.
    /// </summary>
    private static double[]? EstimateTBaseFromBorderMode(
        double[] luma,
        float[] v,
        int w,
        int h)
    {
        const int FineBins = 1024;
        const double SmoothModeFloor = 0.0025;
        const double HalfWindow = 0.06;
        const double BorderBand = 0.15;
        const double MinModeShare = 0.015;
        const double MaxModeShare = 0.45;
        const double MaxSkippableTailShare = 0.08;
        const double MinBorderShare = 0.80;
        const double MaxInteriorAboveRate = 0.015;
        const double MaxInteriorModeRate = 0.08;
        const double MinSideShare = 0.003;
        // Scale-invariant gate-step sharpness test: a physical camera-gate rebate boundary drops
        // abruptly across ~0.25% of the short edge, whereas a smooth full-bleed optical vignette
        // rolls off continuously (measured 0% sharp boundary pixels vs 18-44% on real scans and
        // 100% on crisp rebates).
        const double MinGateDropRatio = 0.08;
        const double MinSharpBoundaryShare = 0.08;
        const int MaxAttempts = 4;

        int n = w * h;
        double maxLuma = 0.0;
        for (int p = 0; p < n; p++)
            if (luma[p] > maxLuma) maxLuma = luma[p];
        if (maxLuma <= 1e-6) return null;

        var fine = new int[FineBins];
        double fineScale = (FineBins - 1) / maxLuma;
        for (int p = 0; p < n; p++)
            fine[Math.Clamp((int)(luma[p] * fineScale), 0, FineBins - 1)]++;

        int bx = Math.Max(1, (int)(w * BorderBand));
        int by = Math.Max(1, (int)(h * BorderBand));
        if (w <= bx * 2 || h <= by * 2) return null;
        int interiorTotal = (w - 2 * bx) * (h - 2 * by);
        double maxAbove = MaxInteriorAboveRate * interiorTotal;
        int gateStep = Math.Max(1, Math.Min(w, h) / 400);

        static int Smooth3(int[] hist, int idx)
        {
            int sum = hist[idx];
            if (idx > 0) sum += hist[idx - 1];
            if (idx + 1 < hist.Length) sum += hist[idx + 1];
            return sum;
        }

        double threshold = n * SmoothModeFloor;
        int searchTop = FineBins - 1;
        for (int attempt = 0; attempt < MaxAttempts && searchTop > 0; attempt++)
        {
            int peak = -1;
            for (int b = searchTop; b > 0; b--)
            {
                if (Smooth3(fine, b) > threshold) { peak = b; break; }
            }
            if (peak <= 0) return null;

            // Step off the upper shoulder onto the nearby local ridge (capped to 5% of peak index)
            // so the averaging window centers on the rebate population rather than its bright flank.
            int minPeak = Math.Max(1, peak - Math.Max(2, (int)(peak * 0.05)));
            while (peak > minPeak && Smooth3(fine, peak - 1) > Smooth3(fine, peak))
                peak--;

            double peakLuma = (peak + 0.5) / FineBins * maxLuma;
            double low = peakLuma * (1.0 - HalfWindow);
            double high = peakLuma * (1.0 + HalfWindow);
            double minDrop = peakLuma * MinGateDropRatio;

            long count = 0, borderCount = 0;
            long boundaryCount = 0, sharpBoundaryCount = 0;
            long topCount = 0, bottomCount = 0, leftCount = 0, rightCount = 0;
            long interiorModeCount = 0, interiorAboveHigh = 0;
            double a0 = 0, a1 = 0, a2 = 0;

            for (int y = 0; y < h; y++)
            {
                bool isTop = y < by;
                bool isBottom = y >= h - by;
                bool borderRow = isTop || isBottom;
                int rowOffset = y * w;
                for (int x = 0; x < w; x++)
                {
                    bool isLeft = x < bx;
                    bool isRight = x >= w - bx;
                    bool inBorder = borderRow || isLeft || isRight;
                    int p = rowOffset + x;
                    double l = luma[p];

                    // All subsequent windows are darker. Once the interior is
                    // already too bright, none can satisfy the ceiling test.
                    if (!inBorder && l > high && ++interiorAboveHigh > maxAbove)
                        return null;

                    if (l < low || l > high) continue;
                    count++;
                    if (inBorder)
                    {
                        borderCount++;
                        if (isTop) topCount++;
                        if (isBottom) bottomCount++;
                        if (isLeft) leftCount++;
                        if (isRight) rightCount++;
                        int i = p * 3;
                        a0 += v[i]; a1 += v[i + 1]; a2 += v[i + 2];

                        bool touchesDarker =
                            (y > 0 && luma[p - w] < low)
                            || (y + 1 < h && luma[p + w] < low)
                            || (x > 0 && luma[p - 1] < low)
                            || (x + 1 < w && luma[p + 1] < low);
                        if (touchesDarker)
                        {
                            boundaryCount++;
                            double drop = 0.0;
                            if (y >= gateStep) drop = Math.Max(drop, l - luma[p - gateStep * w]);
                            if (y + gateStep < h) drop = Math.Max(drop, l - luma[p + gateStep * w]);
                            if (x >= gateStep) drop = Math.Max(drop, l - luma[p - gateStep]);
                            if (x + gateStep < w) drop = Math.Max(drop, l - luma[p + gateStep]);
                            if (drop >= minDrop) sharpBoundaryCount++;
                        }
                    }
                    else
                    {
                        interiorModeCount++;
                    }
                }
            }

            if (count == 0) return null;
            double modeShare = (double)count / n;

            if (borderCount > 0 && modeShare >= MinModeShare && modeShare <= MaxModeShare)
            {
                double borderShare = (double)borderCount / count;
                long sideFloor = (long)Math.Ceiling(n * MinSideShare);
                int sidesPresent = (topCount >= sideFloor ? 1 : 0)
                                 + (bottomCount >= sideFloor ? 1 : 0)
                                 + (leftCount >= sideFloor ? 1 : 0)
                                 + (rightCount >= sideFloor ? 1 : 0);
                long maxSide = Math.Max(Math.Max(topCount, bottomCount), Math.Max(leftCount, rightCount));
                bool sharpGate = boundaryCount > 0
                              && (double)sharpBoundaryCount / boundaryCount >= MinSharpBoundaryShare;
                bool geometryOk = sharpGate
                               && borderShare >= MinBorderShare
                               && (double)interiorModeCount / interiorTotal <= MaxInteriorModeRate
                               && (sidesPresent >= 2
                                   || (maxSide >= (long)Math.Ceiling(n * MinModeShare) && borderShare >= 0.90));
                if (geometryOk)
                {
                    double m0 = a0 / borderCount, m1 = a1 / borderCount, m2 = a2 / borderCount;
                    if (HasStableMargin(luma, v, w, h, bx, by, low, high, m0, m1, m2))
                    {
                        var tb = new[] { m0, m1, m2 };
                        FilmBaseSampling.Quantise(tb);
                        FilmBaseSampling.ClampToPhysicalBase(tb);
                        if (tb.All(x => x > 0)) return tb;
                    }
                }
            }

            // Only step past a small bright stray-light/highlight tail; never walk past a broad
            // population into darker interior picture tones.
            if (modeShare >= MaxSkippableTailShare) return null;
            int nextTop = Math.Clamp((int)(low * fineScale) - 1, 0, peak - 1);
            if (nextTop >= searchTop) return null;
            searchTop = nextTop;
        }

        return null;
    }

    /// <summary>
    /// Film base as the brightest DENSE MODE of the frame's luma, rather than as a bright-tail
    /// percentile. Co-sited: the window is chosen on luma, and all three channels are averaged
    /// over exactly the pixels inside it.
    ///
    /// Why a mode and not a tail. Every percentile estimator here — including NexFilm's
    /// <c>compute_auto_base</c>, which this originally followed — assumes the brightest pixels
    /// ARE the base. On a copy-stand negative that assumption fails, because the light board's
    /// transition shoulder outlives the board cut: the sprocket threshold removes the board's
    /// core, but its penumbra bleeds into the frame edges and is still far brighter than the
    /// base. On the measured sample the non-board luma histogram held a dense base peak of
    /// 126637 pixels at luma ≈0.14 that fell off a cliff to ~168 per bin above 0.158, and every
    /// tail estimator landed in that thin scatter instead of on the peak:
    ///
    ///   p99.99 → 0.364, 0.637, 0.371   (R/G 0.571 — green-dominant, physically impossible)
    ///   p99    → 0.232, 0.308, 0.165   (R/G 0.752)
    ///   p95    → 0.207, 0.203, 0.082   (R/G 1.024)
    ///   mode   → 0.198, 0.174, 0.060   (R/G 1.142)
    ///   manual → 0.200, 0.175, 0.060   (R/G 1.143)
    ///
    /// Lowering the percentile only walks toward the mode asymptotically and never reaches it,
    /// because the contamination is a gradient, not an outlier count — no percentile is both
    /// low enough to clear the shoulder and high enough to still mean "base".
    ///
    /// The mode is also what makes this robust: bare base is one near-uniform material covering
    /// a large, contiguous area, so it is the single densest thing in the histogram by a wide
    /// margin. Picture content spreads; the base piles up. Widening the averaging window 3×
    /// moved R/G by 0.002 on the sample, so the result is not tuned to a window choice.
    ///
    /// Requires a board cut, and returns null without one. The mode is only the base on a frame
    /// where the base is bounded from above by something brighter that has just been removed —
    /// take the board away and the brightest dense mode is picture content, not base. Measured on
    /// a synthetic no-board negative with a true base of (0.700, 0.420, 0.200), the mode returned
    /// (0.493, 0.296, 0.141): a uniform ~30% underestimate, i.e. a base sitting inside the
    /// picture's own tone distribution. The bright-tail estimator is right for that case and
    /// <see cref="EstimateTBaseFromRoll"/>'s no-board branch already handles it, so callers fall
    /// back to it rather than this.
    /// </summary>
    /// <param name="image">Frame to measure — the luma domain the board cut was calibrated in.</param>
    /// <param name="sprocketThreshold">Board cut; pixels above it are dropped before the
    /// histogram is built. Null → returns null (see above).</param>
    /// <param name="valueImage">Optional post-decouple buffer supplying the averaged VALUES while
    /// <paramref name="image"/> still supplies the luma. Same split as
    /// <see cref="EstimateTBaseFromRoll"/>'s valueImages, and required on Path A.</param>
    /// <returns>The (3,) base, or null when no mode cleared the density floor.</returns>
    internal static double[]? EstimateTBaseByMode(ImageBuffer image,
                                                double? sprocketThreshold = null,
                                                ImageBuffer? valueImage = null)
    {
        const int Bins = 512;
        // A bin must hold this share of the surviving pixels to count as the base mode. Set well
        // below the base peak's real share (the sample's was ~8% of non-board pixels in one bin)
        // and well above the shoulder scatter (~0.01%), so the gap between them is ~2 orders of
        // magnitude wide and the exact value is not load-bearing.
        const double ModeFloor = 0.0015;
        // Averaging window as a fraction of the peak luma. Narrow enough to exclude the
        // neighbouring picture tones, wide enough that the mean is taken over a large sample.
        const double HalfWindow = 0.06;

        if (sprocketThreshold is not double cut || cut <= 0.0) return null;

        ImageBuffer values = valueImage ?? image;
        float[] s = image.Data, v = values.Data;
        int total = Math.Min(image.PixelCount, values.PixelCount);

        var histogram = new int[Bins];
        double scale = cut;
        long kept = 0;
        for (int p = 0; p < total; p++)
        {
            int i = p * 3;
            double luma = ((double)s[i] + s[i + 1] + s[i + 2]) / 3.0;
            if (luma > cut) continue;
            histogram[(int)Math.Clamp(luma / scale * (Bins - 1), 0, Bins - 1)]++;
            kept++;
        }
        if (kept == 0) return null;

        // Brightest bin that is dense enough to be a material rather than scatter. Walking down
        // from the bright end (not taking the global mode) is what keeps a large dark subject
        // from winning: the base is the brightest such mode, not the most populous one overall.
        int peak = -1;
        for (int b = Bins - 1; b >= 0; b--)
            if (histogram[b] > kept * ModeFloor) { peak = b; break; }
        if (peak < 0) return null;

        double peakLuma = (double)peak / (Bins - 1) * scale;
        // The averaging window must respect the same raw board cutoff as the histogram.
        double low = peakLuma * (1.0 - HalfWindow);
        double high = Math.Min(cut, peakLuma * (1.0 + HalfWindow));

        var sum = new double[3];
        long count = 0;
        for (int p = 0; p < total; p++)
        {
            int i = p * 3;
            double luma = ((double)s[i] + s[i + 1] + s[i + 2]) / 3.0;
            if (luma < low || luma > high) continue;
            sum[0] += v[i]; sum[1] += v[i + 1]; sum[2] += v[i + 2];
            count++;
        }
        if (count == 0) return null;

        var tBase = new[] { sum[0] / count, sum[1] / count, sum[2] / count };
        FilmBaseSampling.Quantise(tBase);
        FilmBaseSampling.ClampToPhysicalBase(tBase);
        return tBase.Any(x => x <= 0) ? null : tBase;
    }

    /// <summary>
    /// Roll-wide film base by mode: <see cref="EstimateTBaseByMode"/> per frame, then the
    /// per-channel MEDIAN of the frames that produced one.
    ///
    /// The median is the whole point of doing this across a roll. The base is one physical
    /// material with a near-constant D_min along the strip, so the frames are repeated
    /// measurements of a single quantity — and a median of repeated measurements discards the
    /// frame whose mode landed on something else (an all-black scene with no bare base showing,
    /// a light leak, a frame where the board cut sat wrong) instead of letting it move the
    /// result. A mean would not: one bad frame drags it.
    /// </summary>
    /// <param name="images">Mask-domain frames (raw luma, where the board cut is calibrated).</param>
    /// <param name="sprocketThreshold">Board cut, required — see <see cref="EstimateTBaseByMode"/>.</param>
    /// <param name="valueImages">Optional post-decouple value buffers, index-aligned with
    /// <paramref name="images"/>.</param>
    /// <returns>The (3,) roll base, or null when no frame yielded a mode.</returns>
    internal static double[]? EstimateTBaseByModeFromRoll(IReadOnlyList<ImageBuffer> images,
                                                        double? sprocketThreshold = null,
                                                        IReadOnlyList<ImageBuffer>? valueImages = null)
    {
        var perFrame = new List<double[]>();
        int frames = valueImages is null ? images.Count : Math.Min(images.Count, valueImages.Count);
        CollectFramePicks(images, frames, perFrame,
            (f, _) => EstimateTBaseByMode(images[f], sprocketThreshold, valueImages?[f]), needsLuma: false);

        if (perFrame.Count == 0) return null;
        var tBase = new double[3];
        for (int c = 0; c < 3; c++) tBase[c] = FilmBaseSampling.Median(perFrame.Select(x => x[c]).ToArray());
        FilmBaseSampling.Quantise(tBase);
        FilmBaseSampling.ClampToPhysicalBase(tBase);
        return tBase.Any(x => x <= 0) ? null : tBase;
    }

    /// <summary>
    /// <see cref="EstimateTBaseFromEdgeSliver"/> pooled across the roll, by MEDIAN.
    ///
    /// Median for the same reason <see cref="EstimateTBaseByModeFromRoll"/> uses it: the base is
    /// one physical material, so the frames are repeated measurements of a single quantity and
    /// the middle one is the best estimate of it. It also carries the roll through frames whose
    /// sliver is hidden — those simply do not vote, and one frame that still shows rebate is
    /// enough to base the whole roll correctly.
    /// </summary>
    internal static double[]? EstimateTBaseFromEdgeSliverFromRoll(
        IReadOnlyList<ImageBuffer> images, IReadOnlyList<ImageBuffer>? valueImages = null,
        double? upperLumaCut = null)
    {
        var perFrame = new List<double[]>();
        int frames = valueImages is null ? images.Count : Math.Min(images.Count, valueImages.Count);
        CollectFramePicks(images, frames, perFrame,
            (f, scratch) => EstimateTBaseFromEdgeSliver(images[f], valueImages?[f], upperLumaCut, scratch));

        if (perFrame.Count == 0) return null;
        var tBase = new double[3];
        for (int c = 0; c < 3; c++) tBase[c] = FilmBaseSampling.Median(perFrame.Select(x => x[c]).ToArray());
        FilmBaseSampling.Quantise(tBase);
        FilmBaseSampling.ClampToPhysicalBase(tBase);
        return tBase.Any(x => x <= 0) ? null : tBase;
    }

    // Bound parallel work to rolls of analysis-size frames. A worker reuses
    // its luma scratch, and ordered slots keep frame votes deterministic.
    private static void CollectFramePicks(IReadOnlyList<ImageBuffer> images, int frames,
        List<double[]> picks, Func<int, double[], double[]?> estimate, bool needsLuma = true)
    {
        int size = 0;
        for (int f = 0; f < frames; f++) size = Math.Max(size, images[f].PixelCount);
        int workers = frames >= 8 && size is >= 16384 and <= 512 * 512
            ? Math.Clamp(Environment.ProcessorCount / 2, 1, 4) : 1;
        if (!needsLuma) size = 0;
        double[]?[] results = new double[frames][];
        void Analyze(int worker)
        {
            // Only retain analysis-size buffers in the pool, never full scans.
            var pool = size is > 0 and <= 512 * 512 ? System.Buffers.ArrayPool<double>.Shared : null;
            var scratch = pool?.Rent(size) ?? GC.AllocateUninitializedArray<double>(size);
            try
            {
                for (int f = worker; f < frames; f += workers)
                    results[f] = estimate(f, scratch);
            }
            finally { pool?.Return(scratch); }
        }

        if (workers == 1) Analyze(0);
        else Parallel.For(0, workers, Analyze);
        foreach (var result in results)
            if (result is not null) picks.Add(result);
    }

    /// <summary>
    /// The complete automatic base decision, including which evidence won and how consistently
    /// the roll supported it. A high-confidence board-bounded mode remains the fast path. When
    /// that evidence is sparse or inconsistent, a physical edge rebate is also evaluated and the
    /// more strongly supported physical estimate wins; content remains the last resort.
    /// </summary>
    internal static FilmBaseEstimate EstimateTBaseFromRollDetailed(
        IReadOnlyList<ImageBuffer> images,
        double? sprocketThreshold = null,
        IReadOnlyList<ImageBuffer>? valueImages = null)
    {
        if (images.Count == 0)
            throw new ArgumentException("EstimateTBaseFromRollDetailed: empty image list", nameof(images));

        int frames = valueImages is null ? images.Count : Math.Min(images.Count, valueImages.Count);
        var picks = new List<double[]>();
        FilmBaseEstimate? modeEstimate = null;
        if (sprocketThreshold is not null)
        {
            CollectFramePicks(images, frames, picks,
                (f, _) => EstimateTBaseByMode(images[f], sprocketThreshold, valueImages?[f]), needsLuma: false);
            if (picks.Count > 0)
                modeEstimate = BaseEstimateFromPicks(
                    picks, FilmBaseEvidence.PhysicalMode, images, frames, physical: true);
            // Only uncertain mode estimates need the independent edge check.
            if (modeEstimate is { Confidence: >= 0.75 }) return modeEstimate;
        }

        picks.Clear();
        CollectFramePicks(images, frames, picks,
            (f, scratch) => EstimateTBaseFromEdgeSliver(images[f], valueImages?[f], sprocketThreshold, scratch));
        if (picks.Count > 0)
        {
            FilmBaseEstimate edgeEstimate = BaseEstimateFromPicks(
                picks, FilmBaseEvidence.PhysicalEdgeSliver, images, frames, physical: true);
            // Reaching this branch means the board-bounded mode was NOT high-confidence. A
            // separated edge cluster carries independent spatial evidence, so it outranks that
            // uncertain radiometric mode even when seen in fewer frames.
            return edgeEstimate;
        }

        if (modeEstimate is not null)
        {
            // A mode with weak cross-frame agreement is still a useful robust bright-content
            // estimate, but it has not established one stable physical carrier. Calling it a
            // "low-confidence physical base" overstates what was observed (the 44-frame FOMA
            // scan produced only 2 agreeing votes). Preserve the value and diagnostics while
            // labelling the evidence honestly as content inference.
            return modeEstimate with
            {
                Evidence = FilmBaseEvidence.ContentInference,
                Confidence = Math.Min(modeEstimate.Confidence, 0.45),
            };
        }

        double[] fallback = EstimateTBaseFromRoll(images, sprocketThreshold, valueImages);
        bool quantizationRisk = HasBaseQuantizationRisk(images, fallback);
        // Content is not repeated measurement of the carrier. More frames make its upper tail
        // stable, but can never promote it into physical evidence, hence the deliberate ceiling.
        double support = 1.0 - Math.Exp(-frames / 8.0);
        double confidence = Math.Clamp(0.18 + 0.27 * support - (quantizationRisk ? 0.10 : 0.0), 0.05, 0.45);
        return new FilmBaseEstimate(
            fallback, FilmBaseEvidence.ContentInference, confidence, frames, frames,
            LogDispersion: double.NaN, quantizationRisk);
    }

    private static FilmBaseEstimate BaseEstimateFromPicks(
        List<double[]> picks,
        FilmBaseEvidence evidence,
        IReadOnlyList<ImageBuffer> images,
        int totalFrames,
        bool physical)
    {
        var value = new double[3];
        for (int c = 0; c < 3; c++) value[c] = FilmBaseSampling.Median(picks.Select(x => x[c]).ToArray());
        FilmBaseSampling.Quantise(value);

        var distances = new double[picks.Count];
        for (int i = 0; i < picks.Count; i++)
        {
            double sum = 0;
            for (int c = 0; c < 3; c++)
            {
                double delta = Math.Log(Math.Max(picks[i][c], 1e-10))
                             - Math.Log(Math.Max(value[c], 1e-10));
                sum += delta * delta;
            }
            distances[i] = Math.Sqrt(sum / 3.0);
        }
        // "Supporting frames" must mean frames that support the value, not merely frames from
        // which the detector returned *something*. A content mode can pass the per-frame density
        // floor, and counting a conflicting pick as support made 6 agreeing + 5 contradictory
        // frames read as 11/11 evidence. Eight percent RMS in log transmission is deliberately
        // wider than measured grain/illumination spread (the real no-leader edge roll is 0.021),
        // while still separating a different scene population from one physical carrier.
        const double AgreementLogRadius = 0.08;
        double[] inlierDistances = distances.Where(x => x <= AgreementLogRadius).ToArray();
        if (inlierDistances.Length == 0)
            inlierDistances = [distances.Min()]; // a finite estimate always has one nearest vote
        int supportingFrames = inlierDistances.Length;
        double dispersion = FilmBaseSampling.Median(inlierDistances);
        bool quantizationRisk = HasBaseQuantizationRisk(images, value);

        // A carrier sliver legitimately appears in only a few frames, so confidence saturates on
        // the number of mutually consistent observations rather than their fraction of the roll.
        // Six agreeing rebate sightings are already strong physical evidence even when the
        // rebate is visible on only part of the roll.  The dispersion scale is deliberately
        // wider than the old 0.045: real camera grain and small lighting gradients produced
        // 0.021 on the measured no-leader roll, which is tight agreement (about 2% in log
        // transmission), not grounds for cutting its confidence almost in half.
        double support = 1.0 - Math.Exp(-supportingFrames / 2.0);
        double consistency = Math.Exp(-dispersion / 0.10);
        // Missing detections are not contradictions — a rebate can legitimately be hidden in
        // most frames — but a returned pick outside the physical cluster is. Penalise only the
        // latter, smoothly, so a single false mode cannot erase six real carrier sightings.
        double contradiction = Math.Sqrt(supportingFrames / (double)picks.Count);
        double ceiling = physical ? 0.99 : 0.45;
        double confidence = ceiling * support * consistency * contradiction;
        if (quantizationRisk) confidence *= 0.75;
        confidence = Math.Clamp(confidence, 0.05, ceiling);

        return new FilmBaseEstimate(
            value, evidence, confidence, supportingFrames, totalFrames, dispersion, quantizationRisk);
    }

    private static bool HasBaseQuantizationRisk(IReadOnlyList<ImageBuffer> images, double[] tBase)
    {
        foreach (ImageBuffer image in images)
        {
            double step = FilmBaseSampling.SourceStep(image);
            if (step <= 0) continue;
            for (int c = 0; c < 3; c++)
                // Fewer than 64 source codes below the measured carrier makes one code worth
                // enough density to move a roll endpoint visibly.
                if (tBase[c] / step < 64.0) return true;
        }
        return false;
    }

    /// <summary>
    /// Estimate T_base (D_min) across a whole roll — exclude the light-board, then take the
    /// brightest survivor. The bare film base is the brightest thing in frame ONCE the
    /// board/sprockets are gone (the board is brighter still, which is exactly why it must be
    /// cut first or it gets mistaken for the base). D_min is near-constant along a roll, so the
    /// per-channel MEDIAN of the per-frame picks is the stable consensus — immune to a single
    /// anomalous frame (all-black scene, light leak) that a max() would let dominate.
    ///
    /// Frames are expected already downsampled (~640px) by the caller; that is plenty for
    /// percentile statistics and keeps 7k×18k scans from taking minutes each.
    ///
    /// ⚠ DELIBERATE DIVERGENCE FROM negative/film_base.py — the per-frame pick is CO-SITED.
    /// Python took three INDEPENDENT per-channel percentiles, which draws R, G and B from three
    /// different pixels. The film base is one physical material, so its three channels must be
    /// read off the same place; independent extremes bake a spurious cast straight into the
    /// fulcrum every later density divides by. This is the same failure
    /// <see cref="FilmBase.HighlightDensityFromRoll"/> already guards against at the highlight end — see
    /// the comment there — and it is worse here, because t_base contaminates the whole roll
    /// rather than one white point. <see cref="FilmBaseSampling.CoSitedFilmBase"/> holds the replacement and the
    /// level-matching argument; the CLI's <c>t_base_roll</c> parity dump no longer matches the
    /// Python reference by design.
    /// </summary>
    /// <param name="sprocketThreshold">
    /// Bright-end valley luma (board↔base cut) from sprocket threshold estimation. Given → board
    /// pixels (luma &gt; threshold) are dropped and the 99th percentile of the rest is the base
    /// (p99, not 99.97, avoids the thin transition shoulder just below the valley). Null → no
    /// board in frame; pure-brightness mode uses the 99.99th percentile (frame highlights act as
    /// a pseudo-base).
    /// </param>
    /// <param name="valueImages">
    /// Optional, index-aligned with <paramref name="images"/>. Given → <paramref name="images"/>
    /// supplies ONLY the luma for the board mask (the raw domain where the threshold was
    /// calibrated) while the sampled VALUES come from here. This is how a Path-A decoupled roll
    /// gets a T_base living in the same post-decouple domain the inversion later divides by;
    /// sampling the base raw but dividing a decoupled image would mismatch the two. White-light
    /// rolls pass null.
    /// </param>
    internal static double[] EstimateTBaseFromRoll(IReadOnlyList<ImageBuffer> images,
                                                 double? sprocketThreshold = null,
                                                 IReadOnlyList<ImageBuffer>? valueImages = null)
    {
        if (images.Count == 0)
            throw new ArgumentException("EstimateTBaseFromRoll: empty image list");
        IReadOnlyList<ImageBuffer> valImages = valueImages ?? images;

        var perFrame = new List<double[]>();
        int frames = Math.Min(images.Count, valImages.Count);
        CollectFramePicks(images, frames, perFrame, (f, keptLuma) =>
        {
            ImageBuffer img = images[f], val = valImages[f];
            int total = img.PixelCount;
            float[] s = img.Data, v = val.Data;
            if (sprocketThreshold is not double threshold)
            {
                for (int p = 0, i = 0; p < total; p++, i += 3)
                    keptLuma[p] = ((double)v[i] + v[i + 1] + v[i + 2]) / 3.0;
                return FilmBaseSampling.CoSitedFilmBase(keptLuma, v, total, 99.99);
            }

            // Mask in the raw domain, then rank and sample in the corrected domain.
            var keptRgb = new float[total * 3];
            int kept = 0;
            for (int p = 0; p < total; p++)
            {
                int i = p * 3;
                if (((double)s[i] + s[i + 1] + s[i + 2]) / 3.0 > threshold) continue;
                int k = kept * 3;
                keptRgb[k] = v[i]; keptRgb[k + 1] = v[i + 1]; keptRgb[k + 2] = v[i + 2];
                keptLuma[kept++] = ((double)v[i] + v[i + 1] + v[i + 2]) / 3.0;
            }
            return kept == 0 ? null : FilmBaseSampling.CoSitedFilmBase(keptLuma, keptRgb, kept, 99.0);
        });

        if (perFrame.Count == 0)
            throw new ArgumentException("EstimateTBaseFromRoll: all pixels were masked out");

        var tBase = new double[3];
        for (int c = 0; c < 3; c++)
            tBase[c] = FilmBaseSampling.Median(perFrame.Select(x => x[c]).ToArray());
        FilmBaseSampling.Quantise(tBase);
        FilmBaseSampling.ClampToPhysicalBase(tBase);
        if (tBase.Any(x => x <= 0))
            throw new ArgumentException("EstimateTBaseFromRoll: estimated T_base contains non-positive values");
        return tBase;
    }
}

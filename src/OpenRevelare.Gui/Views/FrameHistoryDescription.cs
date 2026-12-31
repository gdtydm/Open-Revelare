using System.Globalization;
using OpenRevelare.Application;
using OpenRevelare.Core;

namespace OpenRevelare.Gui.Views;

internal static class FrameHistoryDescription
{
    private const double Noise = 1e-10;

    internal static (string Label, string? Details) Describe(FrameParams? previous, FrameParams after)
    {
        if (previous is not { } before) return (Loc.T("最早保留的状态"), null);

        var changes = new List<(string Label, string Details)>();
        if ((before.IsPositiveFilm, before.Monochrome) != (after.IsPositiveFilm, after.Monochrome))
            Add("胶片类型", $"{FilmType(before)} → {FilmType(after)}");
        if ((before.IsSplitFrame, before.SplitCell) != (after.IsSplitFrame, after.SplitCell))
            Add("拆帧区域", $"{Region(before.SplitCell)} → {Region(after.SplitCell)}");

        AddChannels("D_min", before.DMinPerChannel, after.DMinPerChannel, linked: true);
        AddChannels("D_max", before.DMaxPerChannel, after.DMaxPerChannel, linked: true);
        AddChannels("片基透射率", before.TBase, after.TBase);
        AddChannels("色度比例", before.ChromaChannelScale, after.ChromaChannelScale);

        FinishingToggle("曝光", FinishingModule.Exposure);
        FinishingToggle("反差", FinishingModule.Contrast);
        FinishingToggle("饱和度", FinishingModule.Saturation);
        FinishingToggle("白平衡", FinishingModule.WhiteBalance);
        FinishingToggle("影调", FinishingModule.Tone);
        FinishingToggle("色调曲线", FinishingModule.Curves);
        FinishingToggle("HSL", FinishingModule.Hsl);

        Number("曝光", before.ExposureEv, after.ExposureEv, 2, " EV");
        Number("反差", before.Contrast, after.Contrast);
        Number("高光", before.Highlights, after.Highlights);
        Number("阴影", before.Shadows, after.Shadows);
        Number("饱和度", before.Saturation, after.Saturation);
        Number("黑场", before.BlackPoint, after.BlackPoint, toSlider: WbMath.BlackPointToSlider);
        Number("白场", before.WhitePoint, after.WhitePoint, toSlider: WbMath.WhitePointToSlider);
        if (!before.WbGains.SequenceEqual(after.WbGains))
        {
            var (oldTemp, oldTint, oldEv) = WbMath.GainsToTempTint(before.WbGains);
            var (newTemp, newTint, newEv) = WbMath.GainsToTempTint(after.WbGains);
            Number("色温", oldTemp, newTemp, 0);
            Number("色调", oldTint, newTint, 0);
            Number("白平衡增益", oldEv, newEv, 2, " EV");
        }

        int beforeCurves = changes.Count;
        Curve("W", before.CurvePointsM, after.CurvePointsM);
        Curve("R", before.CurvePointsR, after.CurvePointsR);
        Curve("G", before.CurvePointsG, after.CurvePointsG);
        Curve("B", before.CurvePointsB, after.CurvePointsB);
        Toggle("白光曲线保留色相", before.CurvePreserveHue, after.CurvePreserveHue);
        if (changes.Count == beforeCurves && before.CurveHasEndpoints != after.CurveHasEndpoints)
            Add("色调曲线", Loc.T("曲线端点模式已更新"));

        if (before.Hsl != after.Hsl)
        {
            foreach (var band in Enum.GetValues<HslBand>())
            {
                var old = before.Hsl[band];
                var next = after.Hsl[band];
                if (old == next) continue;
                string color = Loc.T(band switch
                {
                    HslBand.Red => "红色", HslBand.Orange => "橙色", HslBand.Yellow => "黄色",
                    HslBand.Green => "绿色", HslBand.Aqua => "青色", HslBand.Blue => "蓝色",
                    HslBand.Purple => "紫色", _ => "洋红",
                });
                Number($"HSL · {color} {Loc.T("色相")}", old.Hue * 100, next.Hue * 100, 0);
                Number($"HSL · {color} {Loc.T("饱和度")}", old.Saturation * 100, next.Saturation * 100, 0);
                Number($"HSL · {color} {Loc.T("明度")}", old.Lightness * 100, next.Lightness * 100, 0);
            }
        }

        if (before.CropRect != after.CropRect)
            Add("裁切", $"{Region(before.CropRect)} → {Region(after.CropRect)}");
        else if ((before.AutoCropReviewReason, before.AutoCropRecovery) != (after.AutoCropReviewReason, after.AutoCropRecovery))
            Add("裁切", Loc.T("裁切复核状态已更新"));
        Number("旋转", before.QuarterTurns * 90, after.QuarterTurns * 90, 0, "°");
        Number("拉直", before.Rotation, after.Rotation, 1, "°");
        Toggle("水平翻转", before.FlipH, after.FlipH);
        Toggle("竖直翻转", before.FlipV, after.FlipV);

        Number("畸变", before.DistortionK1, after.DistortionK1, 3);
        Number("暗角", before.VignetteAmount, after.VignetteAmount);
        Number("暗角范围", before.VignetteFalloff, after.VignetteFalloff);
        Toggle("镜头配置", before.LensfunEnabled, after.LensfunEnabled);
        if (before.Lensfun != after.Lensfun || !FrameEditVersion.SameEmbeddedLens(before.EmbeddedLens, after.EmbeddedLens))
        {
            string oldLens = LensName(before), newLens = LensName(after);
            Add("镜头配置", oldLens == newLens ? Loc.T("校正参数已更新") : $"{oldLens} → {newLens}");
        }
        Toggle("齿孔遮罩", before.SprocketEnabled, after.SprocketEnabled);
        Number("齿孔阈值", before.SprocketThreshold ?? 0.9, after.SprocketThreshold ?? 0.9, 3);
        Toggle("除尘", before.DustEnabled, after.DustEnabled);
        if (!before.DustSpots.SequenceEqual(after.DustSpots))
        {
            var added = after.DustSpots.Except(before.DustSpots).Count();
            var removed = before.DustSpots.Except(after.DustSpots).Count();
            Add("除尘点", Loc.F($"{before.DustSpots.Count} → {after.DustSpots.Count}（新增 {added}，移除 {removed}）"));
        }
        if (FrameEditVersion.MaskKey(before.AutomaticDustMask) != FrameEditVersion.MaskKey(after.AutomaticDustMask))
            Add("自动除尘", Loc.F($"{before.AutomaticDustMask?.PixelCount ?? 0} → {after.AutomaticDustMask?.PixelCount ?? 0} 像素"));

        if (changes.Count == 0)
        {
            if ((before.PositiveCalibrated, before.PositiveWhiteReferenceSet, before.PositiveBlackReferenceSet) !=
                (after.PositiveCalibrated, after.PositiveWhiteReferenceSet, after.PositiveBlackReferenceSet))
                return (Loc.T("底片校准状态已更新"), null);
            if ((before.LensCorrectionDiagnostic, before.LensCorrectionOrigin, before.LensCorrectionHasVignette) !=
                (after.LensCorrectionDiagnostic, after.LensCorrectionOrigin, after.LensCorrectionHasVignette))
                return (Loc.T("镜头校正状态已更新"), null);
            return (Loc.T("编辑状态已记录"), null);
        }

        if (changes.Count == 1) return changes[0];
        return (Loc.F($"调整了 {changes.Count} 项"),
            string.Join('\n', changes.Select(change => $"{change.Label}  {change.Details}")));

        void Add(string label, string details) => changes.Add((Loc.T(label), details));

        void Toggle(string label, bool old, bool next)
        {
            if (old != next) Add(label, Loc.T(next ? "已启用" : "已停用"));
        }

        void FinishingToggle(string label, FinishingModule module) =>
            Toggle(label, before.IsFinishingModuleEnabled(module), after.IsFinishingModuleEnabled(module));

        void Number(string label, double old, double next, int decimals = 2, string units = "",
            Func<double, double>? toSlider = null)
        {
            if (Math.Abs(next - old) <= Noise) return;
            double oldValue = toSlider is null ? old : toSlider(old);
            double newValue = toSlider is null ? next : toSlider(next);
            string a = Format(oldValue, $"F{decimals}"), b = Format(newValue, $"F{decimals}");
            if (a == b && oldValue != newValue)
                (a, b) = (Format(oldValue, "G9"), Format(newValue, "G9"));
            if (a != b) Add(label, $"{a} → {b}{units}");
        }

        void AddChannels(string label, double[] old, double[] next, bool linked = false)
        {
            // The endpoint sliders display the mean of the RGB values. A change touching all
            // three channels still needs individual values unless it is a linked slider move.
            double delta = next.Average() - old.Average();
            bool linkedMove = old.Zip(next).All(p => Math.Abs(p.Second - p.First - delta) <= Noise);
            if (label == "D_max" && before.DMinPerChannel.SequenceEqual(after.DMinPerChannel))
            {
                double[] low = before.DMinPerChannel;
                double meanSpan = old.Average() - low.Average();
                if (meanSpan > 1e-9)
                {
                    double factor = 1 + delta / meanSpan;
                    linkedMove |= Enumerable.Range(0, 3).All(i => Math.Abs(next[i] - (low[i] + (old[i] - low[i]) * factor)) <= Noise);
                }
            }
            if (linked && linkedMove) Number(label, old.Average(), next.Average(), 3);
            else
            {
                for (int i = 0; i < 3; i++)
                    Number($"{Loc.T(label)} {"RGB"[i]}", old[i], next[i], 3);
            }
        }

        void Curve(string channel, List<(double X, double Y)> old, List<(double X, double Y)> next)
        {
            if (old.SequenceEqual(next) && before.CurveHasEndpoints == after.CurveHasEndpoints) return;
            var oldKnots = CurveKnots(old, before.CurveHasEndpoints);
            var newKnots = CurveKnots(next, after.CurveHasEndpoints);
            var removed = oldKnots.Except(newKnots).ToArray();
            var added = newKnots.Except(oldKnots).ToArray();
            string? details = (removed.Length, added.Length) switch
            {
                (0, 0) => null,
                (1, 1) => $"{Point(removed[0])} → {Point(added[0])}",
                (0, 1) => Loc.F($"新增控制点 {Point(added[0])}"),
                (1, 0) => Loc.F($"移除控制点 {Point(removed[0])}"),
                _ => Loc.F($"新增 {added.Length} 个控制点，移除 {removed.Length} 个"),
            };
            if (details is not null) changes.Add(($"{Loc.T("色调曲线")} {channel}", details));
        }
    }

    private static IEnumerable<(double X, double Y)> CurveKnots(List<(double X, double Y)> points, bool endpoints)
    {
        if (points.Count == 0) return [(0, 0), (1, 1)];
        if (endpoints) return points;
        var knots = new List<(double X, double Y)>(points);
        if (knots.Min(p => p.X) > 0) knots.Add((0, 0));
        if (knots.Max(p => p.X) < 1) knots.Add((1, 1));
        return knots;
    }

    private static string Format(double value, string format) =>
        (Math.Abs(value) <= Noise ? 0 : value).ToString(format, CultureInfo.CurrentCulture);

    private static string Point((double X, double Y) p) => $"({Format(p.X, "0.###")}, {Format(p.Y, "0.###")})";

    private static string Region((double X, double Y, double W, double H)? region) => region is { } r
        ? $"{r.W:P1} × {r.H:P1} @ ({r.X:P1}, {r.Y:P1})" : Loc.T("无");

    private static string FilmType(FrameParams p) => Loc.T(p.IsPositiveFilm ? "正片" : p.Monochrome ? "黑白负片" : "彩色负片");

    private static string LensName(FrameParams p) => p.Lensfun?.Profile ?? p.EmbeddedLens?.Source ?? Loc.T("无");
}

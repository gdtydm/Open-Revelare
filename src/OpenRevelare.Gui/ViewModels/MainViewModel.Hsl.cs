using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using OpenRevelare.Core;
using OpenRevelare.Gui.Models;
using OpenRevelare.Gui.Services;

namespace OpenRevelare.Gui.ViewModels;

public partial class MainViewModel
{
    private HslSettings _hsl;
    private CancellationTokenSource? _hslSample;

    [ObservableProperty] private int _selectedHslBandIndex;
    [ObservableProperty] private int _hslViewIndex;

    public IReadOnlyList<HslSliderGroup> HslGroups { get; }
    public IReadOnlyList<HslSliderGroup> VisibleHslGroups => HslViewIndex == HslGroups.Count
        ? HslGroups : [HslGroups[Math.Clamp(HslViewIndex, 0, HslGroups.Count - 1)] with { ShowCaption = false }];

    private HslBand SelectedHslBand => (HslBand)Math.Clamp(SelectedHslBandIndex, 0, (int)HslBand.Magenta);

    public double HslHue
    {
        get => _hsl[SelectedHslBand].Hue * 100;
        set => EditHsl(SelectedHslBand, _hsl[SelectedHslBand] with { Hue = value / 100 });
    }

    public double HslSaturation
    {
        get => _hsl[SelectedHslBand].Saturation * 100;
        set => EditHsl(SelectedHslBand, _hsl[SelectedHslBand] with { Saturation = value / 100 });
    }

    public double HslLightness
    {
        get => _hsl[SelectedHslBand].Lightness * 100;
        set => EditHsl(SelectedHslBand, _hsl[SelectedHslBand] with { Lightness = value / 100 });
    }

    partial void OnHslViewIndexChanged(int value) => OnPropertyChanged(nameof(VisibleHslGroups));

    partial void OnSelectedHslBandIndexChanged(int oldValue, int newValue)
    {
        foreach (var group in HslGroups)
        foreach (var row in group.Rows)
            if ((int)row.Band == oldValue || (int)row.Band == newValue) row.NotifySelection();
        NotifyHslBandValues();
    }

    private void EditHsl(HslBand band, HslAdjustment adjustment)
    {
        var settings = _hsl.With(band, adjustment);
        if (settings == _hsl) return;
        LoadHsl(settings);
        ScheduleRender();
    }

    private void LoadHsl(HslSettings settings)
    {
        var previous = _hsl;
        _hsl = settings;
        foreach (var group in HslGroups)
        foreach (var row in group.Rows)
            if (previous[row.Band] != settings[row.Band]) row.NotifyValue();
        NotifyHslBandValues();
    }

    private void NotifyHslBandValues()
    {
        OnPropertyChanged(nameof(HslHue));
        OnPropertyChanged(nameof(HslSaturation));
        OnPropertyChanged(nameof(HslLightness));
    }

    public async Task<bool> SampleHslBandAsync((double X, double Y, double W, double H) rect)
    {
        CancelHslSample();
        if (_showingNegative || _previewRenderedFrame is not { } displayed || !IsColourRoll) return false;
        FrameParams p = BuildParams();
        if (_showingBeforeEdits) RollFrame.ResetScene(p);
        p = WithDustReviewPreview(p).Clone();
        PreparedPreviewKey? key = PreparedKey(CurrentFrame, _previewStamp, _previewKey, p);
        if (key is null || key != _publishedPreviewKey)
        {
            StatusText = Loc.T("画面更新中，请稍后取色。");
            return false;
        }

        var box = _previewMargin;
        var assumption = _tiffInputAssumption;
        using var cts = new CancellationTokenSource();
        _hslSample = cts;
        try
        {
            HslBand? band = p.HasHslAdjustments
                ? await Task.Run(() => SampleBeforeHsl(key, p, box, assumption, rect, cts.Token), cts.Token)
                : HslMixer.PickBand(displayed, rect, p.ResolvedOutputSpace);
            if (_disposed || cts.IsCancellationRequested || key != _publishedPreviewKey
                || !ReferenceEquals(key.Frame, CurrentFrame) || !ReferenceEquals(displayed, _previewRenderedFrame)) return false;
            if (band is not { } selected)
            {
                StatusText = Loc.T("选区颜色接近中性，请选择色彩更明显的区域。");
                return false;
            }

            SelectedHslBandIndex = (int)selected;
            StatusText = Loc.F($"已选中颜色：{HslGroups[0].Rows[(int)selected].Label}");
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!cts.IsCancellationRequested) StatusText = Loc.T("采样失败：") + ex.Message;
            return false;
        }
        finally
        {
            if (ReferenceEquals(_hslSample, cts)) _hslSample = null;
        }
    }

    private HslBand? SampleBeforeHsl(PreparedPreviewKey key, FrameParams p,
        (double X, double Y, double W, double H)? box, TiffInputAssumption assumption,
        (double X, double Y, double W, double H) rect, CancellationToken ct)
    {
        // Hue edits can move a color into another range on screen. Classify the
        // same area at the input of the mixer so its original control stays reachable.
        p.Hsl = default;
        _previewRenderLane.Wait(ct);
        try
        {
            return WithPhotoSource(key, p, box, assumption, ct, retain: true, (source, boxed, reuseFilm) =>
            {
                if (reuseFilm && FilmPreviewCacheEnabled && _filmPreviews.TryRenderNegativePreview(source, boxed,
                    key.Pipeline, ColorManagement, ct, key.Source, PreviewMaxEdge, out var proxy, out _))
                    return HslMixer.PickBand(proxy, rect, p.ResolvedOutputSpace);

                var positive = RenderPhotoMaster(source, boxed, key.Pipeline, ct, key.Source, reuseFilm);
                return HslMixer.PickBand(positive, rect, p.ResolvedOutputSpace);
            });
        }
        finally { _previewRenderLane.Release(); }
    }

    private void CancelHslSample() => _hslSample?.Cancel();

    private IReadOnlyList<HslSliderGroup> CreateHslGroups()
    {
        string[] labels = ["红色", "橙色", "黄色", "绿色", "青色", "蓝色", "紫色", "洋红"];
        Color[] colors = [Color.Parse("#DF5357"), Color.Parse("#ED914D"), Color.Parse("#E1C94F"), Color.Parse("#6EBA63"),
            Color.Parse("#49BCC0"), Color.Parse("#5B90E2"), Color.Parse("#9472D8"), Color.Parse("#D66AA9")];
        Color dark = Color.Parse("#292D34"), gray = Color.Parse("#777D86"), light = Color.Parse("#EBEDF0");

        return new[] { "色相", "饱和度", "明度" }.Select((caption, index) => new HslSliderGroup(Loc.T(caption),
            Enum.GetValues<HslBand>().Select(band =>
            {
                int i = (int)band;
                Color color = colors[i];
                var (start, end) = (HslAttribute)index switch
                {
                    HslAttribute.Hue => (colors[(i + colors.Length - 1) % colors.Length], colors[(i + 1) % colors.Length]),
                    HslAttribute.Saturation => (gray, color),
                    _ => (Mix(color, dark), Mix(color, light)),
                };
                var track = new LinearGradientBrush
                {
                    StartPoint = new(0, 0.5, Avalonia.RelativeUnit.Relative),
                    EndPoint = new(1, 0.5, Avalonia.RelativeUnit.Relative),
                    GradientStops = [new(start, 0), new(index == (int)HslAttribute.Saturation ? Mix(gray, color) : color, 0.5), new(end, 1)],
                };
                return new HslSlider(this, band, (HslAttribute)index, Loc.T(labels[i]), new SolidColorBrush(color), track);
            }).ToArray())).ToArray();

        static Color Mix(Color a, Color b) => Color.FromRgb((byte)((a.R + b.R) / 2), (byte)((a.G + b.G) / 2), (byte)((a.B + b.B) / 2));
    }

    internal enum HslAttribute { Hue, Saturation, Lightness }

    public sealed record HslSliderGroup(string Caption, IReadOnlyList<HslSlider> Rows, bool ShowCaption = true);

    public sealed class HslSlider : ObservableObject
    {
        private readonly MainViewModel _owner;
        private readonly HslAttribute _attribute;

        internal HslSlider(MainViewModel owner, HslBand band, HslAttribute attribute, string label, IBrush swatch, IBrush track)
        {
            _owner = owner;
            _attribute = attribute;
            Band = band;
            Label = label;
            Swatch = swatch;
            Track = track;
        }

        public HslBand Band { get; }
        public string Label { get; }
        public IBrush Swatch { get; }
        public IBrush Track { get; }
        public bool IsSelected => _owner.SelectedHslBandIndex == (int)Band;
        public double Value
        {
            get
            {
                HslAdjustment adjustment = _owner._hsl[Band];
                return 100 * (_attribute switch
                {
                    HslAttribute.Hue => adjustment.Hue,
                    HslAttribute.Saturation => adjustment.Saturation,
                    _ => adjustment.Lightness,
                });
            }
            set
            {
                if (value == Value) return;
                HslAdjustment adjustment = _owner._hsl[Band];
                _owner.SelectedHslBandIndex = (int)Band;
                _owner.EditHsl(Band, _attribute switch
                {
                    HslAttribute.Hue => adjustment with { Hue = value / 100 },
                    HslAttribute.Saturation => adjustment with { Saturation = value / 100 },
                    _ => adjustment with { Lightness = value / 100 },
                });
            }
        }

        internal void NotifyValue() => OnPropertyChanged(nameof(Value));
        internal void NotifySelection() => OnPropertyChanged(nameof(IsSelected));
    }
}

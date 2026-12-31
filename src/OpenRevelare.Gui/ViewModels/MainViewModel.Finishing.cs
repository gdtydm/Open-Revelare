using OpenRevelare.Core;
using OpenRevelare.Gui.Services;

namespace OpenRevelare.Gui.ViewModels;

public partial class MainViewModel
{
    private FinishingModule _bypassedFinishingModules;

    public bool CanCompareFinishing => HasImage && !IsLibraryMode && !_showingNegative;

    /// <summary>Temporary comparison of the positive. Stored edits and export still use the frame settings.</summary>
    public bool FinishingPreviewApplied
    {
        get => !_showingBeforeEdits;
        set
        {
            if (!SetFinishingPreviewApplied(value)) return;
            RenderNow();
        }
    }

    public bool FinishingExposureEnabled
    {
        get => IsFinishingEnabled(FinishingModule.Exposure);
        set => SetFinishingEnabled(FinishingModule.Exposure, value);
    }

    public bool FinishingContrastEnabled
    {
        get => IsFinishingEnabled(FinishingModule.Contrast);
        set => SetFinishingEnabled(FinishingModule.Contrast, value);
    }

    public bool FinishingSaturationEnabled
    {
        get => IsFinishingEnabled(FinishingModule.Saturation);
        set => SetFinishingEnabled(FinishingModule.Saturation, value);
    }

    public bool FinishingWhiteBalanceEnabled
    {
        get => IsFinishingEnabled(FinishingModule.WhiteBalance);
        set => SetFinishingEnabled(FinishingModule.WhiteBalance, value);
    }

    public bool FinishingToneEnabled
    {
        get => IsFinishingEnabled(FinishingModule.Tone);
        set => SetFinishingEnabled(FinishingModule.Tone, value);
    }

    public bool FinishingCurvesEnabled
    {
        get => IsFinishingEnabled(FinishingModule.Curves);
        set => SetFinishingEnabled(FinishingModule.Curves, value);
    }

    public bool FinishingHslEnabled
    {
        get => IsFinishingEnabled(FinishingModule.Hsl);
        set => SetFinishingEnabled(FinishingModule.Hsl, value);
    }

    private bool IsFinishingEnabled(FinishingModule module) => (_bypassedFinishingModules & module) == 0;

    private void SetFinishingEnabled(FinishingModule module, bool enabled)
    {
        var bypassed = enabled ? _bypassedFinishingModules & ~module : _bypassedFinishingModules | module;
        if (_bypassedFinishingModules == bypassed) return;
        CommitUndo();
        LoadFinishingModules(bypassed);
        ScheduleFinishingRender();
    }

    private void LoadFinishingModules(FinishingModule bypassed)
    {
        if (_bypassedFinishingModules == bypassed) return;
        _bypassedFinishingModules = bypassed;
        OnPropertyChanged(nameof(FinishingExposureEnabled));
        OnPropertyChanged(nameof(FinishingContrastEnabled));
        OnPropertyChanged(nameof(FinishingSaturationEnabled));
        OnPropertyChanged(nameof(FinishingWhiteBalanceEnabled));
        OnPropertyChanged(nameof(FinishingToneEnabled));
        OnPropertyChanged(nameof(FinishingCurvesEnabled));
        OnPropertyChanged(nameof(FinishingHslEnabled));
    }

    private bool SetFinishingPreviewApplied(bool applied)
    {
        if (FinishingPreviewApplied == applied) return false;
        _showingBeforeEdits = !applied;
        CancelHslSample();
        OnPropertyChanged(nameof(FinishingPreviewApplied));
        StatusText = Loc.T(applied ? "正在预览成片效果" : "正在预览成片调整前");
        return true;
    }

    private void ScheduleFinishingRender()
    {
        if (!_suppressRender) SetFinishingPreviewApplied(true);
        ScheduleRender();
    }

    private FrameParams WithFinishingComparison(FrameParams parameters)
    {
        if (_showingBeforeEdits) parameters.BypassedFinishingModules = FinishingModule.All;
        return parameters;
    }
}

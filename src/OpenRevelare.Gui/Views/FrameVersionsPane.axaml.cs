using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using OpenRevelare.Core;
using OpenRevelare.Gui.Models;
using OpenRevelare.Gui.Services;
using OpenRevelare.Gui.ViewModels;

namespace OpenRevelare.Gui.Views;

public sealed record FrameVersionRow(FrameEditVersion Version, string Label, bool CanRestore, bool IsCurrent,
    string? Details = null)
{
    public bool IsSnapshot => Version.Name is not null;
    public bool HasDetails => Details is not null;
    public string Time => Version.CreatedAt.ToLocalTime().ToString("t");
    public string AccessibleName => HasDetails ? $"{Label}\n{Details}" : Label;
    public string Tooltip => CanRestore
        ? $"{AccessibleName}\n{Version.CreatedAt.ToLocalTime():G}"
        : $"{AccessibleName}\n{Loc.T("胶片类型或拆帧区域已改变，无法恢复此编辑状态。")}";
}

public partial class FrameVersionsPane : UserControl
{
    internal event Action? CloseRequested;
    internal event Action<RollFrame, string?>? SnapshotRequested;
    internal event Action<RollFrame, FrameEditVersion>? RestoreRequested;
    internal event Action<RollFrame, FrameEditVersion>? DeleteRequested;

    private RollFrame? _frame;

    public FrameVersionsPane() => InitializeComponent();

    internal void ShowFrame(RollFrame? frame, bool canEdit)
    {
        if (!ReferenceEquals(_frame, frame))
        {
            CancelNaming();
            VersionScroll.Offset = default;
            _frame = frame;
        }
        FrameName.Text = frame?.Label;
        if (frame is not null) ToolTip.SetTip(FrameName, frame.Label);
        VersionContent.IsEnabled = canEdit;
        var snapshots = frame?.EditVersions.Where(v => v.Name is not null).Reverse()
            .Select(v => CreateRow(v, v.Name!, frame.Params, FrameEditVersion.SameEdits(v.Params, frame.Params)))
            .ToArray() ?? [];
        var history = frame?.EditVersions.Where(v => v.Name is null).ToArray() ?? [];
        int current = frame is null ? -1 : Array.FindLastIndex(history,
            v => FrameEditVersion.SameEdits(v.Params, frame.Params));
        SetRows(Snapshots, snapshots);
        SetRows(History, frame is null ? [] : history.Select((v, i) =>
        {
            // Compare chronological steps before displaying them newest first. Named snapshots
            // are bookmarks and never become the predecessor of a history step.
            var (label, details) = FrameHistoryDescription.Describe(i == 0 ? null : history[i - 1].Params, v.Params);
            return new FrameVersionRow(v, label, v.CanRestoreTo(frame.Params), i == current, details);
        }).Reverse().Take(Settings.Current.FrameHistorySteps).ToArray());
        EmptySnapshots.IsVisible = snapshots.Length == 0;
        EmptyHistory.IsVisible = history.Length == 0;
        if (frame is not null && SnapshotEditor.IsVisible)
            SnapshotName.Watermark = MainViewModel.NextFrameSnapshotName(frame);
    }

    private static FrameVersionRow CreateRow(FrameEditVersion version, string label, FrameParams target, bool isCurrent) =>
        new(version, label, version.CanRestoreTo(target), isCurrent);

    private static void SetRows(ItemsControl list, FrameVersionRow[] rows)
    {
        if (list.ItemsSource is not FrameVersionRow[] current || !current.SequenceEqual(rows))
            list.ItemsSource = rows;
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    private void OnStartNamingClick(object? sender, RoutedEventArgs e)
    {
        if (_frame is not { } frame || !VersionContent.IsEnabled) return;
        SnapshotName.Watermark = MainViewModel.NextFrameSnapshotName(frame);
        SnapshotEditor.IsVisible = true;
        SnapshotName.Focus();
    }

    private void CancelNaming()
    {
        SnapshotEditor.IsVisible = false;
        SnapshotName.Text = "";
    }

    private void OnCancelNamingClick(object? sender, RoutedEventArgs e) => CancelNaming();

    private void OnNameKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Return) SaveSnapshot();
        else if (e.Key == Key.Escape) CancelNaming();
        else return;
        e.Handled = true;
    }

    private void OnSaveClick(object? sender, RoutedEventArgs e) => SaveSnapshot();

    private void SaveSnapshot()
    {
        if (_frame is not { } frame || !VersionContent.IsEnabled || !SnapshotEditor.IsVisible) return;
        string? name = SnapshotName.Text;
        CancelNaming();
        SnapshotRequested?.Invoke(frame, name);
    }

    private void OnRestoreClick(object? sender, RoutedEventArgs e)
    {
        if (_frame is { } frame && sender is Button { DataContext: FrameVersionRow { CanRestore: true } row })
            RestoreRequested?.Invoke(frame, row.Version);
    }

    private void OnDeleteClick(object? sender, RoutedEventArgs e)
    {
        if (_frame is { } frame && sender is Button { DataContext: FrameVersionRow { IsSnapshot: true } row })
            DeleteRequested?.Invoke(frame, row.Version);
    }
}

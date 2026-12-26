using Avalonia.Interactivity;
using OpenRevelare.Core;
using OpenRevelare.Gui.Services;

namespace OpenRevelare.Gui.Views;

public partial class MainWindow
{
    private static string PresetFolder => Path.Combine(Settings.ConfigDir, "scene-presets");

    private void WireFrameVersionsPane()
    {
        FrameHistoryPane.CloseRequested += () => SetFrameVersionsOpen(false);
        FrameHistoryPane.SnapshotRequested += async (frame, name) =>
        {
            if (Vm is { } vm) await vm.SaveFrameSnapshotAsync(frame, name);
        };
        FrameHistoryPane.RestoreRequested += (frame, version) =>
        {
            if (Vm is not { CanUseFrameVersions: true } vm || vm.CurrentFrame != frame) return;
            ExitMode();
            vm.RestoreFrameVersion(frame, version);
        };
        FrameHistoryPane.DeleteRequested += async (frame, version) =>
        {
            if (Vm is { CanUseFrameVersions: true } vm && vm.CurrentFrame == frame &&
                version.Name is { } name && await ConfirmDeleteSavedEditAsync(name))
                await vm.DeleteFrameSnapshotAsync(frame, version);
        };
    }

    private void OnFrameVersionsClick(object? sender, RoutedEventArgs e) =>
        SetFrameVersionsOpen(!FrameHistoryPane.IsVisible);

    private void SetFrameVersionsOpen(bool open)
    {
        if (open && Vm is { CanUseFrameVersions: true, CurrentFrame: { } frame } vm)
        {
            vm.GetFrameVersions(frame); // Finish the pending edit so its row is available immediately.
            FrameHistoryPane.IsVisible = true;
            RefreshFrameVersionsPane();
        }
        else
        {
            FrameHistoryPane.IsVisible = false;
            FrameHistoryPane.ShowFrame(null, canEdit: false);
        }
        FrameVersionsButton.IsChecked = FrameHistoryPane.IsVisible;
        UpdateWorkspaceLayout();
    }

    private void RefreshFrameVersionsPane()
    {
        if (FrameHistoryPane.IsVisible)
            FrameHistoryPane.ShowFrame(Vm?.CurrentFrame, Vm?.CanUseFrameVersions == true);
    }

    private async void OnScenePresetsClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { CanUseFrameVersions: true, CurrentFrame: { } frame } vm) return;
        try
        {
            var presets = Directory.Exists(PresetFolder)
                ? Directory.EnumerateFiles(PresetFolder, "*.json")
                    .Select(path => (Path: path, Preset: ScenePreset.Load(path)))
                    .OrderBy(e => e.Preset.Name, StringComparer.CurrentCultureIgnoreCase)
                    .ThenByDescending(e => e.Preset.CreatedAt).ToArray()
                : [];
            var rows = presets.Select(e => new SavedEditsDialog.Row(e.Preset.Name,
                e.Preset.CreatedAt.ToLocalTime().ToString("G"), CanDelete: true)).ToArray();
            var dialog = new SavedEditsDialog(Loc.T("成片预设"),
                Loc.T("预设保存白平衡、曝光、影调、饱和度和曲线，可在本机跨工程使用。"),
                Loc.T("暂无成片预设。"), rows, Loc.T("保存预设…"), Loc.T("应用到本帧"));
            var choice = await dialog.ShowDialog<SavedEditsDialog.Choice?>(this);
            if (choice is null || vm.CurrentFrame != frame || !vm.CanUseFrameVersions) return;

            if (choice.Operation == SavedEditsDialog.Operation.Save)
            {
                string? name = await new PromptDialog(Loc.T("保存预设…"), Loc.T("预设名称"), "")
                    .ShowDialog<string?>(this);
                if (string.IsNullOrWhiteSpace(name) || vm.CurrentFrame != frame || !vm.CanUseFrameVersions) return;
                Directory.CreateDirectory(PresetFolder);
                vm.CaptureScenePreset(name).Save(Path.Combine(PresetFolder, Guid.NewGuid().ToString("N") + ".json"));
                vm.StatusText = Loc.T("已保存成片预设。");
            }
            else if (presets.ElementAtOrDefault(choice.Index) is { Preset: { } preset, Path: { } path })
            {
                if (choice.Operation == SavedEditsDialog.Operation.Apply)
                    vm.ApplyScenePreset(frame, preset);
                else if (await ConfirmDeleteSavedEditAsync(preset.Name))
                {
                    File.Delete(path);
                    vm.StatusText = Loc.T("已删除成片预设。");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or System.Text.Json.JsonException or InvalidOperationException or ArgumentException or FormatException)
        {
            await new InfoDialog(Loc.T("成片预设"), ex.Message).ShowDialog(this);
        }
    }

    private async Task<bool> ConfirmDeleteSavedEditAsync(string name)
    {
        bool confirmed = false;
        await new InfoDialog(Loc.T("删除"), Loc.F($"要删除「{name}」吗？"))
            .WithAction(Loc.T("删除"), Loc.T("取消"), () => confirmed = true, isDefault: false)
            .ShowDialog(this);
        return confirmed;
    }
}

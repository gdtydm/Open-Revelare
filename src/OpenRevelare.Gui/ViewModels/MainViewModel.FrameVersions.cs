using OpenRevelare.Core;
using OpenRevelare.Gui.Models;
using OpenRevelare.Gui.Services;

namespace OpenRevelare.Gui.ViewModels;

public partial class MainViewModel
{
    public bool CanUseFrameVersions => CurrentFrame is not null && HasImage && _paramsLoaded
        && !IsBusy && !HasLongTask && !IsLibraryMode && DustHistory is null;

    internal event Action? CurrentFrameVersionsChanged;

    private void RecordFrameHistory(RollSnapshot before, RollSnapshot after)
    {
        if (!before.Frames.SequenceEqual(after.Frames)) return;
        bool recorded = false;
        bool currentChanged = false;
        int steps = Settings.Current.FrameHistorySteps;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        for (int i = 0; i < after.Frames.Length; i++)
        {
            FrameParams previous = before.Params[i], next = after.Params[i];
            if (FrameEditVersion.SameEdits(previous, next)) continue;
            List<FrameEditVersion> versions = after.Frames[i].EditVersions;
            FrameEditVersion? last = versions.FindLast(version => version.Name is null);
            if (last is null || !FrameEditVersion.SameEdits(last.Params, previous))
                versions.Add(FrameEditVersion.Capture(null, now, previous));
            versions.Add(FrameEditVersion.Capture(null, now, next));
            after.Frames[i].TrimHistory(steps);
            recorded = true;
            currentChanged |= after.Frames[i] == CurrentFrame;
        }
        if (recorded && !_projectSession.IsProjectDirty) MarkRollDirty();
        if (currentChanged) CurrentFrameVersionsChanged?.Invoke();
    }

    internal void ApplyFrameHistoryLimit()
    {
        int steps = Settings.Current.FrameHistorySteps;
        bool trimmed = false;
        foreach (var frame in Frames) trimmed |= frame.TrimHistory(steps);
        if (trimmed) MarkRollDirty();
        CurrentFrameVersionsChanged?.Invoke();
    }

    internal IReadOnlyList<FrameEditVersion> GetFrameVersions(RollFrame owner)
    {
        if (CurrentFrame != owner || !CanUseFrameVersions) return [];
        CommitUndo();
        return owner.EditVersions.ToArray();
    }

    internal static string NextFrameSnapshotName(RollFrame owner)
    {
        var names = new HashSet<string?>(owner.EditVersions.Select(version => version.Name),
            StringComparer.OrdinalIgnoreCase);
        for (int number = 1; ; number++)
        {
            string candidate = Loc.F($"快照{number}");
            if (!names.Contains(candidate)) return candidate;
        }
    }

    internal async Task SaveFrameSnapshotAsync(RollFrame owner, string? name)
    {
        if (CurrentFrame != owner || !CanUseFrameVersions) return;
        CommitUndo();
        string snapshotName = string.IsNullOrWhiteSpace(name) ? NextFrameSnapshotName(owner) : name.Trim();
        owner.EditVersions.Add(FrameEditVersion.Capture(snapshotName, DateTimeOffset.UtcNow, CurrentParamsForStorage()));
        MarkRollDirty();
        CurrentFrameVersionsChanged?.Invoke();
        if (await FlushRollAsync()) StatusText = Loc.T("已保存本帧快照。");
    }

    internal async Task DeleteFrameSnapshotAsync(RollFrame owner, FrameEditVersion version)
    {
        if (CurrentFrame != owner || !CanUseFrameVersions || version.Name is null ||
            !owner.EditVersions.Remove(version)) return;
        MarkRollDirty();
        CurrentFrameVersionsChanged?.Invoke();
        if (await FlushRollAsync()) StatusText = Loc.T("已删除快照。");
    }

    internal void RestoreFrameVersion(RollFrame owner, FrameEditVersion version)
    {
        if (CurrentFrame != owner || !CanUseFrameVersions || !owner.EditVersions.Contains(version)) return;
        FrameParams current = CurrentParamsForStorage();
        if (!version.CanRestoreTo(current))
        {
            StatusText = Loc.T("胶片类型或拆帧区域已改变，无法恢复此编辑状态。");
            return;
        }
        ApplyFrameVersion(owner, version.RestoreTo(current));
        StatusText = Loc.T("已恢复本帧编辑状态。");
    }

    internal ScenePreset CaptureScenePreset(string name)
    {
        var scene = new FrameParams();
        FrameEditVersion.CopyScene(CurrentParamsForStorage(), scene);
        return new ScenePreset(name.Trim(), DateTimeOffset.UtcNow, scene);
    }

    internal void ApplyScenePreset(RollFrame owner, ScenePreset preset)
    {
        if (CurrentFrame != owner || !CanUseFrameVersions) return;
        FrameParams next = CurrentParamsForStorage();
        FrameEditVersion.CopyScene(preset.Params, next);
        ApplyFrameVersion(owner, next);
        StatusText = Loc.F($"已应用成片预设：{preset.Name}");
    }

    private void ApplyFrameVersion(RollFrame owner, FrameParams next)
    {
        CommitUndo();
        if (FrameEditVersion.SameEdits(owner.Params, next)) return;
        owner.Params = next;
        LoadParams(next);
        SetThumbnail(owner, null);
        MarkEdit();
        CommitUndo();
        RestartThumbnails();
    }
}

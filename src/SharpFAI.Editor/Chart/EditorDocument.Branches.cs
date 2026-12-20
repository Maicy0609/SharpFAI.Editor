using Newtonsoft.Json.Linq;
using SharpFAI.ChartComposition;
using SharpFAI.Editor.Chart.Branches;

namespace SharpFAI.Editor.Chart;

internal sealed partial class EditorDocument
{
    internal readonly record struct BranchDraft(string Id, EditorDocument Document);

    internal bool HasBranchAuthoring => _branchWorkspace is not null;
    internal bool IsBranchDocument => _branchDocument;
    internal IReadOnlyList<BranchTrack> Branches =>
        _branchWorkspace is null ? [] : _branchWorkspace.Branches.ToArray();
    internal IReadOnlyList<string> BranchDiagnostics => _branchWorkspace?.Diagnostics ?? [];

    internal BranchTrack? FindBranch(string id) =>
        _branchWorkspace?.Branches.FirstOrDefault(branch => branch.Id == id);

    internal int BranchCountAt(int floor) =>
        _branchWorkspace?.Branches.Count(branch => branch.AnchorFloor == floor) ?? 0;

    internal bool HasInvalidBranchAnchorAt(int floor) =>
        _branchWorkspace?.Branches.Any(branch => branch.AnchorFloor == floor && !branch.AnchorValid) == true;

    internal void EnableBranchAuthoring()
    {
        if (_branchDocument)
            throw new InvalidOperationException("A branch document cannot create nested branches.");
        if (_branchWorkspace is not null)
            return;
        _branchWorkspace = BranchWorkspaceData.Create(_level.root);
        SyncBranchAuthoring();
    }

    internal void AddBranch(BranchTrack branch)
    {
        if (_branchDocument)
            throw new InvalidOperationException("A branch document cannot create nested branches.");
        EnsureBranchAuthoring();
        int index = _branchWorkspace!.Branches.Count;
        Apply(new(
            () =>
            {
                if (index == _branchWorkspace.Branches.Count)
                    _branchWorkspace.Branches.Add(branch);
                else
                    _branchWorkspace.Branches.Insert(index, branch);
                SyncBranchAuthoring();
            },
            () =>
            {
                _branchWorkspace.Branches.RemoveAll(item => item.Id == branch.Id);
                SyncBranchAuthoring();
            },
            false, EditorOnly: true));
    }

    internal void RemoveBranch(string id)
    {
        if (_branchWorkspace?.Branches.FindIndex(branch => branch.Id == id) is not int index || index < 0)
            return;
        BranchTrack removed = _branchWorkspace.Branches[index];
        Apply(new(
            () =>
            {
                _branchWorkspace.Branches.RemoveAt(index);
                SyncBranchAuthoring();
            },
            () =>
            {
                _branchWorkspace.Branches.Insert(index, removed);
                SyncBranchAuthoring();
            },
            false, EditorOnly: true));
    }

    internal bool UpdateBranch(BranchTrack branch)
    {
        if (_branchWorkspace?.Branches.FindIndex(item => item.Id == branch.Id) is not int index || index < 0)
            return false;
        BranchTrack previous = _branchWorkspace.Branches[index];
        if (previous == branch)
            return true;
        Apply(new(
            () =>
            {
                _branchWorkspace.Branches[index] = branch;
                SyncBranchAuthoring();
            },
            () =>
            {
                _branchWorkspace.Branches[index] = previous;
                SyncBranchAuthoring();
            },
            false, EditorOnly: true));
        return true;
    }

    internal bool SetBranchAnchor(string id, int floor) =>
        floor > 0 && floor <= LastFloor && FindBranch(id) is { } branch &&
        UpdateBranch(branch with { AnchorFloor = floor, AnchorValid = true });

    internal bool SetBranchStartMode(string id, bool firstHitAligned) =>
        FindBranch(id) is { } branch &&
        UpdateBranch(branch with
        {
            StartMode = firstHitAligned ? BranchTrack.AnchorFirstHitMode : BranchTrack.AnchorRelativeMode,
        });

    internal void SetBranchHitsoundVolume(string id, int volume, object group)
    {
        if (_branchWorkspace?.Branches.FindIndex(branch => branch.Id == id) is not int index || index < 0)
            return;
        BranchTrack before = _branchWorkspace.Branches[index];
        int next = Math.Clamp(volume, 0, 100);
        if (before.HitsoundVolume == next)
            return;
        BranchTrack after = before with { HitsoundVolume = next };
        Apply(new(
            () =>
            {
                _branchWorkspace.Branches[index] = after;
                SyncBranchAuthoring();
            },
            () =>
            {
                _branchWorkspace.Branches[index] = before;
                SyncBranchAuthoring();
            },
            false, EditorOnly: true, Group: group));
    }

    internal void SetBranchPresentation(string id, BranchPresentation presentation, object group)
    {
        if (_branchWorkspace?.Branches.FindIndex(branch => branch.Id == id) is not int index || index < 0)
            return;
        BranchTrack before = _branchWorkspace.Branches[index];
        BranchPresentation next = presentation with
        {
            X = double.IsFinite(presentation.X) ? presentation.X : before.Presentation.X,
            Y = double.IsFinite(presentation.Y) ? presentation.Y : before.Presentation.Y,
            Opacity = Math.Clamp(presentation.Opacity, 0, 100),
            Scale = Math.Clamp(presentation.Scale, 1, 1000),
            Rotation = double.IsFinite(presentation.Rotation) ? presentation.Rotation : before.Presentation.Rotation,
        };
        if (before.Presentation == next)
            return;
        BranchTrack after = before with { Presentation = next };
        Apply(new(
            () =>
            {
                _branchWorkspace.Branches[index] = after;
                SyncBranchAuthoring();
            },
            () =>
            {
                _branchWorkspace.Branches[index] = before;
                SyncBranchAuthoring();
            },
            false, EditorOnly: true, Group: group));
    }

    internal bool CommitBranchSource(string id, JObject source)
    {
        BranchTrack? branch = FindBranch(id);
        if (branch is null)
            return false;
        return UpdateBranch(WithBranchSource(branch, (JObject)source.DeepClone()));
    }

    private static BranchTrack WithBranchSource(BranchTrack branch, JObject source)
    {
        source.Remove(BranchWorkspaceData.RootKey);
        source.Remove("sharpFaiBranches");
        return branch with { Revision = branch.Revision + 1, Source = source };
    }

    internal IReadOnlyList<BranchTrack> SnapshotBranches(BranchDraft? draft)
    {
        var branches = Branches;
        if (draft is not { } active) return branches;
        return branches.Select(branch => branch.Id == active.Id
            ? WithBranchSource(branch, active.Document.SnapshotForPlayback().root)
            : branch).ToArray();
    }

    internal JObject BuildBranchRootForExport(string id, BranchDraft? draft = null)
    {
        BranchTrack branch = FindBranch(id) ?? throw new InvalidOperationException("The branch no longer exists.");
        JObject root = draft is { } active && active.Id == id
            ? (JObject)active.Document.SnapshotForPlayback().root.DeepClone()
            : (JObject)branch.Source.DeepClone();
        root.Remove(BranchWorkspaceData.RootKey);
        root.Remove("sharpFaiBranches");
        return root;
    }

    internal JObject BuildRootForWrite(BranchDraft? draft = null)
    {
        if (_branchWorkspace is null)
            return _level.root;
        _branchWorkspace.UpdateMainSource(_level.root);
        return _branchWorkspace.BuildCompositionRoot(SnapshotBranches(draft));
    }

    internal BranchCompositionResult ComposeBranches(IReadOnlyList<BranchTrack> branches)
    {
        if (_branchWorkspace is null)
            throw new InvalidOperationException("This chart has no branch tracks to export.");
        _branchWorkspace.UpdateMainSource(_level.root);
        return _branchWorkspace.Compose(branches);
    }

    internal JObject BuildRootForBackup(BranchDraft? draft = null)
    {
        var root = (JObject)_level.root.DeepClone();
        if (_branchWorkspace is not null)
        {
            _branchWorkspace.UpdateMainSource(_level.root);
            root[BranchWorkspaceData.RootKey] = _branchWorkspace.CreateJson(SnapshotBranches(draft));
        }
        return root;
    }

    internal string NextBranchName(string prefix = "分轨 ")
    {
        int number = 1;
        while (_branchWorkspace?.Branches.Any(branch =>
                   string.Equals(branch.Name, prefix + number, StringComparison.Ordinal)) == true)
            number++;
        return prefix + number;
    }

    private void EnsureBranchAuthoring()
    {
        if (_branchWorkspace is null)
            _branchWorkspace = BranchWorkspaceData.Create(_level.root);
    }

    private void SyncBranchAuthoring()
    {
        if (_branchWorkspace is null)
            return;
        _branchWorkspace.UpdateMainSource(_level.root);
        _level.root[BranchWorkspaceData.RootKey] = _branchWorkspace.CreateJson();
    }

    private BranchTrack[]? CaptureBranches() =>
        _branchWorkspace is null ? null : _branchWorkspace.Branches.ToArray();

    private void RestoreBranches(IReadOnlyList<BranchTrack>? branches)
    {
        if (branches is null)
            return;
        EnsureBranchAuthoring();
        List<BranchTrack> current = _branchWorkspace!.Branches;
        current.Clear();
        current.AddRange(branches);
        SyncBranchAuthoring();
    }
}

using Newtonsoft.Json.Linq;
using SharpFAI.Editor.Chart;
using SharpFAI.Editor.Chart.Branches;
using SharpFAI.Player.Engine;
using SharpFAI.Serialization;

namespace SharpFAI.Editor.Storage;

internal static class BranchChartStorage
{
    internal static BranchTrack Import(EditorDocument main, string path, int anchorFloor)
    {
        if (main.IsBranchDocument)
            throw new InvalidOperationException("A branch cannot contain nested branches.");
        if (anchorFloor <= 0 || anchorFloor > main.LastFloor)
            throw new ArgumentOutOfRangeException(nameof(anchorFloor));

        // Import the playable chart, even when it was exported by an editor with
        // authoring data. A branch must not acquire another branch workspace.
        JObject root = (JObject)new Level(path, compactTwirls: false).root.DeepClone();
        if (root["angleData"] is not JArray && root["pathData"] is not JValue { Type: JTokenType.String })
            throw new InvalidDataException("The chart must contain angleData or pathData.");
        root.Remove(BranchWorkspaceData.RootKey);
        root.Remove("sharpFaiBranches");
        root = EditorDocument.CreateBranchDocument(path, root).SnapshotForPlayback().root;

        string id = Guid.NewGuid().ToString("N");
        string sourceDirectory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        string targetDirectory = Path.GetDirectoryName(main.PlaybackPath)!;
        string prefix = Path.Combine("branch-assets", id);
        CopyAssets(root, sourceDirectory, targetDirectory, prefix);
        // An imported chart was aligned as a standalone level, so its first hit belongs on the
        // anchor; pivot alignment would delay it by the whole opening sweep.
        var branch = BranchTrack.Create(id, Path.GetFileNameWithoutExtension(path), anchorFloor, root)
            with { Source = root, StartMode = BranchTrack.AnchorFirstHitMode };
        main.AddBranch(branch);
        return branch;
    }

    private static void CopyAssets(JObject root, string sourceDirectory, string targetDirectory, string prefix)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var paths = new Dictionary<string, string>(comparer);
        var usedNames = new HashSet<string>(comparer);
        var copied = new List<string>();
        try
        {
            foreach (JValue reference in EditorFileStorage.AssetReferences(root))
            {
                if (reference.Value is not string name || string.IsNullOrWhiteSpace(name)) continue;
                string source = Path.GetFullPath(name, sourceDirectory);
                if (ReferenceEquals(reference, root["settings"]?["songFilename"]))
                    source = LevelAudioLocator.Find(new Level(root.ToObject<Dictionary<string, object>>()!),
                        Path.Combine(sourceDirectory, "level.adofai")) ?? source;
                // Names for built-in resources, and missing source resources, remain intact.
                if (!File.Exists(source)) continue;
                if (!paths.TryGetValue(source, out string? relative))
                {
                    string local = Path.GetRelativePath(sourceDirectory, source);
                    if (!EditorDocument.IsLocalAsset(local)) local = Path.Combine("external", Path.GetFileName(source));
                    string candidate = local;
                    for (int suffix = 2; !usedNames.Add(candidate); suffix++)
                        candidate = Path.Combine(Path.GetDirectoryName(local) ?? "",
                            Path.GetFileNameWithoutExtension(local) + "-" + suffix + Path.GetExtension(local));
                    relative = Path.Combine(prefix, candidate);
                    string target = Path.Combine(targetDirectory, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    using var input = File.OpenRead(source);
                    using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    copied.Add(target);
                    input.CopyTo(output);
                    paths.Add(source, relative);
                }
                reference.Value = relative.Replace('\\', '/');
            }
        }
        catch
        {
            foreach (string file in copied)
            {
                try { File.Delete(file); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
            throw;
        }
    }
}

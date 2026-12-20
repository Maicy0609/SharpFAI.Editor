using Newtonsoft.Json.Linq;
using NUnit.Framework;
using SharpFAI.Editor.Chart;
using SharpFAI.Editor.Chart.Branches;
using SharpFAI.Editor.Storage;

namespace SharpFAI.Editor.Tests;

public sealed class BranchChartStorageTests
{
    private DirectoryInfo _directory = null!;

    [SetUp]
    public void SetUp() => _directory = Directory.CreateTempSubdirectory("sharpfai-branch-import-");

    [TearDown]
    public void TearDown() => _directory.Delete(recursive: true);

    [Test]
    public void ImportEditExportIncludesTheCurrentDraftAndAssetsWithoutChangingTheOriginal()
    {
        string source = FilePath("original/existing.adofai");
        var root = BranchCompositionTests.MainChart();
        root["settings"]!["songFilename"] = "assets/song.mp3";
        root["settings"]!["bgVideo"] = "assets/background.mp4";
        root["settings"]!["offset"] = 123;
        root["customMetadata"] = new JObject { ["keep"] = true };
        root["actions"] = new JArray(new JObject
        {
            ["floor"] = 1, ["eventType"] = "MoveCamera", ["duration"] = 2,
            ["position"] = new JArray(4, 5),
        });
        root["decorations"] = new JArray(new JObject
        {
            ["floor"] = 0, ["eventType"] = "AddDecoration", ["decorationImage"] = "assets/tile.png",
        });
        WriteAsset("original/assets/song.ogg", "music");
        WriteAsset("original/assets/background.mp4", "video");
        WriteAsset("original/assets/tile.png", "image");
        EditorFileStorage.WriteChart(source, root, overwrite: false);
        string original = File.ReadAllText(source);
        var main = EditorDocument.FromRoot(FilePath("working/main.adofai"), BranchCompositionTests.MainChart());
        BranchTrack branch = BranchChartStorage.Import(main, source, 2);
        Assert.Multiple(() =>
        {
            Assert.That(branch.Name, Is.EqualTo("existing"));
            Assert.That(branch.AnchorFloor, Is.EqualTo(2));
            Assert.That(branch.StartMode, Is.EqualTo(BranchTrack.AnchorFirstHitMode),
                "An imported standalone chart keeps its alignment by aligning its first hit to the anchor.");
            Assert.That(branch.Source["settings"]!["offset"]!.Value<int>(), Is.EqualTo(123));
            Assert.That(branch.Source["settings"]!["songFilename"]!.Value<string>(), Does.EndWith("assets/song.ogg"));
            Assert.That(branch.Source["actions"]![0]!["eventType"]!.Value<string>(), Is.EqualTo("MoveCamera"));
            Assert.That((JArray)branch.Source["decorations"]!, Has.Count.EqualTo(1));
        });
        main.Undo();
        Assert.That(main.Branches, Is.Empty);
        main.Redo();
        Assert.That(main.FindBranch(branch.Id), Is.EqualTo(branch));

        var draft = EditorDocument.CreateBranchDocument(main.PlaybackPath, branch.Source);
        draft.InsertTiles(1, [45, 90]);
        JObject export = main.BuildBranchRootForExport(branch.Id, new(branch.Id, draft));
        string destination = EditorFileStorage.SaveBranchOutput(FilePath("export/branch"), export, main.PlaybackPath);
        var reopened = new EditorDocument(destination);
        Assert.Multiple(() =>
        {
            Assert.That(destination, Does.EndWith(".adofai"));
            Assert.That(reopened.LastFloor, Is.EqualTo(draft.LastFloor));
            Assert.That(reopened.Branches, Is.Empty);
            Assert.That(JToken.DeepEquals(reopened.SnapshotForPlayback().root, export), Is.True);
            Assert.That(export["customMetadata"]!["keep"]!.Value<bool>(), Is.True);
            Assert.That(main.FindBranch(branch.Id)!.FloorCount, Is.EqualTo(branch.FloorCount));
            Assert.That(draft.Modified, Is.True, "Export must not mark the draft saved.");
            Assert.That(File.ReadAllText(source), Is.EqualTo(original));
        });
        foreach (JValue reference in EditorFileStorage.AssetReferences(export))
        {
            if (reference.Value is not string { Length: > 0 } relative) continue;
            Assert.That(EditorDocument.IsLocalAsset(relative), Is.True);
            Assert.That(File.Exists(Path.Combine(Path.GetDirectoryName(destination)!, relative)), Is.True, relative);
        }
        Assert.Throws<IOException>(() => EditorFileStorage.SaveBranchOutput(destination, export, main.PlaybackPath));
        Assert.Throws<IOException>(() => EditorFileStorage.SaveBranchOutput(source, export, main.PlaybackPath));
        Assert.That(File.ReadAllText(source), Is.EqualTo(original));
    }

    [Test]
    public void SaveAsKeepsAssetsReferencedOnlyByAnImportedBranchSource()
    {
        string source = FilePath("original/existing.adofai");
        var root = BranchCompositionTests.MainChart();
        root["settings"]!["bgVideo"] = "video.mp4";
        WriteAsset("original/video.mp4", "branch-only-video");
        EditorFileStorage.WriteChart(source, root, overwrite: false);
        var main = EditorDocument.FromRoot(FilePath("working/main.adofai"), BranchCompositionTests.MainChart());
        BranchTrack branch = BranchChartStorage.Import(main, source, 1);
        string destination = FilePath("save-as/main.adofai");
        main.Save(destination);

        var reloaded = new EditorDocument(destination);
        string relative = reloaded.FindBranch(branch.Id)!.Source["settings"]!["bgVideo"]!.Value<string>()!;
        Assert.That(File.ReadAllText(Path.Combine(Path.GetDirectoryName(destination)!, relative)),
            Is.EqualTo("branch-only-video"));
        JObject export = reloaded.BuildBranchRootForExport(branch.Id);
        string output = EditorFileStorage.SaveBranchOutput(FilePath("export/copy.adofai"), export, reloaded.PlaybackPath);
        Assert.That(File.ReadAllText(Path.Combine(Path.GetDirectoryName(output)!, relative)), Is.EqualTo("branch-only-video"));
    }

    [Test]
    public void ImportsLegacyPathAndFlattensAuthoringDataWithoutDroppingPlayableTiles()
    {
        string source = FilePath("original/legacy.json");
        var root = BranchCompositionTests.MainChart();
        root.Remove("angleData");
        root["pathData"] = "RRUL";
        root[BranchWorkspaceData.RootKey] = new JObject
        {
            ["formatVersion"] = 1, ["kind"] = BranchWorkspaceData.Kind,
            ["main"] = new JObject { ["angleData"] = new JArray(180) }, ["branches"] = new JArray(),
        };
        root["sharpFaiBranches"] = new JObject();
        EditorFileStorage.WriteChart(source, root, overwrite: false);
        var main = EditorDocument.FromRoot(FilePath("working/main.adofai"), BranchCompositionTests.MainChart());
        BranchTrack branch = BranchChartStorage.Import(main, source, 1);
        Assert.Multiple(() =>
        {
            Assert.That(branch.Source["angleData"]!.Values<double>(), Is.EqualTo(new[] { 0d, 0d, 90d, 180d }));
            Assert.That(branch.Source[BranchWorkspaceData.RootKey], Is.Null);
            Assert.That(branch.Source["sharpFaiBranches"], Is.Null);
        });
    }

    [Test]
    public void ImportCopiesExternalAssetsAndIsolatesNamesFromTheMainAndOtherImports()
    {
        string source = FilePath("original/chart.adofai");
        var root = BranchCompositionTests.MainChart();
        string external = WriteAsset("shared/picture.png", "external");
        WriteAsset("working/picture.png", "main");
        root["settings"]!["bgImage"] = external;
        root["settings"]!["previewImage"] = "../shared/picture.png";
        EditorFileStorage.WriteChart(source, root, overwrite: false);
        var main = EditorDocument.FromRoot(FilePath("working/main.adofai"), BranchCompositionTests.MainChart());
        BranchTrack first = BranchChartStorage.Import(main, source, 1);
        BranchTrack second = BranchChartStorage.Import(main, source, 2);
        string image = first.Source["settings"]!["bgImage"]!.Value<string>()!;
        Assert.Multiple(() =>
        {
            Assert.That(image, Is.EqualTo(first.Source["settings"]!["previewImage"]!.Value<string>()));
            Assert.That(image, Is.Not.EqualTo(second.Source["settings"]!["bgImage"]!.Value<string>()));
            Assert.That(File.ReadAllText(Path.Combine(Path.GetDirectoryName(main.PlaybackPath)!, image)), Is.EqualTo("external"));
            Assert.That(File.ReadAllText(FilePath("working/picture.png")), Is.EqualTo("main"));
        });
    }

    [TestCase(0), TestCase(100)]
    public void InvalidAnchorDoesNotAddABranchOrCopyAssets(int anchor)
    {
        var main = EditorDocument.FromRoot(FilePath("working/main.adofai"), BranchCompositionTests.MainChart());
        Assert.Throws<ArgumentOutOfRangeException>(() => BranchChartStorage.Import(main, "does-not-exist.adofai", anchor));
        Assert.That(main.Branches, Is.Empty);
        Assert.That(main.Modified, Is.False);
        Assert.That(Directory.Exists(Path.Combine(_directory.FullName, "working", "branch-assets")), Is.False);
    }

    private string FilePath(string name)
    {
        string path = Path.Combine(_directory.FullName, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }

    private string WriteAsset(string name, string contents)
    {
        string path = FilePath(name);
        File.WriteAllText(path, contents);
        return path;
    }
}

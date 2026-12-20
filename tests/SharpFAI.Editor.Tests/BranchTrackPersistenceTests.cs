using Newtonsoft.Json.Linq;
using NUnit.Framework;
using SharpFAI.ModApi;
using SharpFAI.Editor.Chart;
using SharpFAI.Editor.Chart.Branches;
using SharpFAI.Editor.Mods;
using SharpFAI.Editor.Storage;
using SharpFAI.Player.Engine;
using SharpFAI.Serialization;
using SharpFAI.Util;

namespace SharpFAI.Editor.Tests;

[TestFixture]
public sealed class BranchTrackPersistenceTests
{
    private DirectoryInfo _directory = null!;

    [SetUp]
    public void SetUp() => _directory = Directory.CreateTempSubdirectory("sharpfai-branches-");

    [TearDown]
    public void TearDown() => _directory.Delete(recursive: true);

    [Test]
    public void StartModeSwitchIsUndoableAndSurvivesSaveAndReopen()
    {
        string path = Path.Combine(_directory.FullName, "level.adofai");
        var document = EditorDocument.FromRoot(path, BranchCompositionTests.MainChart());
        document.EnableBranchAuthoring();
        BranchTrack branch = BranchTrack.Create("branch-a", "分轨 1", 1,
            (JObject)document.SnapshotForPlayback().root) with
        {
            Source = new JObject
            {
                ["settings"] = new JObject
                {
                    ["bpm"] = 240, ["offset"] = 0, ["countdownTicks"] = 0,
                    ["separateCountdownTime"] = false, ["version"] = 19,
                },
                ["angleData"] = new JArray(0, 0),
                ["actions"] = new JArray(),
                ["decorations"] = new JArray(),
            },
        };
        document.AddBranch(branch);
        Assert.That(document.Branches[0].FirstHitAligned, Is.False, "New branches keep pivot alignment.");

        Assert.That(document.SetBranchStartMode("branch-a", firstHitAligned: true), Is.True);
        Assert.That(document.Branches[0].StartMode, Is.EqualTo(BranchTrack.AnchorFirstHitMode));
        document.Undo();
        Assert.That(document.Branches[0].FirstHitAligned, Is.False);
        document.Redo();
        Assert.That(document.Branches[0].FirstHitAligned, Is.True);

        document.Save(path);
        var reopened = new EditorDocument(path);
        Assert.That(reopened.Branches[0].StartMode, Is.EqualTo(BranchTrack.AnchorFirstHitMode));

        JObject json = branch.ToJson();
        json["startMode"] = "unknown-mode";
        Assert.That(BranchTrack.TryParse(json, out _)!.StartMode, Is.EqualTo(BranchTrack.AnchorRelativeMode),
            "Unknown persisted modes fall back to pivot alignment.");
    }

    [Test]
    public void MergedSaveCanBeReopenedAndEditedAsSourceBranches()
    {
        string path = Path.Combine(_directory.FullName, "level.adofai");
        var document = EditorDocument.FromRoot(path, BranchCompositionTests.MainChart());
        document.EnableBranchAuthoring();
        BranchTrack branch = BranchTrack.Create("branch-a", "分轨 1", 1,
            (JObject)document.SnapshotForPlayback().root);
        branch = branch with
        {
            Source = new JObject
            {
                ["settings"] = new JObject
                {
                    ["bpm"] = 240,
                    ["offset"] = 0,
                    ["countdownTicks"] = 0,
                    ["separateCountdownTime"] = false,
                    ["version"] = 19,
                },
                ["angleData"] = new JArray(0, 0),
                ["actions"] = new JArray(),
                ["decorations"] = new JArray(),
            },
        };
        document.AddBranch(branch);

        document.Save(path);
        JObject baked = JObject.Parse(File.ReadAllText(path));
        Assert.That(baked["angleData"]!.Values<double>(), Does.Contain(999));
        Assert.That(baked[BranchWorkspaceData.RootKey], Is.TypeOf<JObject>());

        var reopened = new EditorDocument(path);
        Assert.Multiple(() =>
        {
            Assert.That(reopened.HasBranchAuthoring, Is.True);
            Assert.That(reopened.Branches, Has.Count.EqualTo(1));
            Assert.That(reopened.LastFloor, Is.EqualTo(4), "The editor should expose the original main source.");
            Assert.That(reopened.Branches[0].Source["angleData"]!.Values<double>(), Is.EqualTo(new[] { 0d, 0d }));
        });

        reopened.CommitBranchSource("branch-a", new JObject
        {
            ["settings"] = reopened.Branches[0].Source["settings"]!.DeepClone(),
            ["angleData"] = new JArray(270, 0, 90),
            ["actions"] = new JArray(),
            ["decorations"] = new JArray(),
        });
        reopened.Save(path);

        var reopenedAgain = new EditorDocument(path);
        Assert.That(reopenedAgain.Branches[0].Source["angleData"]!.Values<double>(),
            Is.EqualTo(new[] { 270d, 0d, 90d }));
        Assert.That(reopenedAgain.Branches[0].Revision, Is.EqualTo(2));
    }

    [Test]
    public void InsertingAndDeletingMainFloorsRemapsBranchAnchorsAndUndoRestoresThem()
    {
        var document = EditorDocument.FromRoot(null, BranchCompositionTests.MainChart());
        document.EnableBranchAuthoring();
        document.AddBranch(BranchTrack.Create("branch-a", "分轨 1", 2,
            (JObject)document.SnapshotForPlayback().root));

        document.InsertTiles(1, [45]);
        Assert.That(document.FindBranch("branch-a")!.AnchorFloor, Is.EqualTo(3));
        document.Undo();
        Assert.That(document.FindBranch("branch-a")!.AnchorFloor, Is.EqualTo(2));
        document.Redo();
        Assert.That(document.FindBranch("branch-a")!.AnchorFloor, Is.EqualTo(3));

        document.DeleteTiles(2, 3);
        Assert.Multiple(() =>
        {
            Assert.That(document.FindBranch("branch-a")!.AnchorFloor, Is.EqualTo(1));
            Assert.That(document.FindBranch("branch-a")!.AnchorValid, Is.False);
        });
        document.Undo();
        Assert.Multiple(() =>
        {
            Assert.That(document.FindBranch("branch-a")!.AnchorFloor, Is.EqualTo(3));
            Assert.That(document.FindBranch("branch-a")!.AnchorValid, Is.True);
        });
    }

    [Test]
    public void MovingAnExistingBranchUpdatesItsEntryAndPersistsWithoutChangingItsSource()
    {
        string path = Path.Combine(_directory.FullName, "moved-branch.adofai");
        var document = EditorDocument.FromRoot(path, BranchCompositionTests.MainChart());
        BranchTrack branch = BranchTrack.Create("branch-a", "Branch 1", 1,
            (JObject)document.SnapshotForPlayback().root);
        branch.Source["angleData"] = new JArray(0, 90);
        document.AddBranch(branch);
        int version = document.ChangeVersion;
        Assert.That(document.SetBranchAnchor(branch.Id, 0), Is.False);
        Assert.That(document.SetBranchAnchor(branch.Id, document.LastFloor + 1), Is.False);
        Assert.That(document.SetBranchAnchor(branch.Id, 1), Is.True);
        Assert.That(document.ChangeVersion, Is.EqualTo(version));

        Assert.That(document.SetBranchAnchor(branch.Id, 3), Is.True);
        document.Undo();
        Assert.That(document.FindBranch(branch.Id)!.AnchorFloor, Is.EqualTo(1));
        document.Redo();
        Assert.That(document.FindBranch(branch.Id), Is.EqualTo(branch with { AnchorFloor = 3 }));

        document.Save(path);
        var reopened = new EditorDocument(path);
        var result = reopened.ComposeBranches(reopened.Branches);
        var placement = result.BranchPlacements[branch.Id];
        var timings = FloorTimingCalculator.Calculate(new Level(result.Chart.ToObject<Dictionary<string, object>>()!));
        Assert.Multiple(() =>
        {
            Assert.That(reopened.BranchCountAt(1), Is.Zero);
            Assert.That(reopened.BranchCountAt(3), Is.EqualTo(1));
            Assert.That(JToken.DeepEquals(reopened.FindBranch(branch.Id)!.Source, branch.Source), Is.True);
            Assert.That((placement.EntryFloor, placement.AnchorX, placement.AnchorY),
                Is.EqualTo((result.MainFloorMap[3], 3d, 0d)));
            Assert.That(placement.FirstHitFloor, Is.EqualTo(result.TimeAnchors.Values.Min()));
            Assert.That(timings[placement.EntryFloor].EntryTime, Is.EqualTo(1.5).Within(.00002));
            Assert.That(timings[placement.FirstHitFloor].EntryTime, Is.EqualTo(2.001).Within(.00002));
        });
    }

    [Test]
    public void SettingTheSameFloorRepairsAnInvalidAnchorAndCanBeUndone()
    {
        var document = EditorDocument.FromRoot(null, BranchCompositionTests.MainChart());
        BranchTrack branch = BranchTrack.Create("branch-a", "Branch 1", 1,
            (JObject)document.SnapshotForPlayback().root) with { AnchorValid = false };
        document.AddBranch(branch);

        Assert.That(document.SetBranchAnchor(branch.Id, 1), Is.True);
        Assert.That(document.FindBranch(branch.Id)!.AnchorValid, Is.True);
        document.Undo();
        Assert.That(document.FindBranch(branch.Id), Is.EqualTo(branch));
    }

    [Test]
    public void SwitchingBackToAnchorOffsetKeepsAppearanceAndRestoresAnchorRelativePosition()
    {
        string path = Path.Combine(_directory.FullName, "anchor-offset.adofai");
        var document = EditorDocument.FromRoot(path, BranchCompositionTests.MainChart());
        BranchTrack branch = BranchTrack.Create("branch-a", "Branch 1", 2,
            (JObject)document.SnapshotForPlayback().root) with
        {
            Presentation = new BranchPresentation(3, -2, 40, 75, Rotation: 15),
        };
        document.AddBranch(branch);
        document.SetBranchPresentation(branch.Id, branch.Presentation with { RelativeTo = "Global" }, new object());
        Assert.That(FirstTilePosition(document), Is.EqualTo(new[] { 3d, -2d }));

        var current = document.FindBranch(branch.Id)!;
        document.SetBranchPresentation(branch.Id, current.Presentation with { RelativeTo = null }, new object());
        document.Undo();
        Assert.That(document.FindBranch(branch.Id)!.Presentation.RelativeTo, Is.EqualTo("Global"));
        document.Redo();
        document.Save(path);

        var reopened = new EditorDocument(path);
        Assert.Multiple(() =>
        {
            Assert.That(reopened.FindBranch(branch.Id)!.Presentation, Is.EqualTo(branch.Presentation));
            Assert.That(FirstTilePosition(reopened), Is.EqualTo(new[] { 5d, -2d }));
        });

        static double[] FirstTilePosition(EditorDocument document) => document.ComposeBranches(document.Branches)
            .Chart["decorations"]!.OfType<JObject>()
            .Single(item => item.Value<string>("tag")!.Contains("branch_1_0", StringComparison.Ordinal))
            ["position"]!.Values<double>().ToArray();
    }

    [Test]
    public void ModTileInsertionRemapsTheAuthoringExtensionAtomically()
    {
        var document = EditorDocument.FromRoot(null, BranchCompositionTests.MainChart());
        document.EnableBranchAuthoring();
        document.AddBranch(BranchTrack.Create("branch-a", "分轨 1", 3,
            (JObject)document.SnapshotForPlayback().root));

        ChartRevision revision = document.ModRevision;
        Assert.That(document.ApplyModEdits(revision,
            new("Insert a tile", [new InsertAngles(1, [45])])), Is.EqualTo(EditResult.Applied));
        Assert.That(document.FindBranch("branch-a")!.AnchorFloor, Is.EqualTo(4));
        document.Undo();
        Assert.That(document.FindBranch("branch-a")!.AnchorFloor, Is.EqualTo(3));
    }

    [Test]
    public void LegacyPathDataBranchSourceIsNormalizedToAngleData()
    {
        JObject authoring = new()
        {
            ["formatVersion"] = 1,
            ["kind"] = BranchWorkspaceData.Kind,
            ["main"] = BranchCompositionTests.MainChart(),
            ["branches"] = new JArray(new JObject
            {
                ["id"] = "legacy",
                ["name"] = "Legacy",
                ["anchorFloor"] = 1,
                ["source"] = new JObject
                {
                    ["settings"] = new JObject { ["bpm"] = 120, ["version"] = 19 },
                    ["pathData"] = "RRR",
                    ["actions"] = new JArray(),
                    ["decorations"] = new JArray(),
                },
            }),
        };
        JObject root = BranchCompositionTests.MainChart();
        root[BranchWorkspaceData.RootKey] = authoring;

        var document = EditorDocument.FromRoot(null, root);
        Assert.Multiple(() =>
        {
            Assert.That(document.Branches, Has.Count.EqualTo(1));
            Assert.That(document.Branches[0].Source["angleData"], Is.TypeOf<JArray>());
            Assert.That(document.Branches[0].Source["angleData"]!.Values<double>().ToArray(), Has.Length.EqualTo(3));
            Assert.That(document.Branches[0].Source["pathData"], Is.Null);
        });
    }

    [Test]
    public void BranchDocumentsRejectNestedBranchCreationAtTheDomainBoundary()
    {
        var branch = EditorDocument.CreateBranchDocument(null,
            new JObject
            {
                ["settings"] = new JObject { ["bpm"] = 120, ["version"] = 19 },
                ["angleData"] = new JArray(),
                ["actions"] = new JArray(),
                ["decorations"] = new JArray(),
            });

        Assert.Multiple(() =>
        {
            Assert.That(branch.IsBranchDocument, Is.True);
            Assert.Throws<InvalidOperationException>(() => branch.EnableBranchAuthoring());
            Assert.Throws<InvalidOperationException>(() => branch.AddBranch(
                BranchTrack.Create("nested", "Nested", 0, (JObject)branch.SnapshotForPlayback().root)));
        });
    }

    [Test]
    public async Task CompatibleExportUsesTheBakedOuterChartAndRemovesAuthoringData()
    {
        var document = EditorDocument.FromRoot(null, BranchCompositionTests.MainChart());
        document.EnableBranchAuthoring();
        BranchTrack branch = BranchTrack.Create("branch-a", "分轨 1", 1,
            (JObject)document.SnapshotForPlayback().root);
        branch.Source["settings"]!["bpm"] = 240;
        branch.Source["angleData"] = new JArray(0);
        document.AddBranch(branch);

        CompatibleChart result = await CompatibleChartExport.CreateAsync(
            document.SnapshotForOutput(), [], CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.Level.angles, Does.Contain(999d));
            Assert.That(result.Level.root[BranchWorkspaceData.RootKey], Is.Null);
            Assert.That(result.Notices, Does.Not.Contain(BranchWorkspaceData.RootKey));
        });
    }

    [Test]
    public async Task OutputAndCompatibleExportUseTheActiveDraftWithoutChangingEitherHistory()
    {
        var root = BranchCompositionTests.MainChart();
        var document = EditorDocument.FromRoot(null, root);
        var track = BranchTrack.Create("draft", "Branch", 1, root);
        document.AddBranch(track);
        document.MarkSaved();
        var branch = EditorDocument.CreateBranchDocument(null, track.Source);
        branch.InsertTiles(0, [0, 90]);
        int mainVersion = document.ChangeVersion;

        var output = document.SnapshotForOutput(new(track.Id, branch));
        var compatible = await CompatibleChartExport.CreateAsync(output, [], CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(output.root[BranchWorkspaceData.RootKey]!["branches"]![0]!["source"]!["angleData"]!.Values<double>(),
                Is.EqualTo(new[] { 0d, 90d }));
            Assert.That(compatible.Level.root["decorations"]!.OfType<JObject>().Count(item =>
                item.Value<string>("tag")?.StartsWith("sharpfai_branch_1_", StringComparison.Ordinal) == true), Is.EqualTo(3));
            Assert.That(compatible.Level.root[BranchWorkspaceData.RootKey], Is.Null);
            Assert.That(document.FindBranch(track.Id), Is.EqualTo(track));
            Assert.That(document.ChangeVersion, Is.EqualTo(mainVersion));
            Assert.That(document.Modified, Is.False);
            Assert.That(branch.Modified && branch.CanUndo, Is.True);
        });
    }

    [Test]
    public void BranchHitsoundVolumePersistsIndependently()
    {
        string path = Path.Combine(_directory.FullName, "volumes.adofai");
        var document = EditorDocument.FromRoot(path, BranchCompositionTests.MainChart());
        document.EnableBranchAuthoring();
        BranchTrack branch = BranchTrack.Create("branch-a", "分轨 1", 1,
            (JObject)document.SnapshotForPlayback().root) with { HitsoundVolume = 73 };
        document.AddBranch(branch);
        document.Save(path);

        var reopened = new EditorDocument(path);
        Assert.That(reopened.FindBranch("branch-a")!.HitsoundVolume, Is.EqualTo(73));
    }

    [Test]
    public void BranchPresentationPersistsAndExportsWithoutAuthoringData()
    {
        string path = Path.Combine(_directory.FullName, "presentation.adofai");
        var document = EditorDocument.FromRoot(path, BranchCompositionTests.MainChart());
        document.EnableBranchAuthoring();
        BranchTrack branch = BranchTrack.Create("branch-a", "分轨 1", 1,
            (JObject)document.SnapshotForPlayback().root) with
        {
            Presentation = new BranchPresentation(3, -2, 40, 75, Rotation: 15, RelativeTo: "CameraAspect"),
        };
        document.AddBranch(branch);
        document.Save(path);

        var reopened = new EditorDocument(path);
        BranchPresentation presentation = reopened.FindBranch("branch-a")!.Presentation;
        Assert.Multiple(() =>
        {
            Assert.That(presentation.X, Is.EqualTo(3));
            Assert.That(presentation.Y, Is.EqualTo(-2));
            Assert.That(presentation.Opacity, Is.EqualTo(40));
            Assert.That(presentation.Scale, Is.EqualTo(75));
            Assert.That(presentation.Rotation, Is.EqualTo(15));
            Assert.That(presentation.RelativeTo, Is.EqualTo("CameraAspect"));
        });

        string original = File.ReadAllText(path);
        var activeBranch = EditorDocument.CreateBranchDocument(path, reopened.Branches[0].Source);
        activeBranch.InsertTiles(0, [0, 90]);
        var draft = reopened.Branches[0] with { Source = activeBranch.SnapshotForPlayback().root };
        JObject preview = reopened.ComposeBranches([draft]).Chart;

        // The writer uses the preview snapshot even if the working chart changes after the dialog opens.
        reopened.SetBranchPresentation(draft.Id, presentation with { X = 20 }, new object());
        var exported = EditorFileStorage.SaveMultiTrackOutput(
            Path.Combine(_directory.FullName, "presentation-export"), preview, path);
        JObject root = JObject.Parse(File.ReadAllText(exported));
        Assert.Multiple(() =>
        {
            Assert.That(exported, Does.EndWith(".adofai"));
            Assert.That(JToken.DeepEquals(root, preview), Is.True);
            Assert.That(root[BranchWorkspaceData.RootKey], Is.Null);
            Assert.That(root["decorations"]!.OfType<JObject>().Count(item =>
                item.Value<string>("tag")?.Contains("branch_1_", StringComparison.Ordinal) == true),
                Is.EqualTo(draft.FloorCount));
            Assert.That(reopened.Branches[0].FloorCount, Is.EqualTo(draft.FloorCount - 2));
            Assert.That(new EditorDocument(exported).Branches, Is.Empty);
            Assert.Throws<IOException>(() => EditorFileStorage.SaveMultiTrackOutput(path, preview, path));
            Assert.Throws<IOException>(() => EditorFileStorage.SaveMultiTrackOutput(exported, preview, path));
            Assert.That(File.ReadAllText(path), Is.EqualTo(original));
        });
    }

    [Test]
    public void SetSpeedIsAllowedAtBranchFloorZeroButNotMainFloorZero()
    {
        Assert.Multiple(() =>
        {
            Assert.That(BranchEventRules.AllowsFirstFloorEvent(false, false, "SetSpeed"), Is.False);
            Assert.That(BranchEventRules.AllowsFirstFloorEvent(true, false, "SetSpeed"), Is.True);
            Assert.That(BranchEventRules.AllowsFirstFloorEvent(true, false, "Twirl"), Is.False);
            Assert.That(BranchEventRules.AllowsFirstFloorEvent(false, true, "Twirl"), Is.True);
            Assert.That(BranchEventRules.AllowsEventOnFloor(false, 1, false, "SetSpeed"), Is.True);
            Assert.That(BranchEventRules.AllowsEventOnFloor(false, 0, false, "SetSpeed"), Is.False);
            Assert.That(BranchEventRules.AllowsEventOnFloor(true, 0, false, "SetSpeed"), Is.True);
        });
    }

    [Test]
    public void BranchFloorZeroSetSpeedPersistsWithoutCreatingAMainEvent()
    {
        string path = Path.Combine(_directory.FullName, "branch-bpm.adofai");
        var main = EditorDocument.FromRoot(path, BranchCompositionTests.MainChart());
        main.EnableBranchAuthoring();
        BranchTrack branch = BranchTrack.Create("branch-a", "分轨 1", 1,
            (JObject)main.SnapshotForPlayback().root) with
        {
            Source = new JObject
            {
                ["settings"] = new JObject { ["bpm"] = 120, ["pitch"] = 100, ["version"] = 19 },
                ["angleData"] = new JArray(0, 0),
                ["actions"] = new JArray(),
                ["decorations"] = new JArray(),
            },
        };
        main.AddBranch(branch);
        var branchDocument = EditorDocument.CreateBranchDocument(path, branch.Source);
        Assert.That(branchDocument.Add(new JObject
        {
            ["floor"] = 0,
            ["eventType"] = "SetSpeed",
            ["speedType"] = "Bpm",
            ["beatsPerMinute"] = 180,
            ["bpmMultiplier"] = 1,
            ["angleOffset"] = 0,
        }, decoration: false), Is.True);
        main.CommitBranchSource("branch-a", (JObject)branchDocument.SnapshotForPlayback().root);
        SharpFAI.Serialization.Level timed = branchDocument.SnapshotForPlayback();
        Assert.That(LevelRenderer.BuildTimeline(timed, timed.CreateFloors(), editor: true).FloorBpms[0],
            Is.EqualTo(180).Within(.0001));
        main.Save(path);

        var reopened = new EditorDocument(path);
        Assert.Multiple(() =>
        {
            Assert.That(reopened.SnapshotForPlayback().actions.OfType<JObject>()
                .Count(item => EditorDocument.Type(item) == "SetSpeed"), Is.Zero);
            Assert.That(reopened.Branches[0].Source["actions"]!.OfType<JObject>().Single()
                .Value<string>("eventType"), Is.EqualTo("SetSpeed"));
            Assert.That(reopened.Branches[0].Source["actions"]![0]!.Value<int>("floor"), Is.Zero);
        });
    }
}

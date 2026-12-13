using System.Reflection;
using System.Runtime.CompilerServices;
using ImGui4NET;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpenTK.Windowing.GraphicsLibraryFramework;
using SharpFAI.Editor.Chart;
using SharpFAI.Editor.Inspector;
using SharpFAI.Editor.Presentation;
using SharpFAI.Editor.Widgets;
using SharpFAI.Player;
using SharpFAI.Player.Engine;

namespace SharpFAI.Editor.Tests;

public sealed class BranchEditingFocusTests
{
    [Test, NonParallelizable]
    public unsafe void FocusRoutesKeyboardEditsAndKeepsTheMainCameraKeyUntilMainRegainsFocus()
    {
        const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        const BindingFlags privateStatic = BindingFlags.Static | BindingFlags.NonPublic;
        var editor = (EditorWindow)RuntimeHelpers.GetUninitializedObject(typeof(EditorWindow));
        var root = BranchCompositionTests.MainChart();
        root["angleData"] = new JArray(180, 90);
        var main = EditorDocument.FromRoot(null, root);
        var branch = EditorDocument.CreateBranchDocument(null, root);
        var speed = JObject.Parse("""{"floor":1,"eventType":"SetSpeed","beatsPerMinute":150}""");
        var camera = JObject.Parse("""{"floor":1,"eventType":"MoveCamera","zoom":120}""");
        branch.Add(speed, decoration: false);
        main.Add(camera, decoration: false);
        var timeline = new Timeline { CurveDocument = main };
        timeline.SelectCameraKey(camera, CameraCurveChannel.Zoom);

        Set("_document", main);
        Set("_floor", 2);
        Set("_hasFloorSelection", true);
        Set("_branchEditor", branch);
        Set("_branchFloor", 1);
        Set("_branchHasFloorSelection", true);
        Set("_branchEventType", "SetSpeed");
        Set("_showBranchCanvas", true);
        Set("_showTimeline", true);
        Set("_chartTimeline", timeline);
        Set("_timelineDocument", main);
        Set("_timelineTiming", new LevelRenderer.PlaybackTimeline());
        Set("_catalog", new EditorCatalog(null));
        Set("_settingsWindow", new ApplicationSettingsWindow());
        Set("_applicationSettings", ApplicationSettings.EditorDefaults);
        Set("_glassPreferences", new GlassWorkspacePreferences());
        Set("_selectedDecorations", new HashSet<JObject>());

        string mainWindow = WindowName("CanvasWindow");
        string branchWindow = WindowName("BranchCanvasWindow");
        var context = ImGui.CreateContext();
        try
        {
            var io = ImGui.GetIO();
            io->IniFilename = null;
            io->DisplaySize = WidgetDraw.V2(820, 650);
            io->DeltaTime = 1f / 60;
            io->BackendFlags |= (int)ImGuiBackendFlags.ImGuiBackendFlags_RendererHasTextures;
            Frame();
            Frame(branchWindow);

            Press(ImGuiKey.ImGuiKey_X, ImGuiKey.ImGuiMod_Ctrl, ImGuiKey.ImGuiMod_Shift);
            Assert.That(branch.Events(1), Is.Empty);
            Assert.That(branch.LastFloor, Is.EqualTo(2));
            Press(ImGuiKey.ImGuiKey_Z, ImGuiKey.ImGuiMod_Ctrl);
            Assert.That(branch.Events(1).Single(), Is.SameAs(speed));

            Press(ImGuiKey.ImGuiKey_Delete);
            Assert.That(branch.LastFloor, Is.EqualTo(1));
            Assert.That(main.LastFloor, Is.EqualTo(2));
            Assert.That(main.Events(1).Single(), Is.SameAs(camera));

            Press(ImGuiKey.ImGuiKey_Escape);
            Frame(playbackChord: KeyModifiers.Shift);
            Assert.That(main.LastFloor, Is.EqualTo(2));
            Assert.That(branch.LastFloor, Is.EqualTo(1));

            Frame(mainWindow);
            Press(ImGuiKey.ImGuiKey_Delete);
            Assert.That(main.Events(1), Is.Empty);
            Assert.That(branch.LastFloor, Is.EqualTo(1));

            CheckBoundarySelection(main);
            Frame(branchWindow);
            CheckBoundarySelection(branch);

            void CheckBoundarySelection(EditorDocument document)
            {
                string floor = document.IsBranchDocument ? "_branchFloor" : "_floor";
                string anchor = document.IsBranchDocument ? "_branchRangeAnchor" : "_rangeAnchor";
                string focus = document.IsBranchDocument ? "_branchExitFocusFloor" : "_centerEditFloor";
                int last = document.LastFloor;
                Press(ImGuiKey.ImGuiKey_LeftArrow, ImGuiKey.ImGuiMod_Ctrl);
                Assert.That(Get(focus), Is.EqualTo(0));
                Press(ImGuiKey.ImGuiKey_RightArrow, ImGuiKey.ImGuiMod_Ctrl, ImGuiKey.ImGuiMod_Shift);
                Assert.That(Get(floor), Is.EqualTo(last));
                Assert.That(Get(anchor), Is.EqualTo(0));
                Assert.That(Get(focus), Is.Null);
                Assert.That(Get("_preserveBranchSelectionView"), Is.EqualTo(document.IsBranchDocument));

                Press(ImGuiKey.ImGuiKey_RightArrow, ImGuiKey.ImGuiMod_Ctrl);
                Assert.That(Get(focus), Is.EqualTo(last));
                Assert.That(Get("_preserveBranchSelectionView"), Is.False);
                Press(ImGuiKey.ImGuiKey_LeftArrow, ImGuiKey.ImGuiMod_Ctrl, ImGuiKey.ImGuiMod_Shift);
                Assert.That(Get(floor), Is.EqualTo(0));
                Assert.That(Get(anchor), Is.EqualTo(last));
                Assert.That(Get(focus), Is.Null);
            }

            void Press(ImGuiKey key, params ImGuiKey[] modifiers)
            {
                foreach (var modifier in modifiers) ImGuiIO.AddKeyEvent(io, modifier, 1);
                ImGuiIO.AddKeyEvent(io, key, 1);
                Frame();
                ImGuiIO.AddKeyEvent(io, key, 0);
                foreach (var modifier in modifiers) ImGuiIO.AddKeyEvent(io, modifier, 0);
                Frame();
            }
        }
        finally
        {
            ImGui.DestroyContext(context);
        }

        void Set(string field, object value) => typeof(EditorWindow).GetField(field, privateInstance)!.SetValue(editor, value);
        object? Get(string field) => typeof(EditorWindow).GetField(field, privateInstance)!.GetValue(editor);
        static string WindowName(string property) => (string)typeof(EditorWindow).GetProperty(property, privateStatic)!.GetValue(null)!;
        void Call(string method) => typeof(EditorWindow).GetMethod(method, privateInstance)!.Invoke(editor, null);

        void Frame(string? focus = null, KeyModifiers? playbackChord = null)
        {
            ImGui.NewFrame();
            bool open = true;
            ImGui.Begin(mainWindow, ref open, 0);
            ImGui.End();
            ImGui.Begin(branchWindow, ref open, 0);
            ImGui.End();
            if (focus is not null) ImGui.SetWindowFocus(focus);
            Call("UpdateCanvasEditTargetFromFocus");
            Call("HandleShortcuts");
            if (playbackChord is not null)
                typeof(EditorWindow).GetMethod("ApplyPlaybackShortcuts", privateInstance)!.Invoke(editor, [playbackChord]);
            ImGui.EndFrame();
        }
    }
}

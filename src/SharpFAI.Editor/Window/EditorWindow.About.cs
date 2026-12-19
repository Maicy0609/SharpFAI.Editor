using ImGui4NET;
using SharpFAI.Editor.Presentation;
using SharpFAI.Editor.Widgets;
using SharpFAI.Player;
using SharpFAI.Player.Updates;

namespace SharpFAI.Editor;

internal sealed partial class EditorWindow
{
    private const string AboutPopup = "###about";
    private bool _openAbout;

    private unsafe void DrawAbout()
    {
        if (_openAbout)
        {
            ImGui.OpenPopup(AboutPopup);
            _openAbout = false;
        }

        ImGuiViewport* viewport = ImGui.GetMainViewport();
        ImGui.SetNextWindowPos(new ImVec2
        {
            x = viewport->WorkPos.x + viewport->WorkSize.x * .5f,
            y = viewport->WorkPos.y + viewport->WorkSize.y * .5f,
        }, (int)ImGuiCond.ImGuiCond_Appearing, new ImVec2 { x = .5f, y = .5f });
        ImGui.SetNextWindowSize(WidgetDraw.V2(430, 0), (int)ImGuiCond.ImGuiCond_Appearing);

        bool open = true;
        string title = L.T("About") + AboutPopup;
        using var theme = WindowThemeRuntime.Push(title);
        if (ImGui.BeginPopupModal(title, ref open,
                (int)(ImGuiWindowFlags.ImGuiWindowFlags_AlwaysAutoResize |
                    ImGuiWindowFlags.ImGuiWindowFlags_NoResize |
                    ImGuiWindowFlags.ImGuiWindowFlags_NoSavedSettings)) == 0)
            return;

        WindowThemeRuntime.DrawBackground();
        ImGui.TextUnformatted("SharpFAI Editor");
        ImGui.TextDisabled(string.Format(L.T("AboutVersion"), ApplicationUpdater.CurrentVersion));
        ImGui.Separator();
        ImGui.TextUnformatted(L.T("AboutAuthor"));
        ImGui.TextUnformatted(L.T("AboutBilibili"));
        DrawUrlLink("https://space.bilibili.com/425111197");
        ImGui.TextUnformatted(L.T("AboutGitHub"));
        DrawUrlLink("https://github.com/StArraySharp");
        ImGui.Spacing();

        if (ImGui.Button(L.T("Close"), default) != 0 || Pressed(ImGuiKey.ImGuiKey_Escape))
            ImGui.CloseCurrentPopup();
        ImGui.EndPopup();

        static void DrawUrlLink(string url)
        {
            if (ImGui.TextLink(url) != 0)
                ExternalUrl.Open(url);
        }
    }
}

using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;

namespace RePlate.Windows;

public sealed class MainWindow : ThemedWindow
{
    private readonly Plugin plugin;
    private readonly PlatesTab plates;
    private readonly PortraitsTab portraits;
    private readonly AboutTab about;
    private bool showPlates;
    private bool showPortraits;

    public MainWindow(Plugin plugin, PlatesTab plates, PortraitsTab portraits) : base("RePlate###RePlateMain")
    {
        this.plugin = plugin;
        this.plates = plates;
        this.portraits = portraits;
        about = new AboutTab(plugin);
        Size = new Vector2(900, 640);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(640, 420), MaximumSize = new Vector2(1600, 1400) };
        TitleBarButtons.Add(new TitleBarButton
        {
            Icon = FontAwesomeIcon.Cog,
            IconOffset = new Vector2(2, 1),
            Click = _ => plugin.ToggleSettings(),
            ShowTooltip = () => ImGui.SetTooltip("Settings"),
        });
    }

    /// <summary>Opens the window on the Adventurer Plates tab.</summary>
    public void ShowPlates()
    {
        showPlates = true;
        IsOpen = true;
    }

    /// <summary>Opens the window on the Portraits tab.</summary>
    public void ShowPortraits()
    {
        showPortraits = true;
        IsOpen = true;
    }

    protected override void DrawContents()
    {
        DrawLibraryProblem();
        using var tabs = ImRaii.TabBar("##tabs");
        if (tabs.Success) DrawTabs();
    }

    // Above the tabs, since it's about everything saved: why it can't be read or written, and the way back if there is one.
    private void DrawLibraryProblem()
    {
        if (plugin.Store.Error is not { } error) return;
        Ui.Notice(error, Tone.Bad);
        if (plugin.Store.RecoverableCount is not { } count) return;
        if (Theme.PrimaryButton("Use the last good copy")) plugin.Store.Recover();
        Ui.Tip($"Goes back to how your library was before its last save, with {count} plate{(count == 1 ? "" : "s")} and portraits. " +
               "The file that can't be read is kept beside it.");
    }

    private void DrawTabs()
    {
        var platesFlags = showPlates ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;
        showPlates = false;
        using (var tab = ImRaii.TabItem("Adventurer Plates", platesFlags))
        {
            if (tab.Success) plates.Draw();
        }
        var portraitsFlags = showPortraits ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;
        showPortraits = false;
        using (var tab = ImRaii.TabItem("Portraits", portraitsFlags))
        {
            if (tab.Success) portraits.Draw();
        }
        using (var tab = ImRaii.TabItem("About"))
        {
            if (tab.Success) about.Draw();
        }
    }
}

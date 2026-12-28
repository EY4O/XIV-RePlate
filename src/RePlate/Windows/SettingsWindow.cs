using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using RePlate.Core.Plates;

namespace RePlate.Windows;

public sealed class SettingsWindow : ThemedWindow
{
    private readonly Plugin plugin;
    private readonly FileDialogManager backups = new();
    private Task<string>? working;
    private BackupContents? pending;
    private HaselTweaksPortraits? pendingHasel;
    private string backupStatus = "";

    public SettingsWindow(Plugin plugin) : base("RePlate Settings###RePlateSettings", ImGuiWindowFlags.NoCollapse)
    {
        this.plugin = plugin;
        Size = new Vector2(540, 470);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(420, 300), MaximumSize = new Vector2(900, 1000) };
    }

    protected override void DrawContents()
    {
        var c = plugin.Configuration;
        var changed = false;

        Theme.Section("Restoring");
        using (var grid = Grid("##restore"))
        {
            if (grid.Success)
                changed |= Row("Pause before saving",
                    "Restore puts the portrait or design in and stops with the editor open, so you can look it over and press " +
                    "Save yourself. Press Restore again afterwards for the other part. With this off RePlate presses Save, " +
                    "except for shared plates and portraits made on another race or gender, which always stop for you.",
                    () => Checkbox("##pause", c.PauseBeforeSave, v => c.PauseBeforeSave = v));
            if (grid.Success)
                changed |= Row("Button by your plate",
                    "Shows a RePlate button above the window beside your adventurer plate with Edit Portrait and Edit Plate " +
                    "Design, to open RePlate from there.",
                    () => Checkbox("##plateToolbar", c.ShowPlateToolbar, v => c.ShowPlateToolbar = v));
        }

        DrawLibrary();

        Theme.Section("Look");
        using (var grid = Grid("##look"))
        {
            if (grid.Success)
            {
                changed |= Row("Window style",
                    "RePlate: dark panels, rounded corners and one accent colour. Dark: like the game's own windows in its " +
                    "dark theme, in its own fonts. Dalamud: Dalamud's usual style.", () =>
                {
                    string[] styles = ["RePlate", "Dark", "Dalamud"];
                    var index = !c.UseTheme ? 2 : c.GameStyle ? 1 : 0;
                    if (!ImGui.Combo("##style", ref index, styles)) return false;
                    c.UseTheme = index != 2;
                    c.GameStyle = index == 1;
                    return true;
                });
                // The game style keeps the game's own gold, so the accent is RePlate's style only.
                if (c.UseTheme && !c.GameStyle)
                    changed |= Row("Accent colour", "The colour of main buttons, checkmarks and the selected tab.", () =>
                    {
                        foreach (var (choice, name, rgb) in Theme.Accents)
                        {
                            if (choice != Theme.Accents[0].Choice) ImGui.SameLine(0, 4 * ImGuiHelpers.GlobalScale);
                            if (Swatch(name, Theme.Rgb(choice == AccentChoice.Custom ? c.CustomAccent : rgb), choice == c.Accent, choice == AccentChoice.Custom) && choice != c.Accent)
                            {
                                c.Accent = choice;
                                return true;
                            }
                        }
                        return false;
                    });
                if (c.UseTheme && !c.GameStyle && c.Accent == AccentChoice.Custom)
                    changed |= Row("Custom colour", "Text on it turns dark or light by itself so it stays readable.", () =>
                    {
                        var rgb = Theme.Rgb(c.CustomAccent);
                        var colour = new Vector3(rgb.X, rgb.Y, rgb.Z);
                        if (!ImGui.ColorEdit3("##custom", ref colour, ImGuiColorEditFlags.DisplayHex)) return false;
                        c.CustomAccent = Theme.ToRgb(colour);
                        return true;
                    });
            }
        }
        ImGui.Spacing();
        Theme.PrimaryButton("Main button##preview");
        ImGui.SameLine();
        ImGui.Button("Other button##preview");

        ImGui.Spacing();
        ImGui.Separator();
        if (ImGui.Button("Open the welcome guide")) plugin.OpenWelcome();

        if (changed) plugin.MarkDirty();
    }

    // Backups: every plate and portrait with their pictures in one zip, for a new PC or another character.
    private void DrawLibrary()
    {
        backups.Draw();
        Theme.Section("Your library");
        FinishBackup();
        var owner = plugin.CharacterId;
        using (ImRaii.Disabled(working != null || owner == 0))
        {
            if (ImGui.Button("Export this character")) Export(owner);
            Ui.TipAlways("Saves this character's plates and portraits, with their pictures, as one file.");
            ImGui.SameLine();
            if (ImGui.Button("Export every character")) Export(null);
            Ui.TipAlways("The same for every character you've used RePlate on.");
            ImGui.SameLine();
            if (ImGui.Button("Import a backup..."))
                backups.OpenFileDialog("Import a RePlate backup", ".zip", (ok, path) =>
                {
                    if (ok) Start("Reading the backup...", Task.Run(() => ReadBackup(path)));
                });
            if (Plugin.HaselTweaksLoaded())
            {
                if (ImGui.Button("Bring over HaselTweaks portraits"))
                {
                    pending = null;
                    Start("Reading HaselTweaks' portraits...", Task.Run(ReadHaselTweaks));
                }
                Ui.TipAlways("Adds the portraits saved in HaselTweaks' Portrait Helper, with their pictures, to this character. " +
                             "HaselTweaks' own presets aren't changed.");
            }
        }

        if (pendingHasel is { } hasel) DrawHaselTweaks(hasel, owner);
        if (pending is { } backup)
        {
            var plates = backup.Presets.Count(p => p.Kind == PresetKind.Plate);
            var portraits = backup.Presets.Count - plates;
            var characters = backup.Presets.Select(p => p.Owner).Distinct().Count();
            // One that's all this character's own needs no choice of who gets it.
            var others = backup.Presets.Any(p => p.Owner != owner);
            Ui.Notice($"This backup has {plates} plate{(plates == 1 ? "" : "s")} and {portraits} portrait" +
                      $"{(portraits == 1 ? "" : "s")}, with {backup.Pictures.Count} picture{(backup.Pictures.Count == 1 ? "" : "s")}, " +
                      $"from {characters} character{(characters == 1 ? "" : "s")}. Anything already here is left as it is." +
                      (backup.PicturesLeftOut > 0 ? $" {backup.PicturesLeftOut} more pictures are too much to bring in at once." : ""), Tone.Info);
            using (ImRaii.Disabled(owner == 0 || !plugin.Store.CanWrite))
            {
                if (Theme.PrimaryButton("Add to this character"))
                {
                    pending = null;
                    Start("Adding...", AddAsync(() => LibraryBackup.Plan(plugin.Store, plugin.Pictures, backup, owner), ""));
                }
                Ui.TipAlways("Everything in it goes to the character you're on now.");
                if (others)
                {
                    ImGui.SameLine();
                    if (ImGui.Button("Put back on their own characters"))
                    {
                        pending = null;
                        Start("Adding...", AddAsync(() => LibraryBackup.Plan(plugin.Store, plugin.Pictures, backup, null), ""));
                    }
                    Ui.TipAlways("Each goes to the character it was saved on, and shows when you log in there. For a new PC.");
                }
            }
            ImGui.SameLine();
            if (ImGui.Button("Cancel")) pending = null;
        }
        if (backupStatus.Length > 0) Ui.Note(backupStatus);
    }

    // The library is only looked at and changed on the framework thread; the pictures are written in the background.
    private async Task<string> AddAsync(Func<ImportPlan> plan, string where)
    {
        var adding = await Plugin.Framework.RunOnFrameworkThread(plan).ConfigureAwait(false);
        var failed = await Task.Run(() => adding.SavePicturesAsync(plugin.Pictures, CancellationToken.None)).ConfigureAwait(false);
        return await Plugin.Framework.RunOnFrameworkThread(() =>
        {
            var result = adding.AddTo(plugin.Store);
            if (!plugin.Store.Save()) return plugin.Store.Error ?? "They couldn't be saved.";
            return $"Added {result.Added}{where}" +
                   (result.AlreadyHere > 0 ? $"; {result.AlreadyHere} {(result.AlreadyHere == 1 ? "was" : "were")} already here" : "") +
                   (result.PicturesPutBack > 0 ? $", with {result.PicturesPutBack} missing picture{(result.PicturesPutBack == 1 ? "" : "s")} put back" : "") + "." +
                   (failed > 0 ? $" {failed} picture{(failed == 1 ? "" : "s")} couldn't be written." : "");
        }).ConfigureAwait(false);
    }

    private void Export(ulong? owner)
    {
        var presets = plugin.Store.All(owner);
        if (presets.Count == 0)
        {
            backupStatus = "There's nothing saved to export yet.";
            return;
        }
        backups.SaveFileDialog("Export a RePlate backup", ".zip", $"RePlate backup {DateTime.Now:yyyy-MM-dd}", ".zip", (ok, path) =>
        {
            if (!ok) return;
            Start("Exporting...", Task.Run(async () =>
            {
                var temporary = path + ".tmp";
                try
                {
                    int leftOut;
                    await using (var file = File.Create(temporary))
                        leftOut = await LibraryBackup.ExportAsync(file, presets, plugin.Pictures, CancellationToken.None);
                    File.Move(temporary, path, true);
                    return $"Saved {presets.Count} to {Path.GetFileName(path)}." +
                           (leftOut > 0 ? $" {leftOut} damaged picture{(leftOut == 1 ? " was" : "s were")} left out." : "");
                }
                catch
                {
                    try { File.Delete(temporary); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    throw;
                }
            }));
        });
    }

    private string ReadBackup(string path)
    {
        using var file = File.OpenRead(path);
        pendingHasel = null;
        pending = LibraryBackup.Read(file);
        return "";
    }

    // HaselTweaks keeps its settings beside RePlate's, in the folder every plugin's settings share.
    private string ReadHaselTweaks()
    {
        var pluginConfigs = new DirectoryInfo(Plugin.PluginInterface.GetPluginConfigDirectory()).Parent!.FullName;
        var found = HaselTweaksLibrary.Read(pluginConfigs);
        if (found.Contents.Presets.Count == 0)
            return found.Unreadable > 0
                ? $"HaselTweaks has {found.Unreadable} saved portrait{(found.Unreadable == 1 ? "" : "s")}, but none RePlate could read."
                : "HaselTweaks has no saved portraits.";
        pendingHasel = found;
        return "";
    }

    private void DrawHaselTweaks(HaselTweaksPortraits found, ulong owner)
    {
        var count = found.Contents.Presets.Count;
        var pictures = found.Contents.Pictures.Count;
        Ui.Notice($"HaselTweaks has {count} portrait{(count == 1 ? "" : "s")} saved, with {pictures} picture" +
                  $"{(pictures == 1 ? "" : "s")}. They'll be added to this character's Portraits; any it already has " +
                  "are left out." + (found.Unreadable > 0 ? $" {found.Unreadable} couldn't be read and stay behind." : ""), Tone.Info);
        using (ImRaii.Disabled(owner == 0 || !plugin.Store.CanWrite))
        {
            if (Theme.PrimaryButton("Add to this character##hasel"))
            {
                pendingHasel = null;
                Start("Adding...", AddAsync(() => HaselTweaksLibrary.Plan(plugin.Store, found.Contents, owner), " to Portraits"));
            }
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel##hasel")) pendingHasel = null;
    }

    private void Start(string status, Task<string> work)
    {
        backupStatus = status;
        working = work;
    }

    private void FinishBackup()
    {
        if (working is not { IsCompleted: true } done) return;
        working = null;
        if (done.IsCompletedSuccessfully) backupStatus = done.Result;
        else
        {
            var error = done.Exception?.InnerException;
            backupStatus = error is InvalidDataException or IOException or UnauthorizedAccessException
                ? error.Message
                : "That didn't work; see /xllog.";
            if (error is not InvalidDataException) Plugin.Log.Warning(error!, "Backup failed");
        }
    }

    private static ImRaii.TableDisposable Grid(string id)
    {
        var table = ImRaii.Table(id, 2, ImGuiTableFlags.SizingFixedFit);
        if (!table.Success) return table;
        ImGui.TableSetupColumn("##label", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("##value", ImGuiTableColumnFlags.WidthFixed, 170 * ImGuiHelpers.GlobalScale);
        return table;
    }

    private static bool Row(string label, string help, Func<bool> control)
    {
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);
        ImGui.SameLine();
        ImGuiComponents.HelpMarker(help);
        ImGui.TableNextColumn();
        ImGui.SetNextItemWidth(-1);
        return control();
    }

    // A round colour to pick, ringed when it's the one in use.
    private static bool Swatch(string name, Vector4 colour, bool on, bool custom)
    {
        var size = ImGui.GetFrameHeight();
        var center = ImGui.GetCursorScreenPos() + new Vector2(size / 2);
        var pressed = ImGui.InvisibleButton($"##{name}", new Vector2(size));
        var draw = ImGui.GetWindowDrawList();
        draw.AddCircleFilled(center, size * 0.32f, ImGui.GetColorU32(colour));
        if (custom) Ui.Icon(draw, FontAwesomeIcon.EyeDropper, center, Theme.TextOn(colour), 0.5f);
        if (on || ImGui.IsItemHovered())
            draw.AddCircle(center, size * 0.45f, ImGui.GetColorU32(on ? ImGui.GetStyle().Colors[(int)ImGuiCol.Text] : Theme.Muted), 0, 1.5f * ImGuiHelpers.GlobalScale);
        Ui.Tip(name);
        return pressed;
    }

    private static bool Checkbox(string id, bool value, Action<bool> set)
    {
        var v = value;
        if (!ImGui.Checkbox(id, ref v)) return false;
        set(v);
        return true;
    }
}

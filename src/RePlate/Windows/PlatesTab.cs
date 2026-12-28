using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using RePlate.Core.Plates;
using RePlate.Game;

namespace RePlate.Windows;

/// <summary>Your saved plates on the left, the selected one on the right.</summary>
public sealed class PlatesTab
{
    // Long enough for the pose to load before the editor is read back.
    private static readonly TimeSpan CheckDelay = TimeSpan.FromSeconds(1);

    private readonly Plugin plugin;
    private readonly PlateImages images;
    private readonly Thumbnails thumbnails;
    private readonly PresetHeader header;
    private readonly ImportPopup import;

    private Task<CaptureResult>? capturing;
    private Task<string?>? opening;
    private Task<ApplyResult>? applying;
    private Task<ApplyResult>? checking;
    private Task<ApplyResult>? starting;
    private PlatePreset? applied;
    private DateTime checkAt;
    private string newName = "";
    private string filter = "";
    private readonly Status status = new();
    private PlatePreset? undoing;
    private Guid selected;

    public PlatesTab(Plugin plugin, PlateImages images, Thumbnails thumbnails)
    {
        this.plugin = plugin;
        this.images = images;
        this.thumbnails = thumbnails;
        header = new PresetHeader(plugin, images, thumbnails, status);
        import = new ImportPopup(plugin);
    }

    public void Draw()
    {
        var store = plugin.Store;
        var owner = plugin.CharacterId;
        if (owner == 0)
        {
            Ui.Empty(FontAwesomeIcon.IdCard, "You're not logged in", "Log in on a character to see their plates.");
            return;
        }

        FinishCapture(owner);
        FinishApply(owner);
        FinishRuns();
        plugin.Guide.Update(PlateReader.OwnPlateOpen(owner), store.For(owner).Count, images, plugin.Restore.Running);
        plugin.Guide.DrawBar();
        DrawToolbar();
        if (import.Draw(owner) is { } added)
        {
            if (added.Kind == PresetKind.Portrait) status.Set($"Added \"{added.Name}\" to your portraits.", Tone.Good);
            else
            {
                filter = "";
                Select(added.Id);
                status.Set($"Added \"{added.Name}\".", Tone.Good);
            }
        }
        if (Running) DrawRun();
        else status.Draw();

        var presets = store.For(owner)
            .Where(p => filter.Length == 0 || p.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                        Names.Race(p.Race, p.Sex).Contains(filter, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (presets.All(p => p.Id != selected)) Select(presets.FirstOrDefault()?.Id ?? Guid.Empty);

        var listWidth = 270 * ImGuiHelpers.GlobalScale;
        using (var list = ImRaii.Child("##list", new Vector2(listWidth, 0), true))
        {
            if (list.Success) DrawList(presets);
        }
        ImGui.SameLine();
        using (var detail = ImRaii.Child("##detail", Vector2.Zero, false))
        {
            if (detail.Success) DrawDetail(store.Get(selected));
        }
    }

    private void DrawToolbar()
    {
        ImGui.SetNextItemWidth(220 * ImGuiHelpers.GlobalScale);
        ImGui.InputTextWithHint("##newName", "Name for this plate", ref newName, PlatePreset.MaxNameLength);
        ImGui.SameLine();
        using (ImRaii.Disabled(capturing != null || !plugin.Store.CanWrite))
        {
            if (Theme.PrimaryButton(FontAwesomeIcon.Save, "Save current plate")) StartCapture();
            plugin.Guide.Mark(GuideTarget.SavePlate);
        }
        Ui.TipAlways("Copies the portrait and design from your open adventurer plate.");
        ImGui.SameLine();
        using (ImRaii.Disabled(opening != null))
        {
            if (ImGui.Button("Open my plate"))
            {
                var owner = plugin.CharacterId;
                opening = Plugin.Framework.RunOnFrameworkThread(() => plugin.Reader.OpenOwnPlate(owner));
            }
            plugin.Guide.Mark(GuideTarget.OpenPlate);
        }
        ImGui.SameLine();
        if (ImGui.Button("Import")) import.Open();
        Ui.Tip("Add a plate someone shared with you, from its share code.");
    }

    private bool Running => plugin.Designs.Running || plugin.Restore.Running;

    // While a restore or a design is going in: what's happening, and Stop.
    private void DrawRun()
    {
        Ui.Notice(plugin.Restore.Running ? plugin.Restore.Progress : plugin.Designs.Progress, Tone.Accent);
        if (Theme.DangerButton("Stop"))
            Plugin.Framework.RunOnFrameworkThread(() => plugin.StopAll("Stopped. Anything not saved yet can be undone by closing the editor without saving."));
    }

    // Undoing is a restore of the plate kept from before the last one. Starting it keeps the plate it replaces as the
    // next undo, so while the undo waits for the player to save a part, the button carries on with the same one.
    private void DrawUndo()
    {
        var owner = plugin.CharacterId;
        // A restore that's part way through is only ever this one's: starting another settles it.
        if (undoing != null && !Busy && (undoing.Owner != owner || !plugin.Restore.PartWay(undoing.Id))) undoing = null;
        var undo = undoing ?? plugin.Store.UndoFor(owner);
        using (ImRaii.Disabled(undo == null || Busy))
        {
            // Accented only when there's a restore to go back to.
            var label = undoing != null ? "Continue undo" : "Undo";
            var pressed = undo != null ? Theme.PrimaryButton(FontAwesomeIcon.Undo, label) : ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Undo, label);
            if (pressed && undo != null) StartUndo(undo);
        }
        Ui.TipAlways(undo == null ? "After a restore, this puts back the plate you had before it."
            : undoing != null ? $"Goes on putting back {undo.Name}."
            : $"Puts back {undo.Name}, from {Ui.Ago(undo.CreatedAt)}. It restores like any plate, so pressing it again redoes.");

        var history = plugin.Store.UndoHistory(owner);
        if (history.Count < 2) return;
        ImGui.SameLine(0, 2 * ImGuiHelpers.GlobalScale);
        using (ImRaii.Disabled(Busy))
        {
            if (ImGuiComponents.IconButton("##undoHistory", FontAwesomeIcon.History)) ImGui.OpenPopup("##undoHistoryPopup");
        }
        Ui.TipAlways("Go back further");
        using var popup = ImRaii.Popup("##undoHistoryPopup");
        if (!popup.Success) return;
        ImGui.TextDisabled("Put back...");
        foreach (var plate in history)
        {
            using var id = ImRaii.PushId(plate.Id.ToString());
            if (ImGui.MenuItem(plate.Name)) StartUndo(plate);
            ImGui.SameLine();
            ImGui.TextDisabled(Ui.Ago(plate.CreatedAt));
        }
    }

    private void StartUndo(PlatePreset plate)
    {
        var owner = plugin.CharacterId;
        undoing = plate;
        StartRun(() => plugin.Restore.Start(plate, owner), "Undoing...");
    }

    private void StartCapture()
    {
        var owner = plugin.CharacterId;
        var race = Plugin.PlayerState.Race.RowId;
        var tribe = Plugin.PlayerState.Tribe.RowId;
        var sex = (byte)Plugin.PlayerState.Sex;
        status.Set("Reading your plate...");
        capturing = Plugin.Framework.RunOnFrameworkThread(() => plugin.Reader.Capture(owner, race, tribe, sex));
    }

    private void FinishCapture(ulong owner)
    {
        if (opening is { IsCompleted: true } open)
        {
            var problem = open.IsCompletedSuccessfully ? open.Result : "Couldn't open your plate.";
            if (problem != null) status.Set(problem, Tone.Warning);
            opening = null;
        }
        if (capturing is not { IsCompleted: true } done) return;
        capturing = null;
        if (!done.IsCompletedSuccessfully)
        {
            status.Set("Couldn't read your plate.", Tone.Bad);
            Plugin.Log.Error(done.Exception!, "Reading the plate failed");
            return;
        }
        status.Set(done.Result.Message, done.Result.Preset == null ? Tone.Warning : Tone.Good);
        if (done.Result.Preset is not { } preset || preset.Owner != owner) return;

        var name = PlatePreset.CleanName(newName);
        preset.Name = name.Length > 0 ? name : $"Plate {preset.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm}";
        plugin.Store.Add(preset);
        if (!plugin.Store.Save()) status.Clear();
        newName = "";
        filter = "";
        Select(preset.Id);
    }

    private void StartApply(PlatePreset preset)
    {
        var owner = plugin.CharacterId;
        applied = preset;
        status.Set("Applying...");
        applying = Plugin.Framework.RunOnFrameworkThread(() => plugin.Editor.Apply(preset, owner));
    }

    // Apply, wait for the pose to settle, then read the editor back.
    private void FinishApply(ulong owner)
    {
        if (applying is { IsCompleted: true } apply)
        {
            applying = null;
            if (!apply.IsCompletedSuccessfully)
            {
                status.Set("Couldn't apply the portrait.", Tone.Bad);
                Plugin.Log.Error(apply.Exception!, "Applying the portrait failed");
                applied = null;
                return;
            }
            status.Set(apply.Result.Message, apply.Result.Applied ? Tone.Info : Tone.Warning);
            if (apply.Result.Applied) checkAt = DateTime.UtcNow + CheckDelay;
            else applied = null;
        }

        if (applied is { } preset && checking == null && applying == null && DateTime.UtcNow >= checkAt)
            checking = Plugin.Framework.RunOnFrameworkThread(() => plugin.Editor.Verify(preset, owner));

        if (checking is not { IsCompleted: true } check) return;
        checking = null;
        if (!check.IsCompletedSuccessfully)
        {
            status.Set("Couldn't check the editor.", Tone.Bad);
            Plugin.Log.Error(check.Exception!, "Checking the portrait failed");
        }
        else
        {
            var result = check.Result;
            var body = Plugin.PlayerState;
            var otherBody = applied?.MadeOnOtherBody(body.Race.RowId, body.Tribe.RowId, (byte)body.Sex) ?? false;
            var note = result.Applied && otherBody ? " It was made on a different race or gender, so check the framing." : "";
            status.Set(result.Message + note, result.Clean && note.Length == 0 ? Tone.Good : Tone.Warning);
        }
        applied = null;
    }

    // A design apply and a restore both run over a few seconds; this shows how they ended.
    private void FinishRuns()
    {
        if (starting is { IsCompleted: true } start)
        {
            starting = null;
            if (!start.IsCompletedSuccessfully)
            {
                status.Set("Couldn't start.", Tone.Bad);
                Plugin.Log.Error(start.Exception!, "Starting failed");
            }
            else if (!start.Result.Applied) status.Set(start.Result.Message, Tone.Warning);
        }
        if (plugin.Designs.TakeResult() is { } result) ShowResult(result);
        if (plugin.Restore.TakeResult() is { } restored) ShowResult(restored);
    }

    /// <summary>Shows how a restore or design apply ended. Also called when it ended with the window closed.</summary>
    public void ShowResult(ApplyResult result) =>
        status.Set(result.Message, result.Clean ? Tone.Good : result.Applied ? Tone.Accent : Tone.Warning);

    private bool Busy => plugin.Designs.Running || plugin.Restore.Running || plugin.GearsetRun.Running ||
                         starting != null || applying != null || applied != null;

    private void StartRun(Func<ApplyResult> start, string message)
    {
        status.Set(message);
        starting = Plugin.Framework.RunOnFrameworkThread(start);
    }

    private void DrawList(List<PlatePreset> presets)
    {
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##filter", "Search", ref filter, 64);
        if (presets.Count == 0)
        {
            if (filter.Length > 0) Ui.Empty(FontAwesomeIcon.Search, "Nothing matches", "Try a different name or race.");
            else ImGui.TextDisabled("No plates yet.");
            return;
        }
        ImGui.TextDisabled($"{presets.Count} plate{(presets.Count == 1 ? "" : "s")}");
        foreach (var preset in presets) DrawRow(preset);
    }

    // A row: a small picture, the name, and what it is.
    private void DrawRow(PlatePreset preset)
    {
        using var id = ImRaii.PushId(preset.Id.ToString());
        var scale = ImGuiHelpers.GlobalScale;
        var pad = 6 * scale;
        var line = ImGui.GetTextLineHeight();
        var size = new Vector2(ImGui.GetContentRegionAvail().X, line * 2 + 4 * scale + pad * 2);
        var min = ImGui.GetCursorScreenPos();
        if (ImGui.InvisibleButton("##row", size)) Select(preset.Id);
        header.Menu(preset, () => Select(preset.Id));
        if (!ImGui.IsItemVisible()) return;
        var hovered = ImGui.IsItemHovered();
        var isSelected = preset.Id == selected;

        var draw = ImGui.GetWindowDrawList();
        var rounding = 5 * scale;
        var max = min + size;
        if (isSelected) draw.AddRectFilled(min, max, ImGui.GetColorU32(ImGuiCol.Header), rounding);
        else if (hovered) draw.AddRectFilled(min, max, ImGui.GetColorU32(Theme.CardHover), rounding);
        if (isSelected) draw.AddRectFilled(min, new Vector2(min.X + 3 * scale, max.Y), ImGui.GetColorU32(Theme.AccentText), rounding, ImDrawFlags.RoundCornersLeft);

        var pictureMin = min + new Vector2(pad + 2 * scale, pad);
        var pictureSize = new Vector2((size.Y - pad * 2) * 1.6f, size.Y - pad * 2);
        draw.AddRectFilled(pictureMin, pictureMin + pictureSize, ImGui.GetColorU32(Theme.Well), 3 * scale);
        if (thumbnails.Get(preset.Id, pictureSize) is { } picture)
        {
            var (uv0, uv1) = Ui.Cover(picture.Size, pictureSize);
            draw.AddImageRounded(picture.Handle, pictureMin, pictureMin + pictureSize, uv0, uv1, 0xFFFFFFFF, 3 * scale);
        }
        else Ui.Icon(draw, FontAwesomeIcon.IdCard, pictureMin + pictureSize / 2, Theme.Muted, 0.9f);

        var textX = pictureMin.X + pictureSize.X + 8 * scale;
        var room = max.X - pad - textX;
        if (preset.Favorite)
        {
            room -= line;
            Ui.Icon(draw, FontAwesomeIcon.Star, new Vector2(max.X - pad - line / 2, min.Y + pad + line / 2), Theme.AccentText, 0.7f);
        }
        draw.AddText(new Vector2(textX, min.Y + pad), ImGui.GetColorU32(isSelected ? Theme.AccentText : ImGui.GetStyle().Colors[(int)ImGuiCol.Text]),
            Ui.Fit(preset.Name, room));
        // Only what's out of the ordinary: a plate normally has both parts.
        var only = preset.Portrait == null ? "Design only" : preset.Design == null ? "Portrait only" : "";
        var details = string.Join(" · ", new[] { preset.Imported ? "Shared" : "", only, Names.Race(preset.Race, preset.Sex), $"{preset.UpdatedAt.ToLocalTime():MM-dd-yyyy}" }
            .Where(s => s.Length > 0));
        draw.AddText(new Vector2(textX, min.Y + pad + line + 4 * scale), ImGui.GetColorU32(Theme.Muted), Ui.Fit(details, max.X - pad - textX));
    }

    private void DrawDetail(PlatePreset? preset)
    {
        if (preset == null)
        {
            if (filter.Length == 0)
                Ui.Empty(FontAwesomeIcon.IdCard, "Save your first plate", "Open your adventurer plate, then press Save current plate. " +
                    "Change anything you like afterwards; Restore puts this one back.");
            return;
        }

        var subtitle = preset.Imported
            ? $"Shared, made on {Names.Race(preset.Race, preset.Sex)} · Added {preset.CreatedAt.ToLocalTime():MM-dd-yyyy}"
            : $"{Names.Race(preset.Race, preset.Sex)} · Created {preset.CreatedAt.ToLocalTime():MM-dd-yyyy}";
        if (header.Draw(preset, subtitle))
        {
            selected = Guid.Empty;
            return;
        }
        ImGui.Spacing();
        DrawActions(preset);
        ImGui.Spacing();
        images.Draw(plugin.Store.CanWrite);
        using (var table = ImRaii.Table("##summary", 2, ImGuiTableFlags.SizingStretchSame))
        {
            if (table.Success)
            {
                ImGui.TableNextColumn();
                Summary.Portrait(preset.Portrait);
                ImGui.TableNextColumn();
                Summary.Design(preset.Design);
            }
        }
    }

    private void DrawActions(PlatePreset preset)
    {
        var owner = plugin.CharacterId;
        using (ImRaii.Disabled(Busy))
        {
            var partWay = plugin.Restore.PartWay(preset.Id);
            if (Theme.PrimaryButton(FontAwesomeIcon.PaintBrush, partWay ? "Continue restore" : "Restore"))
                StartRun(() => plugin.Restore.Start(preset, owner), "Restoring...");
            plugin.Guide.Mark(GuideTarget.Restore);
            Ui.TipAlways(plugin.Configuration.PauseBeforeSave
                ? "Opens your plate's editors and puts this portrait, then this design, in for you to look over and save. " +
                  "Press Restore again after saving for the next part. Parts that already match are skipped."
                : "Puts this portrait and plate design back on your plate and saves them. Parts that already match are skipped.");
            ImGui.SameLine();
            DrawUndo();
            ImGui.SameLine();
            // The same without saving, for looking it over first.
            using (ImRaii.Disabled(preset.Portrait == null))
            {
                if (ImGui.Button("Apply Portrait")) StartApply(preset);
            }
            Ui.TipAlways("Puts this portrait into Edit Portrait without saving. Open it from your adventurer plate first, then press Save there when it looks right.");
            ImGui.SameLine();
            using (ImRaii.Disabled(preset.Design == null))
            {
                if (ImGui.Button("Apply Plate Design"))
                    StartRun(() => plugin.Designs.Start(preset, owner), "Applying the design...");
            }
            Ui.TipAlways("Picks this design in Edit Plate Design without saving. Open it from your adventurer plate first, then press Save there when it looks right.");
        }
    }

    private void Select(Guid id)
    {
        if (id == selected) return;
        selected = id;
        header.Reset();
        images.Select(id);
    }
}

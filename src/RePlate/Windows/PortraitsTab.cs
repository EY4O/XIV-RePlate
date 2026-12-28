using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using RePlate.Core.Plates;
using RePlate.Game;

namespace RePlate.Windows;

/// <summary>Your saved portraits as a gallery of cards, the selected one on the right, and putting one on your gear sets.</summary>
public sealed class PortraitsTab
{
    private const string FromGearsetPopup = "##fromGearset";
    private const string ApplyPopup = "Put this portrait on gear sets###replateGearsets";
    private const float CardWidth = 150, PictureShape = 4 / 3f, DetailWidth = 340;
    private static readonly TimeSpan CheckDelay = TimeSpan.FromSeconds(1);

    private readonly Plugin plugin;
    private readonly PlateImages images;
    private readonly Thumbnails thumbnails;
    private readonly PresetHeader header;
    private readonly ImportPopup import;

    // Gear sets are read from the game on the framework thread; the popup that asked for them opens once they're in.
    private Task<List<GearsetInfo>>? loadingGearsets;
    private string? popupWhenLoaded;
    private List<GearsetInfo> gearsets = [];
    private readonly HashSet<int> ticked = [];

    private Task<string?>? opening;
    private Task<ApplyResult>? applying;
    private Task<ApplyResult>? checking;
    private Task<ApplyResult>? starting;
    private PlatePreset? applied;
    private DateTime checkAt;
    private string filter = "";
    private readonly Status status = new();
    private Guid selected;

    public PortraitsTab(Plugin plugin, PlateImages images, Thumbnails thumbnails)
    {
        this.plugin = plugin;
        this.images = images;
        this.thumbnails = thumbnails;
        header = new PresetHeader(plugin, images, thumbnails, status);
        import = new ImportPopup(plugin);
    }

    public void Draw()
    {
        var owner = plugin.CharacterId;
        if (owner == 0)
        {
            Ui.Empty(FontAwesomeIcon.UserCircle, "You're not logged in", "Log in on a character to see their portraits.");
            return;
        }

        FinishTasks(owner);
        var guide = plugin.PortraitGuide;
        guide.Update(Gearsets.PortraitsWindowOpen(), plugin.Store.For(owner, PresetKind.Portrait).Count, images, plugin.GearsetRun.Running);
        DrawTourOffer();
        guide.DrawBar();
        DrawRunBar();
        DrawToolbar(owner);
        if (import.Draw(owner) is { } added)
        {
            if (added.Kind == PresetKind.Plate) status.Set($"Added \"{added.Name}\" to your adventurer plates.", Tone.Good);
            else
            {
                filter = "";
                Select(added.Id);
                status.Set($"Added \"{added.Name}\".", Tone.Good);
            }
        }
        DrawFromGearset(owner);
        DrawApplyPopup(owner);
        if (!plugin.GearsetRun.Running) status.Draw();

        var portraits = plugin.Store.For(owner, PresetKind.Portrait)
            .Where(p => filter.Length == 0 || p.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                        Names.Job(p.ClassJob).Contains(filter, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (portraits.All(p => p.Id != selected)) Select(portraits.FirstOrDefault()?.Id ?? Guid.Empty);

        var detailWidth = DetailWidth * ImGuiHelpers.GlobalScale;
        using (var gallery = ImRaii.Child("##gallery", new Vector2(Math.Max(1, ImGui.GetContentRegionAvail().X - detailWidth), 0), true))
        {
            if (gallery.Success) DrawGallery(portraits);
        }
        ImGui.SameLine();
        using (var detail = ImRaii.Child("##portrait", Vector2.Zero, false))
        {
            if (detail.Success) DrawDetail(plugin.Store.Get(selected));
        }
    }

    // The first time the tab is opened, offer the tour once.
    private void DrawTourOffer()
    {
        var config = plugin.Configuration;
        if (config.PortraitTourOffered || plugin.PortraitGuide.Active) return;
        Ui.Notice("New to Portraits? A short tour shows you how to save a gear set's portrait and put it on others.", Tone.Accent);
        if (Theme.PrimaryButton("Show me around")) plugin.StartPortraitTour();
        ImGui.SameLine();
        if (ImGui.Button("No thanks"))
        {
            config.PortraitTourOffered = true;
            plugin.MarkDirty();
        }
    }

    // While gear sets are being done: which one, what to do, and Stop.
    private void DrawRunBar()
    {
        var run = plugin.GearsetRun;
        if (!run.Running) return;
        Ui.Notice(run.Progress, Tone.Accent);
        if (Theme.DangerButton("Stop"))
            Plugin.Framework.RunOnFrameworkThread(() => plugin.StopAll("Stopped. Anything not saved yet can be undone by closing the editor without saving."));
    }

    private void DrawToolbar(ulong owner)
    {
        using (ImRaii.Disabled(loadingGearsets != null || !plugin.Store.CanWrite))
        {
            if (Theme.PrimaryButton(FontAwesomeIcon.Save, "Save from gear set")) LoadGearsets(owner, FromGearsetPopup);
            plugin.PortraitGuide.Mark(GuideTarget.SaveFromGearset);
        }
        Ui.TipAlways("Saves a copy of one of your gear sets' portraits.");
        ImGui.SameLine();
        using (ImRaii.Disabled(opening != null))
        {
            if (ImGui.Button("Open my Portraits"))
                opening = Plugin.Framework.RunOnFrameworkThread(Gearsets.OpenPortraitsWindow);
            plugin.PortraitGuide.Mark(GuideTarget.OpenPortraits);
        }
        Ui.TipAlways("Opens the game's Portraits window, as from the character menu. Its preview is also what a captured picture is fitted to.");
        ImGui.SameLine();
        if (ImGui.Button("Import")) import.Open();
        Ui.Tip("Add a portrait someone shared with you, from its share code.");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(180 * ImGuiHelpers.GlobalScale);
        ImGui.InputTextWithHint("##search", "Search", ref filter, 64);
    }

    private void LoadGearsets(ulong owner, string popup)
    {
        popupWhenLoaded = popup;
        loadingGearsets = Plugin.Framework.RunOnFrameworkThread(() => Gearsets.List(owner));
    }

    // The gear sets that have a portrait; picking one saves a copy of it.
    private void DrawFromGearset(ulong owner)
    {
        using var popup = ImRaii.Popup(FromGearsetPopup);
        if (!popup.Success) return;
        var withPortraits = gearsets.Where(g => g.Portrait != null).ToList();
        if (withPortraits.Count == 0) ImGui.TextDisabled("None of your gear sets has a portrait yet.");
        foreach (var gearset in withPortraits)
        {
            using var id = ImRaii.PushId(gearset.Id);
            Icon(gearset.Icon, ImGui.GetTextLineHeight());
            if (ImGui.Selectable($"{gearset.Id + 1}. {GearsetName(gearset)}"))
                SaveFromGearset(owner, gearset);
            ImGui.SameLine();
            ImGui.TextDisabled(Names.Pose(gearset.Portrait!.Pose));
        }
    }

    private void SaveFromGearset(ulong owner, GearsetInfo gearset)
    {
        var now = DateTimeOffset.UtcNow;
        var preset = new PlatePreset
        {
            Kind = PresetKind.Portrait,
            Name = PlatePreset.CleanName(GearsetName(gearset)),
            CreatedAt = now,
            UpdatedAt = now,
            Owner = owner,
            Race = Plugin.PlayerState.Race.RowId,
            Tribe = Plugin.PlayerState.Tribe.RowId,
            Sex = (byte)Plugin.PlayerState.Sex,
            ClassJob = gearset.ClassJob,
            Portrait = gearset.Portrait,
        };
        plugin.Store.Add(preset);
        if (plugin.Store.Save()) status.Set($"Saved \"{preset.Name}\".", Tone.Good);
        else status.Clear();
        filter = "";
        Select(preset.Id);
    }

    private static string GearsetName(GearsetInfo gearset) => gearset.Name.Length > 0 ? gearset.Name : Names.Job(gearset.ClassJob);

    private void DrawGallery(List<PlatePreset> portraits)
    {
        if (portraits.Count == 0)
        {
            if (filter.Length > 0) Ui.Empty(FontAwesomeIcon.Search, "Nothing matches", "Try a different name or job.");
            else Ui.Empty(FontAwesomeIcon.UserCircle, "Save your first portrait", "Press Save from gear set to keep a copy of one of your gear " +
                "sets' portraits. You can put it on your other gear sets from here.");
            return;
        }
        var scale = ImGuiHelpers.GlobalScale;
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var room = ImGui.GetContentRegionAvail().X;
        var columns = Math.Max(1, (int)MathF.Round((room + spacing) / (CardWidth * scale + spacing)));
        // As many as come closest to the usual width, then sized to fill the row.
        var width = MathF.Floor((room - spacing * (columns - 1)) / columns);
        for (var i = 0; i < portraits.Count; i++)
        {
            if (i % columns != 0) ImGui.SameLine();
            DrawCard(portraits[i], width);
        }
    }

    // A card: the picture (or the job and pose when there isn't one), then the name and job on a strip under it.
    private void DrawCard(PlatePreset preset, float width)
    {
        using var id = ImRaii.PushId(preset.Id.ToString());
        var scale = ImGuiHelpers.GlobalScale;
        var line = ImGui.GetTextLineHeight();
        var pad = 7 * scale;
        var picture = new Vector2(width, MathF.Round(width * PictureShape));
        var size = new Vector2(width, picture.Y + pad * 2 + line * 2 + 2 * scale);
        var min = ImGui.GetCursorScreenPos();
        if (ImGui.InvisibleButton("##card", size)) Select(preset.Id);
        header.Menu(preset, () => Select(preset.Id));
        // Cards scrolled out of view aren't drawn, and their pictures aren't loaded.
        if (!ImGui.IsItemVisible()) return;
        var hovered = ImGui.IsItemHovered();
        var isSelected = preset.Id == selected;

        var draw = ImGui.GetWindowDrawList();
        var rounding = 6 * scale;
        var max = min + size;
        var pictureMax = min + picture;
        draw.AddRectFilled(min, max, ImGui.GetColorU32(hovered ? Theme.CardHover : Theme.Card), rounding);
        draw.AddRectFilled(min, pictureMax, ImGui.GetColorU32(Theme.Well), rounding, ImDrawFlags.RoundCornersTop);
        if (thumbnails.Get(preset.Id) is { } shown)
        {
            var (uv0, uv1) = Ui.Cover(shown.Size, picture);
            draw.AddImageRounded(shown.Handle, min, pictureMax, uv0, uv1, 0xFFFFFFFF, rounding, ImDrawFlags.RoundCornersTop);
        }
        else DrawPlaceholder(draw, preset, min, picture);
        if (preset.Favorite)
        {
            // On a dark spot, so it shows on any picture.
            var center = min + new Vector2(15 * scale);
            draw.AddCircleFilled(center, 10 * scale, ImGui.GetColorU32(new Vector4(0, 0, 0, 0.55f)));
            Ui.Icon(draw, FontAwesomeIcon.Star, center, Theme.AccentText, 0.7f);
        }
        var edge = isSelected ? Theme.AccentText : hovered ? Theme.Muted : Theme.Edge;
        draw.AddRect(min, max, ImGui.GetColorU32(edge), rounding, (isSelected ? 2 : 1) * scale);

        var text = new Vector2(min.X + pad, pictureMax.Y + pad);
        draw.AddText(text, ImGui.GetColorU32(isSelected ? Theme.AccentText : ImGui.GetStyle().Colors[(int)ImGuiCol.Text]), Ui.Fit(preset.Name, width - pad * 2));
        var details = string.Join(" · ", new[] { Names.Job(preset.ClassJob), preset.Imported ? "Shared" : "" }.Where(s => s.Length > 0));
        draw.AddText(text + new Vector2(0, line + 2 * scale), ImGui.GetColorU32(Theme.Muted), Ui.Fit(details, width - pad * 2));
    }

    // Without a picture: the job's icon and the pose's name.
    private static void DrawPlaceholder(ImDrawListPtr draw, PlatePreset preset, Vector2 min, Vector2 size)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var iconSize = 48 * scale;
        var iconMin = min + new Vector2((size.X - iconSize) / 2, size.Y * 0.3f);
        if (preset.ClassJob != 0 && Plugin.TextureProvider.GetFromGameIcon(new GameIconLookup(Names.JobIcon(preset.ClassJob))).GetWrapOrDefault() is { } icon)
            draw.AddImage(icon.Handle, iconMin, iconMin + new Vector2(iconSize));
        else Ui.Icon(draw, FontAwesomeIcon.UserCircle, iconMin + new Vector2(iconSize / 2), Theme.Muted, 1.8f);
        if (preset.Portrait is not { } portrait) return;
        var pose = Names.Pose(portrait.Pose);
        var wrap = size.X - 12 * scale;
        var text = ImGui.CalcTextSize(pose, false, wrap);
        draw.AddText(ImGui.GetFont(), ImGui.GetFontSize(), new Vector2(min.X + (size.X - text.X) / 2, iconMin.Y + iconSize + 8 * scale),
            ImGui.GetColorU32(Theme.Muted), pose, wrap);
    }

    private static void Icon(uint iconId, float size)
    {
        if (iconId != 0 && Plugin.TextureProvider.GetFromGameIcon(new GameIconLookup(iconId)).GetWrapOrDefault() is { } icon)
            ImGui.Image(icon.Handle, new Vector2(size));
        else ImGui.Dummy(new Vector2(size));
        ImGui.SameLine();
    }

    private void DrawDetail(PlatePreset? preset)
    {
        if (preset == null)
        {
            return;
        }
        var job = Names.Job(preset.ClassJob);
        var made = string.Join(" · ", new[] { job, Names.Race(preset.Race, preset.Sex) }.Where(s => s.Length > 0));
        var subtitle = preset.Imported
            ? $"Shared{(made.Length > 0 ? $", made on {made}" : "")} · Added {preset.CreatedAt.ToLocalTime():MM-dd-yyyy}"
            : $"{made} · Created {preset.CreatedAt.ToLocalTime():MM-dd-yyyy}";
        if (header.Draw(preset, subtitle))
        {
            selected = Guid.Empty;
            return;
        }
        ImGui.Spacing();
        DrawActions(preset);
        ImGui.Spacing();
        images.Draw(plugin.Store.CanWrite);
        Summary.Portrait(preset.Portrait);
    }

    private bool Busy => plugin.GearsetRun.Running || plugin.Restore.Running || plugin.Designs.Running ||
                         starting != null || applying != null || applied != null || loadingGearsets != null;

    private void DrawActions(PlatePreset preset)
    {
        using (ImRaii.Disabled(Busy))
        {
            if (Theme.PrimaryButton(FontAwesomeIcon.PaintBrush, "Apply to gear sets..."))
            {
                ticked.Clear();
                LoadGearsets(plugin.CharacterId, ApplyPopup);
            }
            plugin.PortraitGuide.Mark(GuideTarget.ApplyToGearsets);
            Ui.TipAlways("Puts this portrait on the gear sets you pick, one at a time. Each opens for you to look over and save.");
            ImGui.SameLine();
            if (ImGui.Button("Apply Portrait")) StartApply(preset);
            Ui.TipAlways("Puts this portrait into the Edit Portrait you have open, a gear set's or your plate's, without saving.");
        }
    }

    // Tick the gear sets, then Start: they're done one at a time, each left for you to save.
    private void DrawApplyPopup(ulong owner)
    {
        var scale = ImGuiHelpers.GlobalScale;
        ImGui.SetNextWindowSize(new Vector2(520, 0) * scale, ImGuiCond.Appearing);
        if (!ImGui.BeginPopupModal(ApplyPopup, ImGuiWindowFlags.AlwaysAutoResize)) return;
        var preset = plugin.Store.Get(selected);
        ImGui.TextWrapped($"Put \"{preset?.Name}\" on these gear sets. They open one at a time for you to look over and save; " +
                          "anything a gear set's job can't use keeps what that gear set has.");
        ImGui.Spacing();
        using (var list = ImRaii.Child("##gearsets", new Vector2(480 * scale, Math.Min(360, 26 * Math.Max(1, gearsets.Count)) * scale), true))
        {
            if (list.Success)
            {
                if (gearsets.Count == 0) ImGui.TextDisabled("You have no gear sets.");
                foreach (var gearset in gearsets)
                {
                    using var id = ImRaii.PushId(gearset.Id);
                    var on = ticked.Contains(gearset.Id);
                    if (ImGui.Checkbox("##tick", ref on))
                    {
                        if (on) ticked.Add(gearset.Id);
                        else ticked.Remove(gearset.Id);
                    }
                    ImGui.SameLine();
                    Icon(gearset.Icon, ImGui.GetFrameHeight());
                    ImGui.AlignTextToFramePadding();
                    ImGui.TextUnformatted($"{gearset.Id + 1}. {GearsetName(gearset)}");
                    ImGui.SameLine();
                    ImGui.TextDisabled(gearset.Portrait is { } p ? Names.Pose(p.Pose) : "No portrait yet");
                }
            }
        }
        if (ImGui.SmallButton("Select all")) ticked.UnionWith(gearsets.Select(g => g.Id));
        ImGui.SameLine();
        if (ImGui.SmallButton("Select none")) ticked.Clear();
        ImGui.Separator();
        using (ImRaii.Disabled(ticked.Count == 0 || preset == null))
        {
            if (Theme.PrimaryButton($"Start ({ticked.Count})") && preset != null)
            {
                var picked = gearsets.Where(g => ticked.Contains(g.Id)).ToList();
                status.Set("Starting...");
                starting = Plugin.Framework.RunOnFrameworkThread(() => plugin.GearsetRun.Start(preset, owner, picked));
                ImGui.CloseCurrentPopup();
            }
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel")) ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
    }

    private void StartApply(PlatePreset preset)
    {
        var owner = plugin.CharacterId;
        applied = preset;
        status.Set("Applying...");
        // Into whichever Edit Portrait is open: a gear set's, or your plate's.
        applying = Plugin.Framework.RunOnFrameworkThread(() => plugin.Editor.Apply(preset, owner, PortraitEditor.OpenGearset()));
    }

    private void FinishTasks(ulong owner)
    {
        if (opening is { IsCompleted: true } open)
        {
            opening = null;
            if (!open.IsCompletedSuccessfully) status.Set("Couldn't open the Portraits window.", Tone.Bad);
            else if (open.Result is { } problem) status.Set(problem, Tone.Warning);
        }

        if (loadingGearsets is { IsCompleted: true } loaded)
        {
            loadingGearsets = null;
            gearsets = loaded.IsCompletedSuccessfully ? loaded.Result : [];
            if (!loaded.IsCompletedSuccessfully) Plugin.Log.Error(loaded.Exception!, "Reading gear sets failed");
            if (popupWhenLoaded != null) ImGui.OpenPopup(popupWhenLoaded);
            popupWhenLoaded = null;
        }

        if (starting is { IsCompleted: true } start)
        {
            starting = null;
            if (!start.IsCompletedSuccessfully)
            {
                status.Set("Couldn't start.", Tone.Bad);
                Plugin.Log.Error(start.Exception!, "Starting the gear set run failed");
            }
            else if (start.Result.Applied) status.Clear();
            else status.Set(start.Result.Message, Tone.Warning);
        }
        if (plugin.GearsetRun.TakeResult() is { } result) ShowResult(result);

        // Apply Portrait: apply, wait for the pose to settle, then read the editor back.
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
        var body = Plugin.PlayerState;
        var otherBody = applied?.MadeOnOtherBody(body.Race.RowId, body.Tribe.RowId, (byte)body.Sex) ?? false;
        applied = null;
        if (!check.IsCompletedSuccessfully)
        {
            status.Set("Couldn't check the editor.", Tone.Bad);
            Plugin.Log.Error(check.Exception!, "Checking the portrait failed");
            return;
        }
        var note = check.Result.Applied && otherBody ? " It was made on a different race or gender, so check the framing." : "";
        status.Set(check.Result.Message + note, check.Result.Clean && note.Length == 0 ? Tone.Good : Tone.Warning);
    }

    /// <summary>Shows how a gear set run ended. Also called when it ended with the window closed.</summary>
    public void ShowResult(ApplyResult result) => status.Set(result.Message, result.Clean ? Tone.Good : Tone.Warning);

    private void Select(Guid id)
    {
        if (id == selected) return;
        selected = id;
        header.Reset();
        images.Select(id);
    }
}

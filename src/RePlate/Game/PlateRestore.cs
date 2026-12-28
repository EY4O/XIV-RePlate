using System;
using System.Collections.Generic;
using System.Linq;
using FFXIVClientStructs.FFXIV.Component.GUI;
using RePlate.Core.Plates;

namespace RePlate.Game;

public enum PlatePart { Portrait, Design }

/// <summary>
/// Restores a saved portrait or design the way you would by hand: open your plate, pick the editor from its edit
/// menu, put the saved choices in and check them. By default it stops there for you to look it over and press Save;
/// with that setting off it presses Save itself and checks what the plate kept. Anything unexpected stops it, with
/// the editor left open for you. It reads what the plate had first, and keeps that for Undo once something is saved.
/// Start and Update run on the framework thread.
/// </summary>
public sealed unsafe class PlateRestore(PortraitEditor portraits, DesignEditor designs, PresetStore store, Func<bool> pauseBeforeSave)
{
    private enum Step { OpenPlate, OpenEditor, WaitEditor, Apply, Check, Save, WaitSaved, Close, WaitClose, Confirm }

    private const string PortraitWindow = "BannerEditor";
    private const string DesignWindow = "CharaCardDesignSetting";
    private const int PortraitSave = 9;
    private const int PortraitClose = 8;
    private const int DesignSave = 30;
    private const int EditMenuRows = 6;
    private static readonly TimeSpan Pace = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan StepLimit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DesignLimit = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(1);
    // After an editor closes: when the plate can be trusted to show what was saved, and when nothing more will come.
    private static readonly TimeSpan SavedDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan NotSavedDelay = TimeSpan.FromSeconds(10);

    private readonly Queue<PlatePart> parts = new();
    private readonly List<string> done = [];
    private readonly List<string> matched = [];
    // Parts left in an editor for the player; once they've saved one, the next Restore moves on to the other.
    private readonly ReviewLog reviews = new();
    private readonly Dictionary<PlatePart, DateTime> closedSince = [];
    private DateTime nextWatch;
    private string? savedBefore;
    // What the plate had, until something is saved over it and it goes into the library as the newest undo.
    private PlatePreset? undo;
    private string undoNote = "";
    private PlatePreset? preset;
    private ulong owner;
    private PlatePart part;
    private Step step;
    private bool asked;
    private bool undoTaken;
    private bool reapplied;
    private string mismatch = "";
    private DateTime stepStarted;
    private DateTime nextAction;
    private ApplyResult? finished;

    public bool Running => preset != null;

    private string Editor => part == PlatePart.Portrait ? "Edit Portrait" : "Edit Plate Design";
    private string Window => part == PlatePart.Portrait ? PortraitWindow : DesignWindow;
    private string OtherWindow => part == PlatePart.Portrait ? DesignWindow : PortraitWindow;

    public string Progress => step switch
    {
        Step.OpenPlate => "Opening your plate...",
        Step.OpenEditor or Step.WaitEditor => $"Opening {Editor}...",
        Step.Apply or Step.Check => part == PlatePart.Design && designs.Running ? designs.Progress : $"Putting the {Name} in...",
        Step.Save or Step.WaitSaved => "Saving...",
        Step.Close or Step.WaitClose => $"Closing {Editor}...",
        _ => "Checking your plate...",
    };

    private string Name => part == PlatePart.Portrait ? "portrait" : "design";

    public ApplyResult? TakeResult()
    {
        var result = finished;
        finished = null;
        return result;
    }

    /// <summary>Restores whatever the preset has: the portrait, then the design.</summary>
    public ApplyResult Start(PlatePreset preset, ulong owner)
    {
        if (Running) return new(false, "Already restoring.");
        if (preset.Owner != owner) return new(false, "That plate belongs to another character.");
        var what = new List<PlatePart>();
        if (preset.Portrait != null) what.Add(PlatePart.Portrait);
        if (preset.Design != null) what.Add(PlatePart.Design);
        if (what.Count == 0) return new(false, "This plate has nothing saved to restore.");
        if (Visible("SelectYesno") || Visible("SelectOk")) return new(false, "Answer the open dialog first.");
        if (Visible(PortraitWindow) && Visible(DesignWindow)) return new(false, "Close Edit Portrait or Edit Plate Design first.");
        // With an editor open there's no telling what the plate has saved, and Undo needs that. Going on with a restore
        // that's waiting in the editor is fine: it was read before that one started.
        if (PlateReader.EditorOpen() && !reviews.Continues(preset.Id))
            return new(false, $"Close {(Visible(DesignWindow) ? "Edit Plate Design" : "Edit Portrait")} first, so RePlate can keep what your plate has now for Undo.");

        // Another character's reviews can't be followed from here.
        if (owner != this.owner) reviews.Clear();
        this.preset = preset;
        this.owner = owner;
        undoTaken = false;
        undoNote = "";
        finished = null;
        done.Clear();
        matched.Clear();
        parts.Clear();
        foreach (var p in what) parts.Enqueue(p);
        NextPart(Step.OpenPlate);
        Plugin.Log.Information($"Restoring the {string.Join(" and ", what.Select(p => p.ToString().ToLowerInvariant()))} from \"{preset.Name}\".");
        return new(true, Progress);
    }

    public void Stop(string message) => Finish(new ApplyResult(false, message));

    /// <summary>True while a restore of this preset is part way, so the next Restore goes on with it.</summary>
    public bool PartWay(Guid presetId) => reviews.Continues(presetId);

    public void Update()
    {
        if (preset == null)
        {
            WatchReviews();
            return;
        }
        if (GameState.Left(owner))
        {
            Stop("You left the area or logged out, so RePlate stopped.");
            return;
        }
        if (DateTime.UtcNow < nextAction) return;
        // Nothing here opens a dialog; one showing up means something went differently than planned.
        if (Visible("SelectYesno") || Visible("SelectOk"))
        {
            Stop(step is Step.WaitClose or Step.Save
                ? $"{Editor} asked about unsaved changes, so the save may not have gone through. Answer it yourself."
                : "The game asked something RePlate didn't expect, so it stopped. Answer it yourself.");
            return;
        }
        if (Visible(OtherWindow) && step != Step.OpenPlate)
        {
            Stop($"Close {(part == PlatePart.Portrait ? "Edit Plate Design" : "Edit Portrait")} first; RePlate stopped.");
            return;
        }
        var limit = part == PlatePart.Design && step == Step.Check ? DesignLimit : StepLimit;
        if (DateTime.UtcNow - stepStarted > limit)
        {
            Stop(step switch
            {
                Step.OpenPlate => "Your plate didn't open, so RePlate stopped.",
                Step.OpenEditor => $"{Editor} didn't open from the plate's edit menu, so RePlate stopped.",
                Step.WaitEditor => $"{Editor} didn't finish loading, so RePlate stopped. Nothing was saved.",
                Step.Check => $"Putting the {Name} in took too long, so RePlate stopped. Nothing was saved.",
                Step.WaitSaved => $"{Editor} didn't finish saving. Check it yourself.",
                Step.Close or Step.WaitClose => $"Saved, but {Editor} didn't close. Close it yourself.",
                Step.Confirm => $"Saved, but your plate's {Name} doesn't match{mismatch}. Check the plate yourself.",
                _ => "That step took too long, so RePlate stopped.",
            });
            return;
        }

        switch (step)
        {
            case Step.OpenPlate: OpenPlate(); return;
            case Step.OpenEditor: OpenEditor(); return;
            case Step.WaitEditor:
                if (EditorReady()) Go(Step.Apply);
                return;
            case Step.Apply: Apply(); return;
            case Step.Check: Check(); return;
            case Step.Save: Save(); return;
            case Step.WaitSaved:
                // Edit Portrait stays open after Save; it's done once it no longer has unsaved changes.
                if (!Visible(PortraitWindow)) Go(Step.Confirm);
                else if (PortraitEditor.GetEditor(owner, out var saving, out _) == null && !saving->HasDataChanged) Go(Step.Close);
                return;
            case Step.Close: Close(); return;
            case Step.WaitClose:
                if (!Visible(Window)) Go(Step.Confirm);
                return;
            default: Confirm(); return;
        }
    }

    private void OpenPlate()
    {
        if (PlateReader.GetOwnCard(owner, out _) == null)
        {
            SettleReviews();
            TakeUndo();
            Go(Step.OpenEditor);
            return;
        }
        if (Visible("CharaCard") && asked) return;
        if (Visible("CharaCard"))
        {
            Stop("Someone else's plate is open. Close it first.");
            return;
        }
        if (!asked)
        {
            if (new PlateReader().OpenOwnPlate(owner) is { } problem)
            {
                Stop(problem);
                return;
            }
            asked = true;
        }
    }

    // What the plate has now, kept before anything changes so the restore can be undone. A restore that picks up where
    // a paused one left off keeps the first one's, so undo still goes back to the plate from before either.
    private void TakeUndo()
    {
        if (undoTaken) return;
        undoTaken = true;
        if (reviews.Continues(preset!.Id)) return;
        undo = null;
        var body = Plugin.PlayerState;
        var capture = new PlateReader().Capture(owner, body.Race.RowId, body.Tribe.RowId, (byte)body.Sex);
        if (capture.Preset is not { } before)
        {
            Plugin.Log.Information($"Nothing to undo to for this restore: {capture.Message}");
            undoNote = " RePlate couldn't read what your plate had, so this one can't be undone.";
            return;
        }
        // Undoing is a restore too, so what it replaces becomes the new undo, and pressing it again redoes.
        before.Name = store.IsUndo(preset.Id) ? "your plate before the undo" : $"your plate before \"{preset.Name}\"";
        undo = before;
    }

    // Only once something is saved, so a restore that's cancelled or fails doesn't push out an undo worth having.
    private void KeepUndo()
    {
        if (undo == null) return;
        store.AddUndo(undo);
        store.Save();
        undo = null;
    }

    // Between restores: notices when the player has saved or closed an editor RePlate left for them.
    private void WatchReviews()
    {
        var now = DateTime.UtcNow;
        if (now < nextWatch) return;
        nextWatch = now + Pace;
        foreach (var (id, name) in reviews.Waiting)
        {
            var which = Enum.Parse<PlatePart>(name);
            if (Visible(which == PlatePart.Portrait ? PortraitWindow : DesignWindow))
            {
                closedSince.Remove(which);
                // Edit Portrait stays open after Save, with nothing unsaved in it.
                if (which == PlatePart.Portrait && PortraitEditor.Unsaved(owner) == false) KeepUndo();
                continue;
            }
            var closed = now - (closedSince.TryGetValue(which, out var since) ? since : closedSince[which] = now);
            if (closed < SavedDelay) continue;
            // A save shows once the server has answered; until then it reads as before, so give it a while.
            if (Fingerprint(which, owner) is not { } saved || closed < NotSavedDelay && !reviews.Changed(id, name, saved)) continue;
            Settle(id, name, saved);
        }
    }

    // The same at the start of a restore, when it has to be decided now.
    private void SettleReviews()
    {
        foreach (var which in Enum.GetValues<PlatePart>())
        {
            if (Visible(which == PlatePart.Portrait ? PortraitWindow : DesignWindow) || Fingerprint(which, owner) is not { } saved) continue;
            foreach (var (id, name) in reviews.Waiting.Where(w => w.Part == which.ToString())) Settle(id, name, saved);
            reviews.DropOutdated(which.ToString(), saved);
        }
    }

    private void Settle(Guid id, string which, string saved)
    {
        var kept = reviews.Settle(id, which, saved);
        Plugin.Log.Information($"The {which.ToLowerInvariant()} left for review was {(kept ? "saved" : "not saved")}.");
        if (kept) KeepUndo();
    }

    // The plate's edit menu lists Edit Portrait first and Edit Plate Design second.
    private void OpenEditor()
    {
        savedBefore = null;
        if (Visible(Window))
        {
            // Edit Portrait stays open after Save. When the player has saved what was left for them, close it and go on.
            if (part == PlatePart.Portrait && reviews.IsWaiting(preset!.Id, part.ToString()) && PortraitEditor.Unsaved(owner) == false)
            {
                if (!asked) PortraitEditor.Close();
                asked = true;
                Wait(Pace);
                return;
            }
            Go(Step.WaitEditor);
            return;
        }
        SettleReviews();
        // Nothing to do when the plate already has it, or still has what the player saved after looking it over.
        var now = Fingerprint(part, owner);
        if (Kept() is { Count: 0 } || now != null && reviews.IsDone(preset!.Id, part.ToString(), now))
        {
            Plugin.Log.Information($"The {Name} is already done for \"{preset!.Name}\".");
            matched.Add(Name);
            NextOrFinish();
            return;
        }
        // What the plate has saved now, before the editor starts changing it.
        savedBefore = now;
        var menu = Addon("CharaCardEditMenu");
        if (menu == null) return;
        var list = Clicks.FirstList(menu);
        if (list == null || list->GetItemCount() != EditMenuRows)
        {
            Stop("The plate's edit menu isn't laid out the way RePlate expects, so it stopped.");
            return;
        }
        list->DispatchItemEvent(part == PlatePart.Portrait ? 0 : 1, AtkEventType.ListItemClick);
        Go(Step.WaitEditor);
    }

    private bool EditorReady() => part == PlatePart.Portrait
        ? PortraitEditor.GetEditor(owner, out _, out _) == null
        : Addon(DesignWindow) != null && PlateReader.GetOwnCard(owner, out _) == null;

    private void Apply()
    {
        var applied = part == PlatePart.Portrait ? portraits.Apply(preset!, owner) : designs.Start(preset!, owner, quiet: true);
        if (!applied.Applied)
        {
            Stop(applied.Message);
            return;
        }
        Go(Step.Check);
        if (part == PlatePart.Portrait) Wait(SettleTime);
    }

    private void Check()
    {
        ApplyResult check;
        if (part == PlatePart.Portrait)
        {
            check = portraits.Verify(preset!, owner);
            if (!check.Applied && !reapplied)
            {
                // A freshly opened editor can still be settling its camera; put the portrait in once more.
                reapplied = true;
                Go(Step.Apply);
                return;
            }
        }
        else
        {
            if (designs.Running) return;
            check = designs.Last ?? new ApplyResult(false, "The design didn't finish.");
        }
        if (!check.Applied)
        {
            Stop($"{check.Message} {Editor} is left open; nothing was saved.");
            return;
        }
        // Shared plates always stop here so the player has the last look, and so does a portrait made on another body,
        // which frames differently, or one the game warns about; so do your own with the setting on.
        var body = Plugin.PlayerState;
        var otherBody = part == PlatePart.Portrait && preset!.MadeOnOtherBody(body.Race.RowId, body.Tribe.RowId, (byte)body.Sex);
        if (pauseBeforeSave() || preset!.Imported || otherBody || !check.Clean)
        {
            if (savedBefore != null) reviews.Begin(preset!.Id, part.ToString(), savedBefore, parts.Count == 0);
            closedSince.Remove(part);
            var rest = parts.Count > 0 ? " Once it's saved, press Restore again for the design." : "";
            var message = preset!.Imported ? SharedMessage() : check.Message;
            if (otherBody && !preset.Imported) message += " It was made on a different race or gender, so check the framing.";
            Finish(new ApplyResult(true, $"{message}{rest}{undoNote}", false));
            return;
        }
        Go(Step.Save);
    }

    private void Save()
    {
        var window = Addon(Window);
        if (window == null)
        {
            Stop($"{Editor} closed before it was saved.");
            return;
        }
        // Found by click number: Edit Portrait's struct field named SaveButton is really its close button.
        var number = part == PlatePart.Portrait ? PortraitSave : DesignSave;
        var save = Clicks.FindButton(window, number);
        // The editor can take a moment to notice the change and enable Save.
        if ((save == null || !save->IsEnabled) && DateTime.UtcNow - stepStarted < TimeSpan.FromSeconds(3))
        {
            Wait(TimeSpan.FromMilliseconds(250));
            return;
        }
        // One more look in the same frame as the click: still your own plate, the same values, and nothing the game warns about.
        if (Unready() is { } problem)
        {
            Stop($"{problem} {Editor} is left open; nothing was saved.");
            return;
        }
        if (!Clicks.Button(save, number))
        {
            Plugin.Log.Information($"{Editor} save button: {Clicks.Describe(save)}");
            Stop($"{Editor}'s Save button wasn't available. Nothing was saved.");
            return;
        }
        KeepUndo();
        // Edit Plate Design closes itself after saving.
        Go(part == PlatePart.Portrait ? Step.WaitSaved : Step.WaitClose);
    }

    // Why this mustn't be saved right now, or null.
    private string? Unready()
    {
        if (part == PlatePart.Portrait)
        {
            var check = portraits.Verify(preset!, owner);
            return check.Clean ? null : check.Message;
        }
        if (PlateReader.GetOwnCard(owner, out var card) is { } problem) return problem;
        var differences = DesignEditor.Differences(card, preset!.Design!);
        return differences.Count == 0 ? null : $"The design changed before it was saved: {string.Join(", ", differences)}.";
    }

    private void Close()
    {
        var open = Addon(PortraitWindow);
        if (open == null)
        {
            Go(Step.Confirm);
            return;
        }
        if (!Clicks.ButtonWithParam(open, PortraitClose))
        {
            Plugin.Log.Information($"Close button: {Clicks.Describe(Clicks.FindButton(open, PortraitClose))}");
            Stop("Saved, but Edit Portrait's close button wasn't available. Close it yourself.");
            return;
        }
        Go(Step.WaitClose);
    }

    private void Confirm()
    {
        var differences = Kept();
        if (differences == null) return;
        if (differences.Count > 0)
        {
            mismatch = ": " + string.Join(", ", differences);
            return;
        }
        Plugin.Log.Information($"The {Name} from \"{preset!.Name}\" is saved.");
        done.Add(Name);
        NextOrFinish();
    }

    // A shared plate always ends with the player's look, so its message is an invitation rather than a report.
    private string SharedMessage()
    {
        var warning = part == PlatePart.Portrait && portraits.GameWarning is { } w ? $" The game warns that {w}." : "";
        var kept = part == PlatePart.Portrait ? portraits.Kept : designs.Kept;
        return $"{(part == PlatePart.Portrait ? "Portrait" : "Design")} Applied! Look it over and press Save if it's looking good.{warning}{kept}";
    }

    // What the plate has saved for this part, as text, to notice when the player saves after a review.
    private static string? Fingerprint(PlatePart part, ulong owner)
    {
        if (PlateReader.GetOwnCard(owner, out var card) != null) return null;
        if (part == PlatePart.Portrait)
            return System.Text.Json.JsonSerializer.Serialize(
                PortraitData.FromGame(card->PortraitData, card->BannerBg, card->BannerFrame, card->BannerDecoration));
        var d = card->PlateDesign;
        var decorations = new List<ushort>();
        for (var i = 0; i < d.NumDecorations && i < d.Decorations.Length; i++) decorations.Add(d.Decorations[i]);
        return $"{d.BasePlate}/{d.TopBorder}/{d.BottomBorder}/{string.Join(",", decorations)}/{card->InvertPortraitPlacement}";
    }

    // What your plate keeps, compared with the preset; null while it can't be read. With the design editor open the
    // plate shows its unsaved picks, so this is only asked when the part's editor is closed.
    private List<string>? Kept()
    {
        if (PlateReader.GetOwnCard(owner, out var card) != null) return null;
        if (part == PlatePart.Design) return DesignEditor.Differences(card, preset!.Design!);
        if (card->IsNotCreated || card->WasResetDueToFantasia) return ["portrait"];
        var saved = PortraitData.FromGame(card->PortraitData, card->BannerBg, card->BannerFrame, card->BannerDecoration);
        return PortraitCheck.Differences(preset!.Portrait!, saved);
    }

    private void NextOrFinish()
    {
        if (parts.Count > 0)
        {
            NextPart(Step.OpenEditor);
            return;
        }
        var message = done.Count switch
        {
            0 => "Your plate already matches this one.",
            2 => "Portrait and design restored and saved.",
            _ => $"{char.ToUpperInvariant(done[0][0])}{done[0][1..]} restored and saved" +
                 (matched.Count > 0 ? $"; the {matched[0]} already matched." : "."),
        };
        Finish(new ApplyResult(true, done.Count > 0 ? message + undoNote : message, undoNote.Length == 0 || done.Count == 0));
    }

    private void NextPart(Step first)
    {
        part = parts.Dequeue();
        reapplied = false;
        mismatch = "";
        Go(first);
    }

    private void Go(Step next)
    {
        step = next;
        asked = false;
        stepStarted = DateTime.UtcNow;
        Wait(Pace);
    }

    private void Wait(TimeSpan gap) => nextAction = DateTime.UtcNow + gap;

    private void Finish(ApplyResult result)
    {
        if (preset == null) return;
        if (designs.Running) designs.Stop(result.Message);
        Plugin.Log.Information($"Restore ended at {part} {step}: {result.Message}");
        preset = null;
        finished = result;
    }

    private static bool Visible(string name)
    {
        var addon = Plugin.GameGui.GetAddonByName(name);
        return !addon.IsNull && addon.IsVisible;
    }

    private static AtkUnitBase* Addon(string name)
    {
        var addon = Plugin.GameGui.GetAddonByName(name);
        return addon.IsNull || !addon.IsVisible || !addon.IsReady ? null : (AtkUnitBase*)addon.Address;
    }
}

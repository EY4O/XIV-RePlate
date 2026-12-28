namespace RePlate.Core.Plates;

/// <summary>
/// Remembers the parts of a restore left in an editor for the player to look over, and works out from what the plate
/// has saved afterwards whether they saved it or closed the editor. A part only counts as done while the plate still
/// has what they saved, so cancelling, or changing the plate later, means the next Restore puts it in again.
/// </summary>
public sealed class ReviewLog
{
    private sealed class Entry
    {
        public required string Before;
        public bool Last;
        public string? Saved;
    }

    private readonly Dictionary<(Guid Preset, string Part), Entry> entries = [];

    /// <summary>
    /// A part is in the editor, waiting for the player. Before is what the plate had saved until now; last is whether
    /// it's the last part of the restore, so saving it finishes the whole thing.
    /// </summary>
    public void Begin(Guid preset, string part, string before, bool last = false) =>
        entries[(preset, part)] = new Entry { Before = before, Last = last };

    /// <summary>Parts whose outcome isn't known yet.</summary>
    public IReadOnlyList<(Guid Preset, string Part)> Waiting => entries.Where(e => e.Value.Saved == null).Select(e => e.Key).ToList();

    public bool IsWaiting(Guid preset, string part) => entries.TryGetValue((preset, part), out var entry) && entry.Saved == null;

    /// <summary>True while this preset has a part being looked over, or one saved and the rest still to do.</summary>
    public bool Continues(Guid preset) => entries.Keys.Any(k => k.Preset == preset);

    /// <summary>
    /// The editor is closed and this is what the plate has saved: different means the player saved, the same means they
    /// didn't. Returns whether it was saved.
    /// </summary>
    public bool Settle(Guid preset, string part, string now)
    {
        if (!entries.TryGetValue((preset, part), out var entry)) return false;
        if (entry.Saved != null) return true;
        if (now == entry.Before)
        {
            entries.Remove((preset, part));
            return false;
        }
        entry.Saved = now;
        if (entry.Last) Forget(preset);
        return true;
    }

    /// <summary>Forgets saved parts the plate no longer has, because something else was saved over them.</summary>
    public void DropOutdated(string part, string now)
    {
        foreach (var key in entries.Where(e => e.Key.Part == part && e.Value.Saved is { } saved && saved != now).Select(e => e.Key).ToList())
            entries.Remove(key);
    }

    /// <summary>Whether the player saved this part after looking it over, and the plate still has it.</summary>
    public bool IsDone(Guid preset, string part, string now) =>
        entries.TryGetValue((preset, part), out var entry) && entry.Saved == now;

    /// <summary>Whether the plate shows anything else than it did before this part was left for review.</summary>
    public bool Changed(Guid preset, string part, string now) => entries.TryGetValue((preset, part), out var entry) && entry.Before != now;

    public void Clear() => entries.Clear();

    private void Forget(Guid preset)
    {
        foreach (var key in entries.Keys.Where(k => k.Preset == preset).ToList()) entries.Remove(key);
    }
}

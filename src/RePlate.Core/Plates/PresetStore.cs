using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RePlate.Core.Plates;

/// <summary>
/// Saved plates for every character, kept in plates.json, along with each character's plates from before their last few
/// restores so they can be undone. The file before the last save stays beside it as plates.json.bak.
/// </summary>
public sealed class PresetStore
{
    public const int UndoKept = 5;

    private const int CurrentVersion = 1;

    private readonly string path;
    private readonly List<PlatePreset> presets = [];
    // Oldest first, so versions of RePlate that keep only one read the newest.
    private readonly List<PlatePreset> undo = [];
    private bool canWrite = true;
    private List<PlatePreset>? lastGood;

    // Undo is left out of backups and of files with none, and older versions of RePlate skip over it.
    private sealed record Document(int Version, List<PlatePreset> Presets,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<PlatePreset>? Undo = null);

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public PresetStore(string path)
    {
        this.path = path;
        if (!File.Exists(path)) return;
        try
        {
            Load(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Leave a file we can't read alone rather than overwrite it.
            canWrite = false;
            if (IsNewer(path))
            {
                Error = "Your plates were saved by a newer version of RePlate. Update RePlate to use them; nothing will be saved until then.";
                return;
            }
            Error = "Saved plates could not be read, so changes won't be saved this session: " + ex.Message;
            lastGood = ReadCopy(path + ".bak");
        }
    }

    public string? Error { get; private set; }
    public bool Exists => File.Exists(path);
    public bool CanWrite => canWrite;

    /// <summary>How many plates and portraits the copy from before the last save has, when the library itself couldn't be read.</summary>
    public int? RecoverableCount => canWrite ? null : lastGood?.Count;

    /// <summary>
    /// Goes back to the copy from before the last save. The file that couldn't be read is kept under another name. If it
    /// reads after all (it was only in use before), it's used instead.
    /// </summary>
    public bool Recover()
    {
        if (canWrite || lastGood == null) return false;
        try
        {
            try
            {
                Load(path);
            }
            catch (JsonException)
            {
                File.Copy(path, $"{path}.damaged-{DateTime.Now:yyyyMMdd-HHmmss}", true);
                Load(path + ".bak");
            }
            canWrite = true;
            lastGood = null;
            // The copy just used stays as it is until the library itself is whole again.
            return Save(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Error = "The earlier copy couldn't be used: " + ex.Message;
            return false;
        }
    }

    private void Load(string from)
    {
        var document = ReadDocument(File.ReadAllText(from));
        presets.Clear();
        undo.Clear();
        presets.AddRange(document.Presets);
        // An undo that doesn't hold together is only dropped; it's not worth refusing the whole library over.
        undo.AddRange((document.Undo ?? []).Where(p => Sound(p) && p.Kind == PresetKind.Plate)
            .GroupBy(p => p.Owner).SelectMany(g => g.TakeLast(UndoKept)));
        foreach (var preset in presets.Concat(undo)) preset.Name ??= "";
    }

    private static List<PlatePreset>? ReadCopy(string copy)
    {
        try
        {
            return File.Exists(copy) ? ReadDocument(File.ReadAllText(copy)).Presets : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static bool IsNewer(string file)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(file));
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty(nameof(Document.Version), out var version) &&
                   version.ValueKind == JsonValueKind.Number && version.TryGetInt32(out var number) && number > CurrentVersion;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    /// <summary>This character's plates or portraits: favourites first, then newest first.</summary>
    public IReadOnlyList<PlatePreset> For(ulong owner, PresetKind kind = PresetKind.Plate) =>
        presets.Where(p => p.Owner == owner && p.Kind == kind)
            .OrderByDescending(p => p.Favorite).ThenByDescending(p => p.UpdatedAt).ToList();

    /// <summary>Everything saved, for a backup. Optionally just one character's.</summary>
    public IReadOnlyList<PlatePreset> All(ulong? owner = null) =>
        presets.Where(p => owner == null || p.Owner == owner).ToList();

    public PlatePreset? Get(Guid id) => presets.FirstOrDefault(p => p.Id == id);

    public void Add(PlatePreset preset)
    {
        presets.RemoveAll(p => p.Id == preset.Id);
        presets.Add(preset);
    }

    public bool Remove(Guid id) => presets.RemoveAll(p => p.Id == id) > 0;

    /// <summary>What this character's plate had before their last restore, or null.</summary>
    public PlatePreset? UndoFor(ulong owner) => undo.LastOrDefault(p => p.Owner == owner);

    /// <summary>What this character's plate had before each of their last few restores, newest first.</summary>
    public IReadOnlyList<PlatePreset> UndoHistory(ulong owner) => undo.Where(p => p.Owner == owner).Reverse().ToList();

    public bool IsUndo(Guid id) => undo.Any(p => p.Id == id);

    /// <summary>
    /// Keeps a plate as its owner's newest undo. The same plate further back moves up instead of being kept twice, and
    /// the oldest make room.
    /// </summary>
    public void AddUndo(PlatePreset plate)
    {
        undo.RemoveAll(p => p.Owner == plate.Owner && PresetRules.SameSetup(p, plate));
        undo.Add(plate);
        while (undo.Count(p => p.Owner == plate.Owner) > UndoKept) undo.Remove(undo.First(p => p.Owner == plate.Owner));
    }

    /// <summary>The library file's contents, as plates.json and backups hold it.</summary>
    public static string Write(IEnumerable<PlatePreset> presets) =>
        JsonSerializer.Serialize(new Document(CurrentVersion, presets.ToList()), Options);

    /// <summary>Reads a library file, refusing it whole if anything in it doesn't hold together.</summary>
    public static List<PlatePreset> Read(string json) => ReadDocument(json).Presets;

    private static Document ReadDocument(string json)
    {
        var document = JsonSerializer.Deserialize<Document>(json, Options);
        if (document is not { Version: CurrentVersion, Presets: not null } || document.Presets.Any(p => !Sound(p)))
            throw new JsonException("The file is not a RePlate library.");
        return document;
    }

    private static bool Sound(PlatePreset? p) =>
        p != null && p.Id != Guid.Empty && p.Owner != 0 && (p.Portrait != null || p.Design != null) &&
        (p.Portrait == null || p.Portrait.IsValid()) && (p.Design == null || p.Design.Decorations is { Length: <= 16 });

    /// <summary>Writes the library. False, with <see cref="Error"/> set, when it couldn't be.</summary>
    public bool Save() => Save(true);

    private bool Save(bool keepCopy)
    {
        if (!canWrite) return false;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            var temporary = path + ".tmp";
            using (var file = File.Create(temporary))
            {
                file.Write(Encoding.UTF8.GetBytes(
                    JsonSerializer.Serialize(new Document(CurrentVersion, presets, undo.Count > 0 ? undo : null), Options)));
                // All the way to the disk before it takes the old file's place, so losing power can't leave an empty library.
                file.Flush(true);
            }
            if (keepCopy) KeepCopy();
            File.Move(temporary, path, true);
            Error = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Error = "Couldn't save your plates: " + ex.Message;
            return false;
        }
    }

    // The library as it was, for when the new one can't be read some day. Saving goes on without it if it can't be made.
    private void KeepCopy()
    {
        try
        {
            if (File.Exists(path)) File.Copy(path, path + ".bak", true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

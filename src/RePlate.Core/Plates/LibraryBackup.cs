using System.IO.Compression;
using System.Text;
using System.Text.Json;
using RePlate.Core.Images;

namespace RePlate.Core.Plates;

/// <summary>
/// A backup read back in: the plates and portraits, and the pictures that came with them. PicturesLeftOut counts the ones
/// past what RePlate will hold at once.
/// </summary>
public sealed record BackupContents(List<PlatePreset> Presets, Dictionary<Guid, byte[]> Pictures, int PicturesLeftOut = 0);

/// <summary>
/// One zip file with the library (plates.json) and its pictures (images/&lt;id&gt;.png), for moving to a new PC or to
/// another character. Reading one is strict, the same as for a share code; a bad backup is refused whole.
/// </summary>
public static class LibraryBackup
{
    private const string LibraryEntry = "plates.json";
    private const int MaxEntries = 2000;
    private const int MaxJsonBytes = 16 * 1024 * 1024;
    // The pictures are held in memory until they're written, so there's a limit to all of them together too.
    private const long MaxPictureBytes = 512L * 1024 * 1024;

    /// <summary>Writes a backup. Returns how many pictures were left out because they couldn't be read.</summary>
    public static async Task<int> ExportAsync(Stream output, IReadOnlyList<PlatePreset> presets, ImageFiles files, CancellationToken token)
    {
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, true);
        var library = zip.CreateEntry(LibraryEntry, CompressionLevel.Optimal);
        await using (var stream = library.Open())
            await stream.WriteAsync(Encoding.UTF8.GetBytes(PresetStore.Write(presets)), token).ConfigureAwait(false);

        var leftOut = 0;
        foreach (var preset in presets)
        {
            var path = files.PathFor(preset.Id);
            if (!File.Exists(path)) continue;
            byte[] png;
            try
            {
                png = await ImageFiles.ReadAsync(path, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                // One damaged picture isn't worth going without a backup of everything else.
                leftOut++;
                continue;
            }
            // PNGs are already compressed; storing them keeps the backup quick to make.
            var entry = zip.CreateEntry($"images/{preset.Id:N}.png", CompressionLevel.NoCompression);
            await using var stream = entry.Open();
            await stream.WriteAsync(png, token).ConfigureAwait(false);
        }
        return leftOut;
    }

    public static BackupContents Read(Stream input, long maxPictureBytes = MaxPictureBytes)
    {
        try
        {
            using var zip = new ZipArchive(input, ZipArchiveMode.Read, true);
            if (zip.Entries.Count > MaxEntries) throw new InvalidDataException("That backup has more in it than RePlate expects.");
            var library = zip.GetEntry(LibraryEntry) ?? throw new InvalidDataException("That isn't a RePlate backup.");
            var presets = PresetStore.Read(Encoding.UTF8.GetString(ReadEntry(library, MaxJsonBytes)));
            if (presets.Select(p => p.Id).Distinct().Count() != presets.Count) throw new InvalidDataException("That backup lists a plate twice.");
            foreach (var preset in presets)
            {
                // The name can be missing from a file made by hand, whatever its type says.
                if (preset.Name is null || !PresetRules.Sensible(preset.Kind, preset.Race, preset.Tribe, preset.Sex, preset.Portrait, preset.Design))
                    throw new InvalidDataException("That backup has a plate with values no plate could have.");
                preset.Name = PlatePreset.CleanName(preset.Name);
            }

            var pictures = new Dictionary<Guid, byte[]>();
            var leftOut = 0;
            var room = maxPictureBytes;
            foreach (var preset in presets)
            {
                if (zip.GetEntry($"images/{preset.Id:N}.png") is not { } entry) continue;
                if (room < Math.Min(entry.Length, ImageFiles.MaxBytes))
                {
                    leftOut++;
                    continue;
                }
                var png = ReadEntry(entry, ImageFiles.MaxBytes);
                ImageFiles.ReadHeader(png);
                pictures[preset.Id] = png;
                room -= png.Length;
            }
            return new BackupContents(presets, pictures, leftOut);
        }
        catch (JsonException)
        {
            throw new InvalidDataException("That backup's plates couldn't be read.");
        }
    }

    /// <summary>
    /// Works out what adding a backup changes: everything goes to this character, or with no owner each plate goes back
    /// to the character it was saved on. A plate that's already there, by its id or because it has the same name and
    /// settings, is left alone, except that its picture is put back if it's gone. One that's here under another
    /// character comes in as a copy with a new id, so both keep their own. Reads the store, so run it where that's used.
    /// </summary>
    public static ImportPlan Plan(PresetStore store, ImageFiles files, BackupContents backup, ulong? owner)
    {
        var adding = new List<PlatePreset>();
        var pictures = new List<(Guid, byte[])>();
        int alreadyHere = 0, putBack = 0;
        foreach (var preset in backup.Presets)
        {
            var id = preset.Id;
            var to = owner ?? preset.Owner;
            backup.Pictures.TryGetValue(id, out var png);
            var sameId = store.Get(id);
            var here = sameId?.Owner == to ? sameId : store.All(to).FirstOrDefault(p => Same(p, preset));
            if (here != null)
            {
                alreadyHere++;
                if (png == null || File.Exists(files.PathFor(here.Id))) continue;
                pictures.Add((here.Id, png));
                putBack++;
                continue;
            }
            if (sameId != null) preset.Id = Guid.NewGuid();
            preset.Owner = to;
            if (png != null) pictures.Add((preset.Id, png));
            adding.Add(preset);
        }
        return new ImportPlan(adding, pictures, alreadyHere, putBack);
    }

    private static bool Same(PlatePreset a, PlatePreset b) => a.Kind == b.Kind && a.Name == b.Name && PresetRules.SameSetup(a, b);

    // Zip entries say how big they are, but that can't be trusted, so reading stops at the limit either way.
    private static byte[] ReadEntry(ZipArchiveEntry entry, int limit)
    {
        if (entry.Length > limit) throw new InvalidDataException("Something in that backup is too large.");
        using var stream = entry.Open();
        using var copy = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (copy.Length + read > limit) throw new InvalidDataException("Something in that backup is too large.");
            copy.Write(buffer, 0, read);
        }
        return copy.ToArray();
    }
}

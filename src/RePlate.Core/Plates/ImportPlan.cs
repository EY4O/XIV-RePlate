using RePlate.Core.Images;

namespace RePlate.Core.Plates;

/// <summary>What adding a backup did.</summary>
public sealed record BackupImport(int Added, int AlreadyHere, int PicturesPutBack = 0);

/// <summary>
/// What an import is going to add, worked out before anything changes. The pictures can then be written in the
/// background, and only adding the plates themselves has to happen where the store is used.
/// </summary>
public sealed record ImportPlan(IReadOnlyList<PlatePreset> Adding, IReadOnlyList<(Guid Id, byte[] Png)> Pictures, int AlreadyHere,
    int PicturesPutBack = 0)
{
    /// <summary>Writes the pictures. Returns how many couldn't be; their plates still come in.</summary>
    public async Task<int> SavePicturesAsync(ImageFiles files, CancellationToken token)
    {
        var failed = 0;
        foreach (var (id, png) in Pictures)
        {
            try
            {
                await files.SaveAsync(id, png, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed++;
            }
        }
        return failed;
    }

    /// <summary>Adds the plates to the store; the caller saves it.</summary>
    public BackupImport AddTo(PresetStore store)
    {
        foreach (var preset in Adding) store.Add(preset);
        return new BackupImport(Adding.Count, AlreadyHere, PicturesPutBack);
    }
}

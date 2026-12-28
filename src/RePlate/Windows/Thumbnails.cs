using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Interface.Textures.TextureWraps;
using RePlate.Core.Images;

namespace RePlate.Windows;

/// <summary>
/// Small copies of the pictures for lists and cards, made in the background a few at a time. Only the ones on screen are
/// asked for, and the ones that haven't been for a while are let go. A picture that changes is made again.
/// </summary>
public sealed class Thumbnails(ImageFiles files) : IDisposable
{
    private const int LoadingAtOnce = 3;
    private const int LongestSide = 1024;
    private static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan KeepFor = TimeSpan.FromSeconds(30);

    private sealed class Entry
    {
        public DateTime Written;
        public DateTime CheckAt;
        public DateTime LastAsked;
        public bool Broken;
        public Task<PictureSizes>? Loading;
        public PictureSizes? Picture;
    }

    private readonly Dictionary<Guid, Entry> entries = [];
    private DateTime nextTidy;

    /// <summary>The picture to fill a card's box with, or null while it loads or when there isn't one.</summary>
    public IDalamudTextureWrap? Get(Guid id, Vector2 box)
    {
        if (!entries.TryGetValue(id, out var entry)) entries[id] = entry = new Entry();

        // Look at the file now and then, not every frame, to notice a new or replaced picture.
        var now = DateTime.UtcNow;
        entry.LastAsked = now;
        if (now >= entry.CheckAt)
        {
            entry.CheckAt = now + CheckEvery;
            var path = files.PathFor(id);
            var written = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : default;
            if (written != entry.Written)
            {
                entry.Written = written;
                entry.Broken = false;
                Drop(entry);
            }
        }

        if (entry.Loading is { IsCompleted: true } done)
        {
            entry.Loading = null;
            if (done.IsCompletedSuccessfully) entry.Picture = done.Result;
            else
            {
                // Not tried again until the file changes.
                entry.Broken = true;
                Plugin.Log.Warning(done.Exception!, "A picture couldn't be shown");
            }
        }
        if (entry.Picture == null && entry.Loading == null && !entry.Broken && entry.Written != default &&
            entries.Values.Count(e => e.Loading is { IsCompleted: false }) < LoadingAtOnce)
        {
            var path = files.PathFor(id);
            entry.Loading = Task.Run(() => LoadAsync(path));
        }
        Tidy(now);
        return entry.Picture?.Fill(box);
    }

    private static async Task<PictureSizes> LoadAsync(string path)
    {
        var png = await ImageFiles.ReadAsync(path, CancellationToken.None);
        return await PictureSizes.TakeAsync(await Plugin.TextureProvider.CreateFromImageAsync(png, "RePlate card"), LongestSide);
    }

    private void Tidy(DateTime now)
    {
        if (now < nextTidy) return;
        nextTidy = now + KeepFor;
        foreach (var id in entries.Where(e => now - e.Value.LastAsked > KeepFor).Select(e => e.Key).ToList()) Forget(id);
    }

    /// <summary>Lets go of a picture that was deleted.</summary>
    public void Forget(Guid id)
    {
        if (!entries.Remove(id, out var entry)) return;
        Drop(entry);
    }

    public void Dispose()
    {
        foreach (var entry in entries.Values) Drop(entry);
        entries.Clear();
    }

    // A picture still loading is disposed when it arrives, since nothing will show it.
    private static void Drop(Entry entry)
    {
        entry.Picture?.Dispose();
        entry.Picture = null;
        entry.Loading?.ContinueWith(t => { if (t.IsCompletedSuccessfully) t.Result.Dispose(); }, TaskScheduler.Default);
        entry.Loading = null;
    }
}

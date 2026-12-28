using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Lumina.Data.Files;
using RePlate.Core.Images;

namespace RePlate.Windows;

/// <summary>
/// The game's icons and the plugin's own pictures, shrunk once to the exact size they're drawn at and put on whole pixels, so they come out sharp.
/// The game's own copy shows until that's ready. Draw thread only.
/// </summary>
internal static class SharpImages
{
    private static readonly TimeSpan KeepFor = TimeSpan.FromMinutes(1);

    private readonly record struct Key(string File, uint Icon, bool Hq, int Size);

    private sealed class Entry
    {
        public required Task<IDalamudTextureWrap?> Loading;
        public DateTime LastAsked;
    }

    private static readonly Dictionary<Key, Entry> Entries = [];
    private static DateTime nextTidy;

    /// <summary>One of the game's icons as an item of this size, or an empty item while it loads or when there is none.</summary>
    public static void DrawIcon(uint iconId, bool hq, float size) =>
        Draw(iconId == 0 ? null : Icon(iconId, hq, size), size);

    /// <summary>One of the game's icons, to be drawn at this size, or null while it loads.</summary>
    public static IDalamudTextureWrap? Icon(uint iconId, bool hq, float size)
    {
        var pixels = Math.Max(1, (int)MathF.Round(size));
        return Get(new Key("", iconId, hq, pixels), () => LoadIconAsync(iconId, hq, pixels)) ??
               (Plugin.TextureProvider.TryGetFromGameIcon(new GameIconLookup(iconId, hq), out var original) ? original.GetWrapOrDefault() : null);
    }

    /// <summary>A square picture that ships with the plugin, as an item of this size. Nothing when it can't be read.</summary>
    public static void DrawFile(string path, float size)
    {
        var pixels = Math.Max(1, (int)MathF.Round(size));
        if ((Get(new Key(path, 0, false, pixels), () => LoadFileAsync(path, pixels)) ??
             Plugin.TextureProvider.GetFromFile(path).GetWrapOrDefault()) is { } picture) Draw(picture, size);
    }

    /// <summary>Lets go of every picture, when the plugin unloads.</summary>
    public static void Clear()
    {
        foreach (var entry in Entries.Values) Drop(entry);
        Entries.Clear();
    }

    private static void Draw(IDalamudTextureWrap? picture, float size)
    {
        var at = ImGui.GetCursorScreenPos();
        ImGui.SetCursorScreenPos(new Vector2(MathF.Round(at.X), MathF.Round(at.Y)));
        var pixels = new Vector2(MathF.Round(size));
        if (picture != null) ImGui.Image(picture.Handle, pixels);
        else ImGui.Dummy(pixels);
    }

    private static IDalamudTextureWrap? Get(Key key, Func<Task<IDalamudTextureWrap?>> load)
    {
        var now = DateTime.UtcNow;
        if (!Entries.TryGetValue(key, out var entry)) Entries[key] = entry = new Entry { Loading = Task.Run(() => TryAsync(key, load)) };
        entry.LastAsked = now;
        Tidy(now);
        return entry.Loading.IsCompletedSuccessfully ? entry.Loading.Result : null;
    }

    // A picture that can't be shrunk is drawn as it was before, so this is never worth more than a line in the log.
    private static async Task<IDalamudTextureWrap?> TryAsync(Key key, Func<Task<IDalamudTextureWrap?>> load)
    {
        try
        {
            return await load();
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, $"Couldn't shrink a picture: {key}");
            return null;
        }
    }

    private static async Task<IDalamudTextureWrap?> LoadIconAsync(uint iconId, bool hq, int size)
    {
        if (!Plugin.TextureProvider.TryGetIconPath(new GameIconLookup(iconId, hq), out var path) ||
            Plugin.DataManager.GetFile<TexFile>(path) is not { } file) return null;
        var (width, height) = (file.Header.Width, file.Header.Height);
        return await ShrinkAsync(RawImageSpecification.Bgra32(width, height), file.ImageData, size);
    }

    private static async Task<IDalamudTextureWrap?> LoadFileAsync(string path, int size)
    {
        var picture = await Plugin.TextureProvider.CreateFromImageAsync(await File.ReadAllBytesAsync(path), "RePlate picture");
        var (full, pixels) = await Plugin.TextureReadback.GetRawImageAsync(picture);
        // The two formats with four bytes a pixel and the opacity last.
        return full.DxgiFormat is 28 or 87 ? await ShrinkAsync(full, pixels, size) : null;
    }

    // Null when the picture is no larger than it's drawn: then there's nothing to gain.
    private static async Task<IDalamudTextureWrap?> ShrinkAsync(RawImageSpecification full, byte[] pixels, int size)
    {
        if (full.Width != full.Height || full.Width <= size) return null;
        var small = PictureShrink.Shrink(pixels, full.Pitch, full.Width, full.Height, size, size);
        return await Plugin.TextureProvider.CreateFromRawAsync(full with { Width = size, Height = size, Pitch = size * 4 }, small, "RePlate picture");
    }

    private static void Tidy(DateTime now)
    {
        if (now < nextTidy) return;
        nextTidy = now + KeepFor;
        foreach (var key in Entries.Where(e => now - e.Value.LastAsked > KeepFor).Select(e => e.Key).ToList())
        {
            Drop(Entries[key]);
            Entries.Remove(key);
        }
    }

    // One still loading is let go when it arrives.
    private static void Drop(Entry entry) =>
        entry.Loading.ContinueWith(t => { if (t.IsCompletedSuccessfully) t.Result?.Dispose(); }, TaskScheduler.Default);
}

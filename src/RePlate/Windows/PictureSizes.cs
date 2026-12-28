using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;

namespace RePlate.Windows;

/// <summary>
/// A picture in ever smaller copies, each half the one before. Drawing from a copy near the size it's shown at keeps it
/// smooth; a large picture shrunk in one go loses pixels and gets rough edges.
/// </summary>
internal sealed class PictureSizes : IDisposable
{
    // Copies whose shorter side would be below this aren't made.
    private const int Smallest = 32;

    // Large to small.
    private readonly List<IDalamudTextureWrap> copies = [];

    /// <summary>The smallest copy that is still at least this wide, or null when they're all smaller.</summary>
    public IDalamudTextureWrap? AtLeast(float width) => copies.LastOrDefault(c => c.Width >= width);

    /// <summary>The copy to fill a box of this size with, cropping what's over.</summary>
    public IDalamudTextureWrap Fill(Vector2 box)
    {
        var largest = copies[0];
        return AtLeast(largest.Width * Math.Max(box.X / largest.Width, box.Y / largest.Height)) ?? largest;
    }

    /// <summary>The copies of a picture that stays its owner's.</summary>
    public static Task<PictureSizes> CopiesOfAsync(IDalamudTextureWrap picture) => MakeAsync(picture, int.MaxValue, false);

    /// <summary>Takes a picture over and keeps only the sizes with no side longer than this. There is always one.</summary>
    public static Task<PictureSizes> TakeAsync(IDalamudTextureWrap picture, int longestSide) => MakeAsync(picture, longestSide, true);

    private static async Task<PictureSizes> MakeAsync(IDalamudTextureWrap picture, int longestSide, bool own)
    {
        var sizes = new PictureSizes();
        var current = picture;
        var keep = !own;
        try
        {
            while (true)
            {
                var last = Math.Min(current.Width, current.Height) / 2 < Smallest;
                if (!keep && (last && sizes.copies.Count == 0 || Math.Max(current.Width, current.Height) <= longestSide))
                {
                    sizes.copies.Add(current);
                    keep = true;
                }
                if (last) break;
                var half = await Plugin.TextureProvider.CreateFromExistingTextureAsync(current, new TextureModificationArgs
                {
                    Uv0 = Vector2.Zero,
                    Uv1 = Vector2.One,
                    NewWidth = current.Width / 2,
                    NewHeight = current.Height / 2,
                }, leaveWrapOpen: true, debugName: "RePlate picture");
                if (!keep) current.Dispose();
                current = half;
                keep = false;
            }
            return sizes;
        }
        catch
        {
            if (!keep) current.Dispose();
            sizes.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        foreach (var copy in copies) copy.Dispose();
        copies.Clear();
    }
}

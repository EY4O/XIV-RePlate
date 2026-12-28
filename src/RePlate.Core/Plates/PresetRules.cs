namespace RePlate.Core.Plates;

/// <summary>What a plate or portrait from outside (a share code or a backup) has to look like to be let in.</summary>
public static class PresetRules
{
    private const int MaxDecorations = 8;
    // Camera and head/eye numbers are small; anything far outside this didn't come from the game.
    private const float MaxVector = 100f;
    private const float MaxAnimation = 100_000f;

    public static bool Sensible(PresetKind kind, uint race, uint tribe, byte sex, PortraitSettings? portrait, PlateDesign? design)
    {
        if (portrait == null && design == null) return false;
        if (!Enum.IsDefined(kind) || kind == PresetKind.Portrait && (portrait == null || design != null)) return false;
        if (sex > 1 || race > 100 || tribe > 100) return false;
        if (portrait is { } p)
        {
            if (!p.IsValid()) return false;
            if (p.CameraPosition.Concat(p.CameraTarget).Concat(p.HeadDirection).Concat(p.EyeDirection).Any(v => Math.Abs(v) > MaxVector))
                return false;
            if (Math.Abs(p.AnimationProgress) > MaxAnimation) return false;
        }
        return design is null or { Decorations.Length: <= MaxDecorations };
    }

    /// <summary>The same portrait and the same design, whatever they're called.</summary>
    public static bool SameSetup(PlatePreset a, PlatePreset b) => SamePortrait(a.Portrait, b.Portrait) && SameDesign(a.Design, b.Design);

    private static bool SamePortrait(PortraitSettings? a, PortraitSettings? b) =>
        a == null || b == null ? a == b : PortraitCheck.Differences(a, b).Count == 0;

    // Decorations count by which ones there are; the order and the empty places don't change the plate.
    private static bool SameDesign(PlateDesign? a, PlateDesign? b) =>
        a == null || b == null ? a == b
            : a.BasePlate == b.BasePlate && a.TopBorder == b.TopBorder && a.BottomBorder == b.BottomBorder &&
              a.InvertPortraitPlacement == b.InvertPortraitPlacement &&
              a.Decorations.Where(d => d != 0).Order().SequenceEqual(b.Decorations.Where(d => d != 0).Order());
}

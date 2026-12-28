using RePlate.Core.Plates;
using Xunit;

namespace RePlate.Core.Tests;

public class PresetTests : IDisposable
{
    private readonly string path = Path.Combine(Path.GetTempPath(), $"replate-{Guid.NewGuid():N}.json");

    public void Dispose()
    {
        foreach (var file in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(path) + "*")) File.Delete(file);
    }

    internal static PortraitSettings Portrait(ushort pose = 50) => new()
    {
        CameraPosition = [-0.84375f, 0.26757812f, 1.7480469f, 0],
        CameraTarget = [0.0836792f, -0.57714844f, 0.19421387f, 0],
        ImageRotation = 0,
        CameraZoom = 200,
        Pose = pose,
        AnimationProgress = 165.6f,
        Expression = 0,
        HeadDirection = [0, 0],
        EyeDirection = [0.3474121f, 0.08673096f],
        DirectionalRed = 212,
        DirectionalGreen = 141,
        DirectionalBlue = 255,
        DirectionalBrightness = 105,
        DirectionalVerticalAngle = 133,
        DirectionalHorizontalAngle = 133,
        AmbientRed = 51,
        AmbientGreen = 51,
        AmbientBlue = 51,
        AmbientBrightness = 168,
        Background = 158,
        Frame = 3,
        Accent = 105,
    };

    private static PlatePreset Preset(ulong owner, string name, DateTimeOffset updated) => new()
    {
        Name = name,
        Owner = owner,
        CreatedAt = updated,
        UpdatedAt = updated,
        Portrait = Portrait(),
        Design = new PlateDesign { BasePlate = 111, TopBorder = 0, BottomBorder = 3, Decorations = [262, 4, 21, 0, 265], InvertPortraitPlacement = true },
    };

    [Fact]
    public void NamesAreTrimmedAndShortened()
    {
        Assert.Equal("My plate", PlatePreset.CleanName("  My\tplate \n"));
        Assert.Equal(PlatePreset.MaxNameLength, PlatePreset.CleanName(new string('a', 200)).Length);
        Assert.Equal("", PlatePreset.CleanName("   "));
    }

    [Fact]
    public void PortraitsWithBrokenNumbersAreInvalid()
    {
        Assert.True(Portrait().IsValid());
        Assert.False((Portrait() with { CameraPosition = [0, 0, 0] }).IsValid());
        Assert.False((Portrait() with { EyeDirection = [float.NaN, 0] }).IsValid());
        Assert.False((Portrait() with { AnimationProgress = float.PositiveInfinity }).IsValid());
    }

    [Fact]
    public void PresetsSurviveASaveAndReload()
    {
        var store = new PresetStore(path);
        var original = Preset(1, "Raid night", DateTimeOffset.UnixEpoch);
        store.Add(original);
        store.Save();

        var loaded = Assert.Single(new PresetStore(path).For(1));
        Assert.Equal(original.Id, loaded.Id);
        Assert.Equal("Raid night", loaded.Name);
        Assert.Equal(original.Portrait!.EyeDirection, loaded.Portrait!.EyeDirection);
        Assert.Equal(158, loaded.Portrait.Background);
        Assert.Equal([262, 4, 21, 0, 265], loaded.Design!.Decorations);
        Assert.True(loaded.Design.InvertPortraitPlacement);
    }

    [Fact]
    public void EachCharacterSeesItsOwnPlatesNewestFirst()
    {
        var store = new PresetStore(path);
        store.Add(Preset(1, "Old", DateTimeOffset.UnixEpoch));
        store.Add(Preset(1, "New", DateTimeOffset.UnixEpoch.AddDays(1)));
        store.Add(Preset(2, "Other", DateTimeOffset.UnixEpoch));

        Assert.Equal(["New", "Old"], store.For(1).Select(p => p.Name));
        Assert.Equal("Other", Assert.Single(store.For(2)).Name);
        Assert.True(store.Remove(store.For(1)[0].Id));
        Assert.Equal("Old", Assert.Single(store.For(1)).Name);
    }

    [Fact]
    public void FavouritesComeFirstAndAreKept()
    {
        var store = new PresetStore(path);
        store.Add(Preset(1, "Old favourite", DateTimeOffset.UnixEpoch));
        store.Add(Preset(1, "Newest", DateTimeOffset.UnixEpoch.AddDays(2)));
        store.Add(Preset(1, "Newer", DateTimeOffset.UnixEpoch.AddDays(1)));
        store.For(1).Single(p => p.Name == "Old favourite").Favorite = true;
        store.Save();

        Assert.Equal(["Old favourite", "Newest", "Newer"], new PresetStore(path).For(1).Select(p => p.Name));
    }

    [Fact]
    public void AnUnreadableFileIsLeftAlone()
    {
        File.WriteAllText(path, "{ broken");
        var store = new PresetStore(path);
        store.Add(Preset(1, "New", DateTimeOffset.UnixEpoch));
        store.Save();

        Assert.False(store.CanWrite);
        Assert.NotNull(store.Error);
        Assert.Equal("{ broken", File.ReadAllText(path));
    }

    private static PlatePreset Different(ulong owner, string name, ushort pose)
    {
        var preset = Preset(owner, name, DateTimeOffset.UnixEpoch);
        preset.Portrait = Portrait(pose);
        return preset;
    }

    [Fact]
    public void EachCharacterKeepsTheirLastFewUndosAcrossAReload()
    {
        var store = new PresetStore(path);
        for (ushort i = 1; i <= PresetStore.UndoKept + 2; i++) store.AddUndo(Different(1, $"Before {i}", i));
        store.AddUndo(Different(2, "The alt's", 1));
        store.Save();

        var loaded = new PresetStore(path);
        Assert.Equal(["Before 7", "Before 6", "Before 5", "Before 4", "Before 3"], loaded.UndoHistory(1).Select(p => p.Name));
        Assert.Equal("Before 7", loaded.UndoFor(1)?.Name);
        Assert.Equal("The alt's", loaded.UndoFor(2)?.Name);
        Assert.Null(loaded.UndoFor(3));
        Assert.Empty(loaded.For(1));
    }

    [Fact]
    public void UndoingAndRedoingKeepsBothPlatesAndTheOlderOnes()
    {
        var store = new PresetStore(path);
        store.AddUndo(Different(1, "Oldest", 1));
        var before = Different(1, "Before the restore", 2);
        store.AddUndo(before);

        // Undoing puts pose 2 back and keeps pose 3, which it replaced; redoing does the opposite.
        store.AddUndo(Different(1, "Restored", 3));
        Assert.Equal(["Restored", "Before the restore", "Oldest"], store.UndoHistory(1).Select(p => p.Name));
        store.AddUndo(Different(1, "Before the restore, again", 2));
        Assert.Equal(["Before the restore, again", "Restored", "Oldest"], store.UndoHistory(1).Select(p => p.Name));
        Assert.False(store.IsUndo(before.Id));
    }

    [Fact]
    public void TheSameSetupIsRecognisedWhateverItsNameOrDecorationOrder()
    {
        var a = Preset(1, "One", DateTimeOffset.UnixEpoch);
        var b = Preset(1, "Two", DateTimeOffset.UnixEpoch);
        b.Design = b.Design! with { Decorations = [265, 21, 4, 262] };
        Assert.True(PresetRules.SameSetup(a, b));

        b.Design = b.Design with { InvertPortraitPlacement = false };
        Assert.False(PresetRules.SameSetup(a, b));
        b.Design = null;
        Assert.False(PresetRules.SameSetup(a, b));
    }

    [Fact]
    public void ADamagedLibraryCanGoBackToTheCopyBeforeIt()
    {
        var store = new PresetStore(path);
        store.Add(Preset(1, "First", DateTimeOffset.UnixEpoch));
        store.Save();
        store.Add(Preset(1, "Second", DateTimeOffset.UnixEpoch));
        store.Save();
        File.WriteAllBytes(path, new byte[200]);

        var damaged = new PresetStore(path);
        Assert.False(damaged.CanWrite);
        Assert.Equal(1, damaged.RecoverableCount);
        Assert.True(damaged.Recover());
        Assert.True(damaged.CanWrite);
        Assert.Null(damaged.Error);
        Assert.Equal("First", Assert.Single(new PresetStore(path).For(1)).Name);
        Assert.Single(Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(path) + ".damaged-*"));
        Assert.Single(PresetStore.Read(File.ReadAllText(path + ".bak")));
    }

    [Fact]
    public void ALibraryFromANewerVersionIsNotReplacedByAnOlderCopy()
    {
        var store = new PresetStore(path);
        store.Add(Preset(1, "First", DateTimeOffset.UnixEpoch));
        store.Save();
        store.Save();
        File.WriteAllText(path, """{ "Version": 2, "Presets": [] }""");

        var newer = new PresetStore(path);
        Assert.Null(newer.RecoverableCount);
        Assert.False(newer.Recover());
        Assert.Contains("newer", newer.Error);
        Assert.Equal("""{ "Version": 2, "Presets": [] }""", File.ReadAllText(path));
    }

    [Fact]
    public void AnotherBodyIsNoticed()
    {
        var preset = Preset(1, "Before the Fantasia", DateTimeOffset.UnixEpoch);
        (preset.Race, preset.Tribe, preset.Sex) = (5, 10, 1);
        Assert.False(preset.MadeOnOtherBody(5, 10, 1));
        Assert.True(preset.MadeOnOtherBody(5, 9, 1));
        Assert.True(preset.MadeOnOtherBody(5, 10, 0));
    }

    [Fact]
    public void BackupsLeaveTheUndoOut()
    {
        var store = new PresetStore(path);
        var plate = Preset(1, "Raid night", DateTimeOffset.UnixEpoch);
        store.Add(plate);
        store.AddUndo(Preset(1, "Before raid night", DateTimeOffset.UnixEpoch));

        var backup = PresetStore.Write(store.All());

        Assert.DoesNotContain("Undo", backup);
        Assert.Equal(plate.Id, Assert.Single(PresetStore.Read(backup)).Id);
    }

    [Fact]
    public void LibrariesFromBeforeUndoStillLoad()
    {
        var store = new PresetStore(path);
        store.Add(Preset(1, "Raid night", DateTimeOffset.UnixEpoch));
        store.Save();
        Assert.DoesNotContain("Undo", File.ReadAllText(path));

        var loaded = new PresetStore(path);
        Assert.True(loaded.CanWrite);
        Assert.Null(loaded.UndoFor(1));
        Assert.Single(loaded.For(1));
    }
}

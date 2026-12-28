using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using RePlate.Core.Plates;
using RePlate.Game;

namespace RePlate.Windows;

/// <summary>What a plate or portrait holds, by name and picture, the same way wherever it's shown.</summary>
public static class Summary
{
    public static void Portrait(PortraitSettings? portrait)
    {
        Theme.Section("Portrait");
        if (portrait == null)
        {
            ImGui.TextDisabled("Not saved with this plate.");
            return;
        }
        Line("Pose", Names.Pose(portrait.Pose), Names.PoseIcon(portrait.Pose));
        Line("Expression", Names.Expression(portrait.Expression), Names.ExpressionIcon(portrait.Expression));
        Line("Background", Names.Background(portrait.Background), Names.BackgroundIcon(portrait.Background));
        Line("Frame", Names.Frame(portrait.Frame), Names.FrameIcon(portrait.Frame));
        Line("Accent", Names.Accent(portrait.Accent), Names.AccentIcon(portrait.Accent));
        Light("Main light", portrait.DirectionalRed, portrait.DirectionalGreen, portrait.DirectionalBlue, portrait.DirectionalBrightness);
        Light("Ambient light", portrait.AmbientRed, portrait.AmbientGreen, portrait.AmbientBlue, portrait.AmbientBrightness);
    }

    public static void Design(PlateDesign? design)
    {
        Theme.Section("Plate design");
        if (design == null)
        {
            ImGui.TextDisabled("Not saved with this plate.");
            return;
        }
        // Every part is listed, None included, so plates line up when you flick between them.
        Row("Base plate", Names.BasePlate(design.BasePlate));
        Row("Pattern overlay", Names.Decoration(design, DecorationKind.Pattern));
        Row("Backing", Names.Decoration(design, DecorationKind.Backing));
        Row("Top border", Names.Border(design.TopBorder));
        Row("Bottom border", Names.Border(design.BottomBorder));
        Row("Portrait frame", Names.Decoration(design, DecorationKind.PortraitFrame));
        Row("Plate frame", Names.Decoration(design, DecorationKind.PlateFrame));
        Row("Accent", Names.Decoration(design, DecorationKind.Accent));
        Row("Layout", design.InvertPortraitPlacement ? "Flipped" : "Standard");
    }

    // The choice's own picture from the game's lists, then what it is.
    private static void Line(string label, string value, uint icon)
    {
        var start = ImGui.GetCursorScreenPos();
        var size = new Vector2(ImGui.GetTextLineHeight() + 6 * ImGuiHelpers.GlobalScale);
        Ui.GameIcon(icon, start, size, 3 * ImGuiHelpers.GlobalScale);
        Text(label, value, size);
    }

    // A swatch of the light's colour, and how bright it is.
    private static void Light(string label, byte red, byte green, byte blue, byte brightness)
    {
        var start = ImGui.GetCursorScreenPos();
        var scale = ImGuiHelpers.GlobalScale;
        var size = new Vector2(ImGui.GetTextLineHeight() + 6 * scale);
        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(start, start + size, ImGui.GetColorU32(new Vector4(red / 255f, green / 255f, blue / 255f, 1)), 3 * scale);
        draw.AddRect(start, start + size, ImGui.GetColorU32(Theme.Edge), 3 * scale);
        Text(label, $"Brightness {brightness}", size);
        Ui.Tip($"Red {red}, green {green}, blue {blue}");
    }

    // The same rows without a picture, as tall as the ones with, so the two columns line up.
    private static void Row(string label, string value) => Text(label, value, new Vector2(0, ImGui.GetTextLineHeight() + 6 * ImGuiHelpers.GlobalScale));

    private static void Text(string label, string value, Vector2 icon)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var start = ImGui.GetCursorScreenPos();
        var draw = ImGui.GetWindowDrawList();
        var y = start.Y + (icon.Y - ImGui.GetTextLineHeight()) / 2;
        var x = start.X + icon.X + (icon.X > 0 ? 8 * scale : 0);
        var valueX = x + 100 * scale;
        var end = start.X + ImGui.GetContentRegionAvail().X;
        draw.AddText(new Vector2(x, y), ImGui.GetColorU32(Theme.Muted), label);
        var shown = Ui.Fit(value, end - valueX);
        draw.AddText(new Vector2(valueX, y), ImGui.GetColorU32(ImGuiCol.Text), shown);
        ImGui.Dummy(new Vector2(end - start.X, icon.Y - 2 * scale));
        if (shown != value) Ui.Tip(value);
    }

    /// <summary>A small star, a little under the text's size and centred on the line, with the cursor left after it.</summary>
    public static void Star()
    {
        const float Scale = 0.7f;
        var line = ImGui.GetTextLineHeight();
        Ui.Icon(ImGui.GetWindowDrawList(), FontAwesomeIcon.Star, ImGui.GetCursorScreenPos() + new Vector2(line / 2), Theme.AccentText, Scale);
        ImGui.Dummy(new Vector2(line));
        ImGui.SameLine(0, 4 * ImGuiHelpers.GlobalScale);
    }
}

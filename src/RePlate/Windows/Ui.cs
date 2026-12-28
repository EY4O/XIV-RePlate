using System;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;

namespace RePlate.Windows;

/// <summary>Small drawing helpers shared by the windows.</summary>
internal static class Ui
{
    public static void Tip(string text)
    {
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(text);
    }

    /// <summary>Like <see cref="Tip"/>, but also shows on a disabled control.</summary>
    public static void TipAlways(string text)
    {
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip(text);
    }

    public static string Ago(DateTimeOffset time)
    {
        var age = DateTimeOffset.UtcNow - time;
        return age.TotalMinutes < 1 ? "just now"
            : age.TotalHours < 1 ? $"{age.TotalMinutes:0} min ago"
            : age.TotalDays < 1 ? $"{age.TotalHours:0} h ago"
            : $"{age.TotalDays:0} d ago";
    }

    public static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, $"Couldn't open {url}");
        }
    }

    /// <summary>
    /// A message in a tinted box as wide as the window, wrapped so none of it is cut off. With close, it has an X at the
    /// right and returns true when that's pressed.
    /// </summary>
    public static bool Notice(string text, Tone tone, bool close = false)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var color = Theme.Color(tone);
        var icon = tone switch
        {
            Tone.Good => FontAwesomeIcon.CheckCircle,
            Tone.Warning or Tone.Bad => FontAwesomeIcon.ExclamationTriangle,
            _ => FontAwesomeIcon.InfoCircle,
        };
        var padding = new Vector2(10, 6) * scale;
        var line = ImGui.GetTextLineHeight();
        var iconRoom = line + 10 * scale;
        var closeRoom = close ? line + 8 * scale : 0;
        var width = ImGui.GetContentRegionAvail().X;
        var wrap = Math.Max(60 * scale, width - padding.X * 2 - iconRoom - closeRoom);
        var size = new Vector2(width, ImGui.CalcTextSize(text, false, wrap).Y + padding.Y * 2);
        var min = ImGui.GetCursorScreenPos();
        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(min, min + size, ImGui.GetColorU32(color with { W = 0.12f }), 5 * scale);
        draw.AddRect(min, min + size, ImGui.GetColorU32(color with { W = 0.35f }), 5 * scale);
        Icon(draw, icon, min + padding + new Vector2(line / 2), color);
        draw.AddText(ImGui.GetFont(), ImGui.GetFontSize(), min + padding + new Vector2(iconRoom, 0),
            ImGui.GetColorU32(ImGuiCol.Text), text, wrap);

        var closed = false;
        if (close)
        {
            var center = new Vector2(min.X + size.X - padding.X - line / 2, min.Y + padding.Y + line / 2);
            ImGui.SetCursorScreenPos(center - new Vector2(line / 2 + 3 * scale));
            closed = ImGui.InvisibleButton("##closeNotice", new Vector2(line + 6 * scale));
            Icon(draw, FontAwesomeIcon.Times, center, ImGui.IsItemHovered() ? color : Theme.Muted, 0.9f);
            Tip("Hide this message");
            ImGui.SetCursorScreenPos(min);
        }
        ImGui.Dummy(size);
        return closed;
    }

    /// <summary>An icon centred on a point, straight onto a draw list.</summary>
    public static void Icon(ImDrawListPtr draw, FontAwesomeIcon icon, Vector2 center, Vector4 color, float scale = 1)
    {
        var text = icon.ToIconString();
        var made = Theme.IconFont(icon, scale);
        if (made != null) scale = 1;
        using ((made ?? Plugin.PluginInterface.UiBuilder.IconFontHandle).Push())
        {
            var size = ImGui.CalcTextSize(text) * scale;
            draw.AddText(ImGui.GetFont(), ImGui.GetFontSize() * scale, center - size / 2, ImGui.GetColorU32(color), text);
        }
    }

    /// <summary>
    /// What an empty list or tab shows: an icon, a line on what goes here and one on how to get it. Centred.
    /// </summary>
    public static void Empty(FontAwesomeIcon icon, string title, string text)
    {
        var scale = ImGuiHelpers.GlobalScale;
        ImGuiHelpers.ScaledDummy(18);
        var width = ImGui.GetContentRegionAvail().X;
        var start = ImGui.GetCursorScreenPos();
        Icon(ImGui.GetWindowDrawList(), icon, start + new Vector2(width / 2, 18 * scale), Theme.Muted, 1.9f);
        ImGui.Dummy(new Vector2(1, 40 * scale));
        Centered(title);
        // Short lines read better than one that runs the whole width.
        var height = CenteredLines(ImGui.GetCursorScreenPos() + new Vector2(width / 2, 0), text, Math.Min(width - 16 * scale, 340 * scale));
        ImGui.Dummy(new Vector2(1, height + 6 * scale));
    }

    /// <summary>Muted text wrapped at spaces, each line centred on a point's x. Returns how tall it came out.</summary>
    public static float CenteredLines(Vector2 top, string text, float width)
    {
        var draw = ImGui.GetWindowDrawList();
        var step = ImGui.GetTextLineHeight() + 2 * ImGuiHelpers.GlobalScale;
        var y = 0f;
        var line = "";
        foreach (var word in text.Split(' '))
        {
            var longer = line.Length == 0 ? word : $"{line} {word}";
            if (line.Length > 0 && ImGui.CalcTextSize(longer).X > width)
            {
                Draw();
                line = word;
            }
            else line = longer;
        }
        Draw();
        return y;

        void Draw()
        {
            draw.AddText(top + new Vector2(-ImGui.CalcTextSize(line).X / 2, y), ImGui.GetColorU32(Theme.Muted), line);
            y += step;
        }
    }

    /// <summary>The part of a picture that fills a box of this shape, cropping its longer side evenly.</summary>
    public static (Vector2 Uv0, Vector2 Uv1) Cover(Vector2 picture, Vector2 box)
    {
        var pictureAspect = picture.X / picture.Y;
        var boxAspect = box.X / box.Y;
        if (pictureAspect > boxAspect)
        {
            var part = boxAspect / pictureAspect;
            return (new Vector2((1 - part) / 2, 0), new Vector2((1 + part) / 2, 1));
        }
        var height = pictureAspect / boxAspect;
        return (new Vector2(0, (1 - height) / 2), new Vector2(1, (1 + height) / 2));
    }

    /// <summary>Shortens text with "..." until it fits.</summary>
    public static string Fit(string text, float width)
    {
        if (ImGui.CalcTextSize(text).X <= width) return text;
        while (text.Length > 1 && ImGui.CalcTextSize(text + "...").X > width) text = text[..^1];
        return text + "...";
    }

    /// <summary>One of the game's own icons filling a rounded square, or just the square while it loads or has none.</summary>
    public static void GameIcon(uint icon, Vector2 min, Vector2 size, float rounding)
    {
        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(min, min + size, ImGui.GetColorU32(Theme.Well), rounding);
        // On whole pixels, where a picture made at this size is sharp.
        min = new Vector2(MathF.Round(min.X), MathF.Round(min.Y));
        size = new Vector2(MathF.Round(size.X), MathF.Round(size.Y));
        if (icon == 0 || SharpImages.Icon(icon, false, Math.Max(size.X, size.Y)) is not { } picture) return;
        var (uv0, uv1) = Cover(picture.Size, size);
        draw.AddImageRounded(picture.Handle, min, min + size, uv0, uv1, 0xFFFFFFFF, rounding);
    }

    public static void Centered(string text)
    {
        var width = ImGui.CalcTextSize(text).X;
        ImGui.SetCursorPosX(Math.Max(0, (ImGui.GetContentRegionAvail().X - width) / 2) + ImGui.GetCursorPosX());
        ImGui.TextUnformatted(text);
    }

    /// <summary>Wrapped text in the muted colour.</summary>
    public static void Note(string text)
    {
        using (ImRaii.PushColor(ImGuiCol.Text, Theme.Muted)) ImGui.TextWrapped(text);
    }

    /// <summary>The plugin's logo, centred.</summary>
    public static void Logo(float size)
    {
        var path = Path.Combine(Plugin.PluginInterface.AssemblyLocation.DirectoryName ?? "", "images", "logo.png");
        var scaled = size * ImGuiHelpers.GlobalScale;
        ImGui.SetCursorPosX(Math.Max(0, (ImGui.GetContentRegionAvail().X - scaled) / 2) + ImGui.GetCursorPosX());
        SharpImages.DrawFile(path, scaled);
    }
}

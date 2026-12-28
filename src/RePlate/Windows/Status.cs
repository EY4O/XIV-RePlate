namespace RePlate.Windows;

/// <summary>The last thing a tab had to say, shown under its buttons until it's closed or something newer comes along.</summary>
public sealed class Status
{
    private string text = "";
    private Tone tone;

    public void Set(string message, Tone kind = Tone.Info) => (text, tone) = (message, kind);

    public void Clear() => text = "";

    public void Draw()
    {
        if (text.Length > 0 && Ui.Notice(text, tone, close: true)) Clear();
    }
}

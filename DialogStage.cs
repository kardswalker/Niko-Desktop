namespace NikoDesktop;

/// <summary>
/// The Director's view of the text box. Dialog windows come and go (a closed window cannot be shown again);
/// this adapter creates one when a script needs it and forwards the player's close.
/// </summary>
public sealed class DialogStage(Func<DialogWindow?> current, Func<DialogWindow> open, Settings settings, Func<Assets> assets) : IDialogStage
{
    public bool IsOpen => current() is { IsVisible: true };
    public event Action? ClosedByUser;

    /// <summary>Called by the pet window for every new dialog window.</summary>
    public void Attach(DialogWindow d) => d.UserClosed += () => ClosedByUser?.Invoke();

    public void SetFace(string face) => current()?.SetFace(face);
    public Task SayAsync(string text, string? face, bool waitForReading, CancellationToken ct) => open().SayAsync(text, face, waitForReading, ct);
    public Task<int> ChoiceAsync(IReadOnlyList<string> labels, TimeSpan timeout, CancellationToken ct) => open().ChoiceAsync(labels, timeout, ct);
    public Task<string?> AskAsync(string prompt, TimeSpan timeout, CancellationToken ct) => open().AskAsync(prompt, timeout, ct);
    public void Close() => current()?.Close();
    /// <summary>With sound effects turned off, sounds are muted but still count as played.</summary>
    public bool PlaySound(string name) => !settings.Sound || assets().PlaySound(name);
    public void ScriptEnded() => current()?.ScriptEnded();
}

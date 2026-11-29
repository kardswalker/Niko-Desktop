namespace NikoDesktop;

/// <summary>How Niko's body performs. The WPF pet window implements it; tests use a fake (§5.1).</summary>
public interface IPetStage
{
    /// <summary>Walks to the target. Ends with <c>interrupted</c> when the player drags Niko.</summary>
    Task<StepResult> MoveAsync(MoveTarget target, CancellationToken ct);
    void Turn(Direction direction);
    Task EmoteAsync(string emote, CancellationToken ct);
    Task<bool> WaitForClickAsync(TimeSpan timeout, CancellationToken ct);
    /// <summary>Remembers where <c>move: back</c> returns to.</summary>
    void MarkScriptStart();
    /// <summary>True pauses wandering and idle talk.</summary>
    bool ScriptRunning { set; }
}

/// <summary>How the text box performs (§5.1, §5.2).</summary>
public interface IDialogStage
{
    bool IsOpen { get; }
    /// <summary>Raised only when the player closes the box, not when a script or the program does.</summary>
    event Action? ClosedByUser;
    void SetFace(string face);
    /// <summary>Opens the box in talking mode if it is closed, types the text, then (optionally) waits for reading time.</summary>
    Task SayAsync(string text, string? face, bool waitForReading, CancellationToken ct);
    /// <summary>Returns the chosen index, or -1 on timeout.</summary>
    Task<int> ChoiceAsync(IReadOnlyList<string> labels, TimeSpan timeout, CancellationToken ct);
    /// <summary>Returns the typed line, or null on timeout.</summary>
    Task<string?> AskAsync(string prompt, TimeSpan timeout, CancellationToken ct);
    void Close();
    /// <summary>Plays Audio/SE/&lt;name&gt;.wav; false when the file is missing or cannot be played.</summary>
    bool PlaySound(string name);
    /// <summary>Called after every script; a box in talking mode then closes by itself after a while.</summary>
    void ScriptEnded();
}

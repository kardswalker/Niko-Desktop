namespace NikoDesktop;

public enum Severity { Error, Warn, Info }

/// <summary>Messages are Chinese and written for the model, so they can go straight into a rewrite request (§6.2).</summary>
public sealed record Diagnostic(Severity Severity, string Code, string Path, string Message)
{
    public override string ToString() => Path.Length > 0 ? $"{Path}: {Message}" : Message;
    public string Display => $"[{Severity.ToString().ToLowerInvariant()}] {Code} {this}";
}

public sealed record ParseResult(Script? Script, IReadOnlyList<Diagnostic> Diagnostics)
{
    public bool Ok => Script is not null && Diagnostics.All(d => d.Severity != Severity.Error);
    public IEnumerable<Diagnostic> Errors => Diagnostics.Where(d => d.Severity == Severity.Error);
}

/// <summary>Collects diagnostics while parsing or validating.</summary>
public sealed class DiagnosticBag
{
    readonly List<Diagnostic> list = [];
    public IReadOnlyList<Diagnostic> Items => list;
    public void Error(string code, string path, string message) => list.Add(new(Severity.Error, code, path, message));
    public void Warn(string code, string path, string message) => list.Add(new(Severity.Warn, code, path, message));
    public void Add(Diagnostic d) => list.Add(d);
    public void AddRange(IEnumerable<Diagnostic> ds) => list.AddRange(ds);
}

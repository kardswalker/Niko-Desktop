namespace NikoDesktop;

/// <summary>
/// Only one of compute, snapshot, restore and clear runs at a time (§4.4). An async mutex: waiting never blocks a thread.
/// </summary>
public sealed class SandboxLock
{
    public static readonly TimeSpan ComputeWait = TimeSpan.FromSeconds(5);
    readonly SemaphoreSlim gate = new(1, 1);

    public bool IsHeld => gate.CurrentCount == 0;

    /// <summary>Null when the lock was not free within <paramref name="timeout"/>.</summary>
    public async Task<IDisposable?> TryAcquireAsync(TimeSpan timeout, CancellationToken ct = default) =>
        await gate.WaitAsync(timeout, ct).ConfigureAwait(false) ? new Releaser(gate) : null;

    public async Task<IDisposable> AcquireAsync(CancellationToken ct = default)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        return new Releaser(gate);
    }

    public IDisposable Acquire()
    {
        gate.Wait();
        return new Releaser(gate);
    }

    sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        int done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref done, 1) == 0) gate.Release();
        }
    }
}

/// <summary>
/// One sandbox: its paths, file system and lock. The program uses <see cref="Default"/> (one per process, so the lock is
/// process-wide); tests make their own on temporary folders.
/// </summary>
public sealed class Sandbox
{
    public SandboxPaths Paths { get; }
    public SandboxFs Fs { get; }
    public SandboxLock Lock { get; } = new();

    public Sandbox(string root, SandboxQuota? quota = null)
    {
        Paths = new SandboxPaths(root);
        Fs = new SandboxFs(Paths, quota);
    }

    static readonly Lazy<Sandbox> shared = new(() => new Sandbox(SandboxPaths.DefaultRoot), LazyThreadSafetyMode.ExecutionAndPublication);
    public static Sandbox Default => shared.Value;
}

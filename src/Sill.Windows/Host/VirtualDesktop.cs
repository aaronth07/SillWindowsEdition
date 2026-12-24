using Sill.Windows.Protocol;

namespace Sill.Windows.Host;

internal readonly record struct VirtualDisplayMode(int Width, int Height, int Fps = 60)
{
    internal void Validate()
    {
        if (Width is < 640 or > 4096 || Height is < 480 or > 4096 || (Width & 1) != 0 || (Height & 1) != 0 || Fps is not (60 or 120))
            throw new ArgumentOutOfRangeException(nameof(Width), "Virtual desktop dimensions must be even, between 640 by 480 and 4096 by 4096, at 60 or 120 Hz.");
    }

    internal static VirtualDisplayMode ForViewer(Viewport viewport, double captureLimit, int fps, bool stageApps, bool highResolution)
    {
        // iOS measures the panel in points. Its room includes the area behind the controls.
        // Text scale controls the shared window, independently of the display's pixel count.
        double width = viewport.Width, height = viewport.Height;
        if (viewport.Room is { Width: >= 1 and <= 16384, Height: >= 1 and <= 16384 } room &&
            room.Width >= width && room.Height >= height && room.Width <= width * 2 && room.Height <= height * 2)
            (width, height) = (room.Width, room.Height);
        return FromViewport(width, height, highResolution ? captureLimit : 1,
            highResolution && fps > 60 ? 120 : 60, stageApps);
    }

    internal static VirtualDisplayMode FromViewport(double width, double height, double scale, int fps = 60, bool stageApps = false)
    {
        bool retina = scale > 1;
        // Keep a usable Windows work area on a phone without independently stretching its axes.
        // A stage also needs room for an app to rotate without changing the monitor mode.
        double minimum = stageApps && Math.Max(width, height) <= 1.8 * Math.Min(width, height) ? 960 : 640;
        scale = Math.Max(scale, minimum / Math.Min(width, height));
        int longSide = retina ? 4096 : 1920;
        int budget = retina ? 3840 * 2160 : 1920 * 1080;
        scale = Math.Min(scale, Math.Min(longSide / Math.Max(width, height), Math.Sqrt(budget / (width * height))));
        return new(Math.Max(640, (int)(width * scale) & ~1), Math.Max(480, (int)(height * scale) & ~1), fps);
    }

    // Windows may keep a different mode than the one requested. Keep the encoder
    // within the original budget without applying another physical mode change.
    internal double CaptureScale(int width, int height) => Math.Min(1,
        Math.Min((double)Math.Max(Width, Height) / Math.Max(width, height),
            Math.Sqrt((double)Width * Height / ((double)width * height))));
}

internal interface IVirtualDisplayBackend : IDisposable
{
    VirtualDisplayMode? ActivatedMode => null;
    int WatchdogMilliseconds { get; }
    Task<string> AddAsync(Guid owner, VirtualDisplayMode mode, CancellationToken token);
    Task<bool> TryChangeModeAsync(Guid owner, VirtualDisplayMode mode, CancellationToken token) => Task.FromResult(false);
    void Remove(Guid owner);
    void Ping();
    void VerifyOutput(Guid owner) { }
}

/// <summary>Owns one temporary output. Every remove uses this instance's random monitor identifier.</summary>
internal sealed class VirtualDesktop(Func<IVirtualDisplayBackend> open, Func<bool>? beforeRemove = null,
    Func<string, bool>? canReplace = null, Func<bool>? beforeShutdown = null) : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly Guid owner = Guid.NewGuid();
    private readonly CancellationTokenSource lifetime = new();
    private VirtualDisplayMode? desired, active, retainedFor, replaceFor;
    private IVirtualDisplayBackend? backend;
    private CancellationTokenSource? activation;
    private Task? worker;
    private string? displayName, error;
    private bool transitioning;
    private long changedAt;
    private bool failed, needsRemoval;
    private long retryGeneration;
    private bool Ready => !failed && !needsRemoval && !transitioning && desired.HasValue && (desired == active || retainedFor == desired);
    internal string? DisplayName { get { lock (gate) return Ready ? displayName : null; } }
    internal VirtualDisplayMode? DisplayMode { get { lock (gate) return Ready ? active : null; } }
    internal VirtualDisplayMode? OwnedMode { get { lock (gate) return active; } }
    internal string? OwnedDisplayName { get { lock (gate) return displayName; } }
    internal string? Error { get { lock (gate) return error; } }

    internal void SetDesired(VirtualDisplayMode? mode)
    {
        mode?.Validate();
        lock (gate)
        {
            if (desired == mode) return;
            desired = mode; retainedFor = replaceFor = null; changedAt = Environment.TickCount64;
            if (mode is null)
            {
                retryGeneration++;
                failed = false;
                // A viewer can leave while Windows is still enumerating the new monitor.
                if (activation is not null) _ = activation.CancelAsync();
            }
            if (!failed) error = null;
            worker ??= Task.Run(RunAsync);
        }
    }

    private async Task RunAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        long lastPing = 0, lastVerified = 0;
        try
        {
            do
            {
                VirtualDisplayMode? requested;
                long sinceChange, generation;
                bool change, removeFirst;
                lock (gate)
                {
                    requested = desired;
                    generation = retryGeneration;
                    removeFirst = needsRemoval;
                    sinceChange = Environment.TickCount64 - changedAt;
                    change = requested is null ? backend is not null :
                        !failed && (removeFirst || (active != requested && requested != retainedFor));
                }
                if (change && (requested is null || backend is null || sinceChange >= 500))
                {
                    if (!removeFirst && requested is { } next && backend is not null && displayName is { } ownedName &&
                        await KeepOutputAsync(next, ownedName, generation).ConfigureAwait(false)) continue;
                    if (!Clear(request: requested, generation: generation))
                    {
                        // Keep a retained output alive while its window is still being restored.
                        try { backend?.Ping(); }
                        catch (Exception exception) when (exception is IOException or System.ComponentModel.Win32Exception) { }
                        continue;
                    }
                    lock (gate) { if (requested != desired || generation != retryGeneration || failed) continue; }
                    if (requested is { } mode)
                    {
                        using var pending = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                        lock (gate)
                        {
                            if (requested != desired || generation != retryGeneration) continue;
                            activation = pending;
                        }
                        try
                        {
                            backend = open();
                            string name = await backend.AddAsync(owner, mode, pending.Token).ConfigureAwait(false);
                            pending.Token.ThrowIfCancellationRequested();
                            if (string.IsNullOrWhiteSpace(name)) throw new IOException("The virtual display has no active Windows output.");
                            lock (gate)
                            {
                                active = backend.ActivatedMode ?? mode;
                                retainedFor = active != mode ? mode : null;
                                displayName = name;
                                transitioning = false;
                                error = null;
                            }
                        }
                        catch (OperationCanceledException) when (pending.IsCancellationRequested)
                        {
                            lock (gate) needsRemoval = true;
                            Clear(shuttingDown: lifetime.IsCancellationRequested);
                        }
                        catch (Exception exception) when (exception is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
                        {
                            string reason = exception is System.ComponentModel.Win32Exception win32
                                ? $"Windows error {win32.NativeErrorCode}." : exception.Message;
                            Invalidate(generation, $"Virtual display unavailable at {mode.Width} × {mode.Height}, {mode.Fps} Hz. {reason}");
                            Clear();
                        }
                        finally { lock (gate) activation = null; }
                    }
                }
                if (backend is not null && Environment.TickCount64 - lastPing >= backend.WatchdogMilliseconds)
                {
                    try { backend.Ping(); lastPing = Environment.TickCount64; }
                    catch (Exception exception) when (exception is IOException or System.ComponentModel.Win32Exception)
                    {
                        Invalidate(generation, "The virtual display driver stopped responding. Turn Virtual desktop off to share an existing display.");
                        Clear();
                    }
                }
                if (backend is not null && active is not null && !failed && Environment.TickCount64 - lastVerified >= 500)
                {
                    try { backend.VerifyOutput(owner); lastVerified = Environment.TickCount64; }
                    catch (Exception exception) when (exception is IOException or System.ComponentModel.Win32Exception)
                    {
                        Invalidate(generation, exception.Message);
                        Clear();
                    }
                }
            }
            while (await timer.WaitForNextTickAsync(lifetime.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        finally
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (Clear(shuttingDown: true, finalAttempt: attempt == 2)) break;
                if (attempt < 2) await Task.Delay(50).ConfigureAwait(false);
            }
            backend?.Dispose(); backend = null;
        }
    }

    private void Invalidate(long generation, string message)
    {
        lock (gate)
        {
            needsRemoval = true;
            if (generation != retryGeneration || desired is null) return;
            failed = true;
            error = message;
        }
    }

    private async Task<bool> KeepOutputAsync(VirtualDisplayMode next, string ownedName, long generation)
    {
        bool probe;
        lock (gate)
        {
            if (desired != next || generation != retryGeneration) return true;
            probe = replaceFor != next;
            transitioning = true;
        }
        try
        {
            if (probe && await backend!.TryChangeModeAsync(owner, next, lifetime.Token).ConfigureAwait(false))
            {
                lock (gate) { active = next; transitioning = false; error = null; }
                return true;
            }
            bool sameSize = active is { } current && next.Width == current.Width && next.Height == current.Height;
            bool mayReplace = !sameSize && (canReplace?.Invoke(ownedName) ?? true);
            lock (gate)
            {
                if (desired != next) { transitioning = false; return true; }
                if (mayReplace) { replaceFor = next; return false; }
                retainedFor = next;
                transitioning = false;
                error = sameSize ? $"The virtual display remains at {active!.Value.Fps} Hz because the requested refresh rate is unavailable at this size." :
                    "The current virtual display size was kept because Windows has no other active display for the switch.";
                return true;
            }
        }
        catch (Exception exception) when (exception is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // An unconfirmed mode could already have been applied. Keep the owned
            // monitor alive until explicit cleanup and pause capture of its contents.
            Invalidate(generation, "Windows could not confirm the virtual display mode. Turn virtual display sharing off and on to retry.");
            return true;
        }
    }

    private bool Clear(bool shuttingDown = false, VirtualDisplayMode? request = null, long? generation = null, bool finalAttempt = false)
    {
        lock (gate) transitioning = true;
        if (backend != null)
        {
            bool restored;
            try { restored = ((shuttingDown ? beforeShutdown : null) ?? beforeRemove)?.Invoke() ?? true; }
            catch (Exception exception) when (exception is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
            { restored = false; }
            // The user can return to the existing size while the host restores
            // the window. Recheck the request before removing a working output.
            lock (gate)
            {
                if (generation.HasValue && (generation != retryGeneration || request != desired))
                {
                    transitioning = false;
                    return false;
                }
                // An unresponsive window must not keep an idle monitor plugged in
                // indefinitely. StreamHost continues restoring tracked windows after removal.
                bool expired = desired is null && Environment.TickCount64 - changedAt >= 1000;
                if (!restored && !expired && !finalAttempt)
                {
                    transitioning = false;
                    error = "Restoring shared windows before removing the virtual display…";
                    return false;
                }
            }
            try { backend.Remove(owner); }
            catch (Exception exception) when (exception is IOException or System.ComponentModel.Win32Exception)
            {
                lock (gate)
                {
                    needsRemoval = true;
                    error = "The temporary virtual display could not be removed. Check Windows display settings.";
                }
                return false;
            }
            backend.Dispose(); backend = null;
        }
        lock (gate) { active = null; displayName = null; transitioning = false; needsRemoval = false; if (!failed) error = null; }
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        await lifetime.CancelAsync();
        if (worker is not null) await worker.ConfigureAwait(false);
        lifetime.Dispose();
    }
}

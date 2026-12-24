using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace Sill.Windows.Viewer;

// A drag target asks for storage items only after the native drag has begun.
internal sealed class DeferredStorageItems : IDisposable
{
    private readonly CancellationTokenSource cancellation = new(TimeSpan.FromMinutes(3));
    private readonly CancellationToken owner;
    private readonly Func<CancellationToken, Task<IReadOnlyList<string>>> getPaths;
    private readonly Action<Exception?>? finished;
    private readonly object gate = new();
    private Task<IReadOnlyList<string>>? paths;

    internal DeferredStorageItems(CancellationToken owner, Func<CancellationToken, Task<IReadOnlyList<string>>> getPaths,
        Action<Exception?>? finished = null)
    {
        this.owner = owner;
        this.getPaths = getPaths;
        this.finished = finished;
    }

    internal void Attach(DataPackage package)
    {
        package.RequestedOperation = DataPackageOperation.Copy;
        package.SetDataProvider(StandardDataFormats.StorageItems, Provide);
    }

    private async void Provide(DataProviderRequest request)
    {
        var deferral = request.GetDeferral();
        Exception? failure = null;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(owner, cancellation.Token);
            var remaining = request.Deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) throw new OperationCanceledException("The drag target's data deadline expired.");
            if (remaining < TimeSpan.FromMinutes(3)) deadline.CancelAfter(remaining);
            Task<IReadOnlyList<string>> selected;
            deadline.Token.ThrowIfCancellationRequested();
            lock (gate) selected = paths ??= GetPathsAsync();
            var names = await selected.WaitAsync(deadline.Token);
            if (names.Count == 0) throw new InvalidOperationException("No files were received.");
            var items = new List<IStorageItem>(names.Count);
            foreach (string name in names)
                items.Add(await StorageFile.GetFileFromPathAsync(name).AsTask(deadline.Token));
            deadline.Token.ThrowIfCancellationRequested();
            request.SetData(items.ToArray());
        }
        catch (Exception error) { failure = error; if (error is OperationCanceledException) Cancel(); }
        finally
        {
            deferral.Complete();
            finished?.Invoke(failure);
        }
    }

    private async Task<IReadOnlyList<string>> GetPathsAsync()
    {
        using var transfer = CancellationTokenSource.CreateLinkedTokenSource(owner, cancellation.Token);
        transfer.Token.ThrowIfCancellationRequested();
        return await getPaths(transfer.Token).ConfigureAwait(false);
    }

    internal void Cancel() { try { cancellation.Cancel(); } catch (ObjectDisposedException) { } }
    public void Dispose() { Cancel(); cancellation.Dispose(); }
}

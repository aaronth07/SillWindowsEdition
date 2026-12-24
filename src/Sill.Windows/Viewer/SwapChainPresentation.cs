using SharpGen.Runtime;
using Vortice.DXGI;

namespace Sill.Windows.Viewer;

// Retain only a refused back buffer. Each render tick makes at most one retry.
internal sealed class SwapChainPresentation
{
    internal bool IsPending { get; private set; }
    internal Func<IDXGISwapChain3, uint, PresentFlags, Result> Submit { get; set; } =
        static (chain, interval, flags) => chain.Present(interval, flags);

    internal bool Present(IDXGISwapChain3 chain, bool syncToRefresh)
    {
        // A failure must discard the old retry before device recovery can run.
        IsPending = false;
        var result = Submit(chain, syncToRefresh ? 1u : 0u, PresentFlags.DoNotWait);
        if (result == ResultCode.WasStillDrawing)
        {
            IsPending = true;
            return false;
        }
        result.CheckError();
        return true;
    }

    internal bool Retry(IDXGISwapChain3 chain, bool syncToRefresh) =>
        IsPending && Present(chain, syncToRefresh);

    internal void Clear() => IsPending = false;
}

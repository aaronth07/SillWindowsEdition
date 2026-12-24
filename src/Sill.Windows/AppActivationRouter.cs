namespace Sill.Windows;

/// <summary>Accept repeated launches during media probing and dispatch them when WinUI is ready.</summary>
internal sealed class AppActivationRouter
{
    private readonly object gate = new();
    private Func<AppLaunchKind, bool>? receiver;
    private AppLaunchKind? pending;
    private readonly List<AppLaunchKind> pendingActions = [];

    internal bool Dispatch(AppLaunchKind kind)
    {
        lock (gate)
        {
            if (kind == AppLaunchKind.Startup) return true;
            if (receiver is not null) return receiver(kind);
            if (kind is AppLaunchKind.PairDevice or AppLaunchKind.HostSettings)
            {
                if (!pendingActions.Contains(kind)) pendingActions.Add(kind);
            }
            else if (pending != AppLaunchKind.Normal) pending = kind;
            return true;
        }
    }

    internal void Attach(Func<AppLaunchKind, bool> activate)
    {
        lock (gate)
        {
            receiver = activate;
            if (pending is { } kind) activate(kind);
            pending = null;
            foreach (var action in pendingActions) activate(action);
            pendingActions.Clear();
        }
    }
}

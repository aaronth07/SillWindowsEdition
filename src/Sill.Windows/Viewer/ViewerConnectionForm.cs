namespace Sill.Windows.Viewer;

internal sealed record ViewerConnectionForm(bool CanConnect, bool CanForget, bool NeedsCode, string Action, string Hint)
{
    internal static ViewerConnectionForm ForEndpoint(bool valid, bool paired)
    {
        if (!valid) return new(false, false, false, "Connect", "Enter the other computer’s address. Change the port only if needed.");
        if (paired) return new(true, true, false, "Connect", "This host is paired.");
        return new(true, false, true, "Connect", "Enter the host’s code, or leave the code empty if pairing is optional.");
    }
}

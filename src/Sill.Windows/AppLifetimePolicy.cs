using System.Net.Sockets;

namespace Sill.Windows;

internal static class AppLifetimePolicy
{
    internal static bool IsSharingConflict(Exception exception) =>
        exception is IOException && ((exception.HResult & 0xffff) is 32 or 33) ||
        exception is ArgumentException { InnerException: SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse } };

    internal static bool ShouldExit(int openWindows, bool hasTray, bool quitting) =>
        openWindows == 0 && (quitting || !hasTray);
}

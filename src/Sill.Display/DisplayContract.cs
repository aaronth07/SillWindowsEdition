using System;
using System.IO;
using System.Security.Cryptography;

namespace Sill.Display;

// Shared by the standard-user host and the separate, optional display service.
internal static class DisplayContract
{
    internal const string ServiceName = "SillDisplay";
    internal const string ServiceTitle = "Sill virtual display";
    internal const string PipeName = "Sill.Display.v1";
    internal const string FileName = "Sill.Display.exe";
    internal const string PackageUrl = "https://github.com/VirtualDrivers/Virtual-Display-Driver/releases/download/26.12.3/VirtualDisplayDriver-x64.Driver.Only.zip";
    internal const int PackageSize = 189381;
    internal const string PackageHash = "9238068C6288E05445381E7BFB111D71E1A554D44F5F9293D5156D181C83C066";
    internal const string Inf = "MttVDD.inf";
    internal const string InfHash = "2CB2BBF71A3174BC37E5E12BE245EB8B767B6B3AAC0AB2B36DA55CCC61F943B9";
    internal static readonly (string Name, int Size, string Hash)[] DriverFiles =
    [
        (Inf, 4132, InfHash),
        ("MttVDD.cat", 13289, "EE3501E3120210E16CF198B57CAC55B23F4AD41A58F597199D99C47D6A5F5AC8"),
        ("MttVDD.dll", 388440, "B0E39E6EA01171F1DCA7B047D09100400F40883CE6A4FE1B37EB80AC095D7828")
    ];

    internal static string DirectoryPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), ServiceName);
    internal static string ServicePath => Path.Combine(DirectoryPath, FileName);
    internal static bool Matches(byte[] bytes, string hash)
    {
        using var sha = SHA256.Create();
        return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "") == hash;
    }
}

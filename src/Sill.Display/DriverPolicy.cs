using System;
using System.IO;
using System.Xml;

namespace Sill.Display;

internal enum DriverState { Starting, Ready, Rejected }

internal static class DriverPolicy
{
    // MttVDD 26.12.3 loadSettings reads XML first, then the legacy option file.
    // With neither file it supplies one display. Never change another app's settings.
    internal static bool SingleMonitor(Func<string, Stream?> open)
    {
        using var xml = open("vdd_settings.xml");
        if (xml != null)
        {
            using var reader = XmlReader.Create(xml, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 1048576
            });
            // The driver uses the last element's local name when it sees text.
            string element = "";
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element) element = reader.LocalName;
                else if (reader.NodeType == XmlNodeType.Text && element == "count" && reader.Value.Trim() != "1")
                    return false;
            }
            return true;
        }
        using var legacy = open("option.txt");
        if (legacy == null) return true;
        using var input = new StreamReader(legacy, System.Text.Encoding.ASCII, false);
        return input.ReadLine()?.Trim() == "1";
    }

    internal static DriverState Check(uint status, Func<string?> readInf, Func<string, bool> verify)
    {
        const uint started = 0x08, hasProblem = 0x400;
        if ((status & started) == 0 || (status & hasProblem) != 0) return DriverState.Starting;
        return readInf() is string name && verify(name) ? DriverState.Ready : DriverState.Rejected;
    }
}

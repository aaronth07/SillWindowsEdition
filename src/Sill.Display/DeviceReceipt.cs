using System;
using System.IO;

namespace Sill.Display;

internal sealed class DeviceReceipt(string directory)
{
    private const string Instance = @"SWD\SillDisplay\Monitor";
    private readonly string record = Path.Combine(directory, "Monitor.id");
    private readonly string pending = Path.Combine(directory, "Monitor.id.pending");
    private readonly string writing = Path.Combine(directory, "Monitor.id.writing");

    private void Commit(string path, string id)
    {
        // A crash while writing must leave the previous reservation intact.
        // Only renamed, complete files are evidence of device ownership.
        var data = System.Text.Encoding.UTF8.GetBytes(id);
        using (var output = new FileStream(writing, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            output.Write(data, 0, data.Length);
            output.Flush(true);
        }
        File.Move(writing, path);
    }

    // Reserve only an unused instance. A process exit can interrupt enumeration
    // before the callback supplies the final ID for this software device.
    internal bool Prepare(Func<string, bool> unused)
    {
        if (!TryRead(out var id)) return false;
        if (id != null) return true;
        if (!unused(Instance)) return false;
        Commit(pending, Instance);
        return true;
    }

    internal bool Remember(string id)
    {
        if (!Expected(id) || !TryRead(out var previous) || previous == null) return false;
        if (File.Exists(record)) return string.Equals(previous, id, StringComparison.OrdinalIgnoreCase);
        if (string.Equals(id, Instance, StringComparison.OrdinalIgnoreCase)) File.Move(pending, record);
        else
        {
            Commit(record, id);
            File.Delete(pending);
        }
        return true;
    }

    internal bool TryRead(out string? id)
    {
        id = null;
        if (File.Exists(record))
        {
            id = File.ReadAllText(record);
            return Expected(id) && (!File.Exists(pending) || File.ReadAllText(pending) == Instance);
        }
        if (!File.Exists(pending)) return true;
        id = File.ReadAllText(pending);
        return id == Instance;
    }

    internal void Forget()
    {
        File.Delete(record);
        File.Delete(pending);
        File.Delete(writing);
    }

    private static bool Expected(string name) => name.Length <= 200 && name.IndexOf('\0') < 0 &&
        name.StartsWith(Instance, StringComparison.OrdinalIgnoreCase) && name.IndexOf('\\', Instance.Length) < 0;
}

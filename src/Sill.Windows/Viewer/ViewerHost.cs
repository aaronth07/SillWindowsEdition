using Sill.Windows.Networking;

namespace Sill.Windows.Viewer;

internal sealed record KnownHost(string Address, int Port, string? Name);
internal sealed record ViewerHost(string Address, int Port, string Name, bool IsSaved)
{
    internal static ViewerHost[] Merge(IEnumerable<KnownHost> saved, IEnumerable<NearbyHost> nearby, string? localInstance = null)
    {
        var candidates = nearby.Where(host => localInstance is null ||
            !string.Equals(host.Instance, localInstance, StringComparison.OrdinalIgnoreCase)).ToArray();
        var neighbors = candidates.ToLookup(host => (host.Address.ToUpperInvariant(), host.Port));
        var rows = new Dictionary<(string, int), ViewerHost>();
        foreach (var host in saved)
        {
            var key = (host.Address.ToUpperInvariant(), host.Port);
            string name = PairingManager.CleanLabel(host.Name, neighbors[key].FirstOrDefault()?.Name ?? host.Address);
            rows.TryAdd(key, new(host.Address, host.Port, name, true));
        }
        foreach (var group in candidates.GroupBy(host => host.Instance ?? (host.Address + "|" + host.Port), StringComparer.OrdinalIgnoreCase))
        {
            if (group.Any(host => rows.TryGetValue((host.Address.ToUpperInvariant(), host.Port), out var row) && row.IsSaved))
                continue;
            var host = group.OrderBy(candidate => candidate.Address.Contains(':')).First();
            rows.TryAdd((host.Address.ToUpperInvariant(), host.Port), new(host.Address, host.Port, host.Name, false));
        }
        return rows.Values.OrderByDescending(host => host.IsSaved)
            .ThenBy(host => host.Name, StringComparer.CurrentCultureIgnoreCase).Take(128).ToArray();
    }
}

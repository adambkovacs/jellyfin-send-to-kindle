using System.Net;

namespace Jellyfin.Plugin.SendToKindle.BooksUpload;

public sealed class BooksUploadIngress
{
    private readonly IPNetwork[] _networks;

    internal BooksUploadIngress(string? networks)
    {
        var parsed = new List<IPNetwork>();
        foreach (var entry in (networks ?? string.Empty).Split(',', StringSplitOptions.TrimEntries))
        {
            if (!IPNetwork.TryParse(entry, out var network) || network.PrefixLength == 0)
            {
                _networks = [];
                return;
            }

            parsed.Add(network);
        }

        _networks = parsed.ToArray();
    }

    internal bool Allows(IPAddress? address)
    {
        if (address is null) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return _networks.Any(network => network.Contains(address));
    }
}

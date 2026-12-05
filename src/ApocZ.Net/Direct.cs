using System.Net;
using System.Net.Sockets;

namespace ApocZ.Net;

/// <summary>
/// Sessions at known addresses, beyond the local network: a friend's port-forwarded host, a VPN address, a dedicated
/// server later. Each discovery round also asks every address here (no port: every game port, 31416–31431), and the
/// sessions found there appear in the game's Multiplayer list next to the LAN ones, joined the same way.
///
/// An address is "host" or "host:port", where host is an IPv4 address or a name.
/// </summary>
public static class Direct
{
    static readonly object Lock = new();
    static List<string> _addresses = [];
    static readonly Dictionary<string, (IPAddress[] Addresses, long At)> Resolved = [];

    public static IReadOnlyList<string> Addresses { get { lock (Lock) return [.. _addresses]; } }

    public static void Set(IEnumerable<string> addresses)
    {
        var valid = addresses.Select(a => a.Trim()).Where(a => TryParse(a, out _, out _)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        lock (Lock) _addresses = valid;
    }

    /// <summary>Adds an address (if it parses); false if it doesn't.</summary>
    public static bool Add(string address)
    {
        address = address.Trim();
        if (!TryParse(address, out _, out _)) return false;
        lock (Lock)
            if (!_addresses.Contains(address, StringComparer.OrdinalIgnoreCase)) _addresses.Add(address);
        return true;
    }

    public static void Remove(string address)
    {
        lock (Lock) _addresses.RemoveAll(a => string.Equals(a, address.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Asks every known address now (when this machine is looking for sessions).</summary>
    public static void QueryNow() => Lan.NetNode.Existing?.QueryDirect();

    public static bool TryParse(string address, out string host, out int port)
    {
        host = address;
        port = 0;
        if (string.IsNullOrWhiteSpace(address) || address.Contains(' ')) return false;
        int colon = address.LastIndexOf(':');
        if (colon > 0 && address.IndexOf(':') == colon)
        {
            if (!int.TryParse(address[(colon + 1)..], out port) || port < 1 || port > 65535) return false;
            host = address[..colon];
        }
        else if (colon >= 0) return false;   // IPv6 isn't supported yet
        return host.Length > 0 && (IPAddress.TryParse(host, out var ip) ? ip.AddressFamily == AddressFamily.InterNetwork : Uri.CheckHostName(host) == UriHostNameType.Dns);
    }

    /// <summary>Where to send queries (discovery thread): each address's IPv4 addresses, on its port or on every game
    /// port. Names are looked up at most once a minute.</summary>
    internal static List<IPEndPoint> Targets()
    {
        var targets = new List<IPEndPoint>();
        foreach (var address in Addresses)
        {
            if (!TryParse(address, out var host, out int port)) continue;
            IPAddress[] ips;
            if (IPAddress.TryParse(host, out var ip)) ips = [ip];
            else
            {
                long now = Environment.TickCount64;
                lock (Lock)
                    if (Resolved.TryGetValue(host, out var cached) && now - cached.At < 60_000) ips = cached.Addresses;
                    else ips = [];
                if (ips.Length == 0)
                {
                    try { ips = Dns.GetHostAddresses(host).Where(a => a.AddressFamily == AddressFamily.InterNetwork).ToArray(); }
                    catch (Exception) { ips = []; }
                    lock (Lock) Resolved[host] = (ips, now);
                }
            }
            foreach (var a in ips)
                if (port > 0) targets.Add(new IPEndPoint(a, port));
                else for (int p = Lan.NetNode.FirstPort; p <= Lan.NetNode.LastPort; p++) targets.Add(new IPEndPoint(a, p));
        }
        return targets;
    }
}

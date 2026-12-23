using System.Net;
using Microsoft.AspNetCore.HttpOverrides;
using IPNetwork = System.Net.IPNetwork;

namespace AccessReview.Web;

/// <summary>
/// Behind a proxy that ends TLS, every request arrives as plain HTTP from the proxy's address, so HSTS is never
/// sent and the sign-in rate limit puts every user in one bucket (#12). X-Forwarded-For and X-Forwarded-Proto
/// fix both, but anyone can send them, so they're read only from the proxies listed in App:TrustedProxies.
/// </summary>
internal static class ProxyHeaders
{
    public const string Setting = "App:TrustedProxies";

    public static bool IsValid(IEnumerable<string>? entries) => TryParse(entries, out _, out _);

    public static bool TryParse(IEnumerable<string>? entries, out List<IPAddress> addresses, out List<IPNetwork> networks)
    {
        addresses = [];
        networks = [];
        foreach (var raw in entries ?? [])
        {
            var entry = raw?.Trim() ?? "";
            if (entry.Contains('/', StringComparison.Ordinal))
            {
                // A /0 network would trust every client, which is the hole this setting exists to close.
                // TryParse drops host bits, so 10.0.0.5/24 would quietly become 10.0.0.0/24: refuse it, as it
                // probably meant one proxy, not a whole network.
                if (!IPNetwork.TryParse(entry, out var network)
                    || network.PrefixLength == 0
                    || !network.BaseAddress.Equals(IPAddress.Parse(entry[..entry.IndexOf('/', StringComparison.Ordinal)])))
                {
                    return false;
                }
                networks.Add(network);
            }
            else if (IPAddress.TryParse(entry, out var address) && IsWrittenInFull(entry, address))
            {
                addresses.Add(address);
            }
            else
            {
                return false;
            }
        }
        return true;
    }

    // IPAddress.TryParse reads "10" as 0.0.0.10 and "10.1" as 10.0.0.1. Neither is what someone typing a
    // proxy address meant, so an IPv4 address needs all four parts.
    private static bool IsWrittenInFull(string entry, IPAddress address) =>
        address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
            ? entry.Contains(':', StringComparison.Ordinal)
            : entry.Split('.').Length == 4;

    public static void UseTrustedProxyHeaders(this WebApplication app, IEnumerable<string>? entries)
    {
        // A bad entry is reported by the App settings check, which stops startup before any request is served.
        // With both lists empty the middleware trusts every sender, so it's left out entirely.
        if (!TryParse(entries, out var addresses, out var networks) || (addresses.Count == 0 && networks.Count == 0))
        {
            return;
        }

        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
            // No limit, so a chain of listed proxies works. Each step back is taken only while the address it
            // came from is listed, so entries a client wrote itself are never used.
            ForwardLimit = null,
        };
        // The defaults trust loopback, which a container sidecar or anything else on the host could use.
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();
        foreach (var address in addresses)
        {
            options.KnownProxies.Add(address);
        }
        foreach (var network in networks)
        {
            options.KnownIPNetworks.Add(network);
        }
        app.UseForwardedHeaders(options);
    }
}

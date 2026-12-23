using System.Net;
using System.Net.Sockets;
using System.Security.Claims;

namespace IncrelutionAutomationEditor.Api.Utils;

/// <summary>
/// Partition keys for rate limiting, so one client can't use up another client's allowance.
/// </summary>
public static class RateLimitKeys
{
    public static string ForUserOrClient(HttpContext context)
    {
        var userId = context.User.Identity?.IsAuthenticated == true
            ? context.User.FindFirstValue(ClaimTypes.NameIdentifier)
            : null;
        return userId != null ? $"user:{userId}" : ForClient(context);
    }

    public static string ForClient(HttpContext context) => $"ip:{Normalize(context.Connection.RemoteIpAddress)}";

    /// <summary>
    /// IPv6 clients usually control a whole /64, so they are grouped by that prefix.
    /// </summary>
    public static string Normalize(IPAddress? address)
    {
        if (address == null)
            return "unknown";

        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
            return address.ToString();

        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return $"{new IPAddress(bytes)}/64";
    }
}

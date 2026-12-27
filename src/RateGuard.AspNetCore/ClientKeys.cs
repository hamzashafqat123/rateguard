using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;

namespace RateGuard.AspNetCore;

public static class ClientKeys
{
    /// <summary>
    /// The signed-in user, or the network address for anonymous callers. Headers are not trusted here: a caller who can
    /// pick the key can pick a fresh bucket. Behind a proxy, configure ASP.NET Core's forwarded headers first.
    /// </summary>
    public static string UserOrAddress(HttpContext context)
    {
        if (context.User.Identity?.IsAuthenticated == true
            && (context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? context.User.Identity.Name) is { } user)
        {
            return $"user:{user}";
        }

        return $"address:{Network(context.Connection.RemoteIpAddress)}";
    }

    /// <summary>One IPv6 customer usually controls a whole /64, so the lower half of the address is dropped.</summary>
    internal static string Network(IPAddress? address)
    {
        if (address is null)
        {
            return "unknown";
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return address.ToString();
        }

        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return $"{new IPAddress(bytes)}/64";
    }
}

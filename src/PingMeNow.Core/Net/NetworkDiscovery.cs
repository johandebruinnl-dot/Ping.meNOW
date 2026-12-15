using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace PingMeNow.Core.Net;

public sealed record DiscoveredDevice(IPAddress Address, double RttMs, string? Mac);

/// <summary>Finds devices by pinging every address of a subnet or range.</summary>
public static partial class NetworkDiscovery
{
    /// <summary>The IPv4 subnets this computer is directly connected to, as CIDR text.</summary>
    public static List<(string Name, string Cidr)> LocalSubnets()
    {
        var result = new List<(string, string)>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ua.Address)) continue;
                    var b = ua.Address.GetAddressBytes();
                    if (b[0] == 169 && b[1] == 254) continue; // link-local autoconfiguration
                    int prefix = Math.Clamp(ua.PrefixLength, 20, 32); // keep the sweep to a sensible size
                    uint address = (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
                    uint network = prefix == 0 ? 0 : address & (uint.MaxValue << (32 - prefix));
                    string cidr = $"{network >> 24}.{(network >> 16) & 255}.{(network >> 8) & 255}.{network & 255}/{prefix}";
                    if (!result.Any(r => r.Item2 == cidr)) result.Add((nic.Name, cidr));
                }
            }
        }
        catch (NetworkInformationException)
        {
        }
        return result;
    }

    /// <summary>
    /// True when an address is on a network this computer is directly connected to. Only there can a
    /// device's hardware address be asked for; a device behind a router answers with the router's.
    /// </summary>
    public static bool IsOnLocalSubnet(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        try
        {
            var a = address.GetAddressBytes();
            uint value = (uint)(a[0] << 24 | a[1] << 16 | a[2] << 8 | a[3]);
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.PrefixLength is <= 0 or > 32) continue;
                    var b = ua.Address.GetAddressBytes();
                    uint own = (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
                    uint mask = uint.MaxValue << (32 - ua.PrefixLength);
                    if ((value & mask) == (own & mask)) return true;
                }
            }
        }
        catch (NetworkInformationException)
        {
        }
        return false;
    }

    /// <summary>Local IPv4 addresses that can be chosen as the source of the probes.</summary>
    public static List<(string Name, IPAddress Address)> LocalAddresses()
    {
        var result = new List<(string, IPAddress)>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork) result.Add((nic.Name, ua.Address));
            }
        }
        catch (NetworkInformationException)
        {
        }
        return result;
    }

    /// <summary>
    /// Pings every address (two attempts each, a limited number at a time) and reports the ones that answer.
    /// The hardware address is not looked up here; use <see cref="GetMac"/> for a device once it is listed.
    /// Addresses on the never-ping list are passed over without anything being sent to them; the
    /// result is how many were.
    /// </summary>
    public static async Task<int> ScanAsync(IReadOnlyList<IPAddress> addresses, IProber prober, int timeoutMs,
        Action<DiscoveredDevice> onFound, Action<int>? onProgress, CancellationToken ct)
    {
        using var gate = new SemaphoreSlim(48);
        int done = 0, skipped = 0;
        var tasks = new List<Task>(addresses.Count);
        foreach (var address in addresses)
        {
            if (ExclusionList.Current.Contains(address))
            {
                skipped++;
                onProgress?.Invoke(Interlocked.Increment(ref done));
                continue;
            }
            await gate.WaitAsync(ct).ConfigureAwait(false);
            tasks.Add(Task.Run(async () =>
            {
                try
                {
                    for (int attempt = 0; attempt < 2 && !ct.IsCancellationRequested; attempt++)
                    {
                        var r = await prober.SendAsync(address, 64, timeoutMs, 32, false, null).ConfigureAwait(false);
                        if (r.Status != ProbeStatus.Reply) continue;
                        onFound(new DiscoveredDevice(address, r.RttMs, null));
                        break;
                    }
                }
                finally
                {
                    gate.Release();
                    onProgress?.Invoke(Interlocked.Increment(ref done));
                }
            }, ct));
        }
        try { await Task.WhenAll(tasks).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        return skipped;
    }

    /// <summary>Hardware address of a device on the local segment (from the ARP table), or null.</summary>
    public static string? GetMac(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return null;
        if (ExclusionList.Current.Contains(address)) return null; // the request would go to the device itself
        try
        {
            Span<byte> mac = stackalloc byte[8];
            uint length = (uint)mac.Length;
            uint destination = BitConverter.ToUInt32(address.GetAddressBytes());
            if (SendARP(destination, 0, ref MemoryMarshal.GetReference(mac), ref length) != 0 || length < 6) return null;
            if (mac[..6].IndexOfAnyExcept((byte)0) < 0) return null;
            return string.Join(":", mac[..6].ToArray().Select(b => b.ToString("X2")));
        }
        catch (Exception)
        {
            return null;
        }
    }

    [LibraryImport("iphlpapi.dll")]
    private static partial uint SendARP(uint destinationIp, uint sourceIp, ref byte macAddress, ref uint macAddressLength);
}

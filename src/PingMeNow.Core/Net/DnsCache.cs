using System.Collections.Concurrent;
using System.Net;

namespace PingMeNow.Core.Net;

/// <summary>Background reverse-DNS lookups with a process-wide cache. Never blocks the caller.</summary>
public sealed class DnsCache
{
    public static DnsCache Shared { get; } = new();

    private readonly ConcurrentDictionary<IPAddress, Entry> _entries = new();
    private readonly SemaphoreSlim _gate = new(8);

    private sealed class Entry
    {
        public string? Name;
        public bool Done;
        public long ExpiresTicks;
    }

    /// <summary>Raised (on a pool thread) when a lookup finishes with a name.</summary>
    public event Action? NameResolved;

    /// <summary>Returns the cached name, or null while unknown. Starts a lookup on first use.</summary>
    public string? Lookup(IPAddress address)
    {
        // Looking up the name of an address can make Windows ask the device itself (NetBIOS, mDNS),
        // so nothing is looked up for an address on the never-ping list.
        if (ExclusionList.Current.Contains(address)) return Peek(address);
        long now = Environment.TickCount64;
        if (_entries.TryGetValue(address, out var entry))
        {
            if (!entry.Done || now < entry.ExpiresTicks) return entry.Name;
            entry.Done = false; // expired: refresh in the background, keep serving the old name meanwhile
            _ = ResolveAsync(address, entry);
            return entry.Name;
        }
        entry = new Entry();
        if (_entries.TryAdd(address, entry)) _ = ResolveAsync(address, entry);
        return null;
    }

    public string? Peek(IPAddress address) => _entries.TryGetValue(address, out var e) ? e.Name : null;

    /// <summary>Puts a known name in the cache (used by demo mode, which must not touch the network).</summary>
    public void Seed(IPAddress address, string name) =>
        _entries[address] = new Entry { Name = name, Done = true, ExpiresTicks = long.MaxValue };

    private async Task ResolveAsync(IPAddress address, Entry entry)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        string? name = null;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var host = await Dns.GetHostEntryAsync(address.ToString(), cts.Token).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(host.HostName) && !IPAddress.TryParse(host.HostName, out _))
                name = host.HostName;
        }
        catch
        {
            // no PTR record, or the lookup timed out: remember the miss
        }
        finally
        {
            _gate.Release();
        }
        entry.Name = name ?? entry.Name;
        entry.ExpiresTicks = Environment.TickCount64 + (name is null ? 10 * 60_000 : 60 * 60_000);
        entry.Done = true;
        if (name is not null) NameResolved?.Invoke();
    }
}

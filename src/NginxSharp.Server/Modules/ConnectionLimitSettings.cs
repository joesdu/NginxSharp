using NginxSharp.Configuration;
using NginxSharp.Server.Pipeline;
using NginxSharp.Server.Variables;

namespace NginxSharp.Server.Modules;

internal sealed record ConnectionRule(ConnectionZone Zone, int Limit);

internal sealed class ConnectionZone(string name, ComplexValue key, long size)
{
    private sealed class Entry(string key, long cost)
    {
        public string Key { get; } = key;
        public long Cost { get; } = cost;
        public int Active { get; set; }
        public LinkedListNode<Entry> Node { get; set; } = null!;
    }

    private readonly Dictionary<string, Entry> _entries = [with(StringComparer.Ordinal)];
    private readonly LinkedList<Entry> _lru = new();
    private long _used;

    public string Name => name;

    public ComplexValue Key => key;

    public Lock Gate { get; } = new();

    public bool CanAcquire(string key, int limit)
    {
        if (key.Length == 0)
        {
            return true;
        }

        return !_entries.TryGetValue(key, out Entry? entry) ? HasCapacity(Cost(key)) : entry.Active < limit;
    }

    public void Acquire(string key)
    {
        if (key.Length == 0)
        {
            return;
        }

        if (_entries.TryGetValue(key, out Entry? existing))
        {
            existing.Active++;
            Touch(existing);
            return;
        }

        long cost = Cost(key);
        EvictUntil(cost);
        var entry = new Entry(key, cost) { Active = 1 };
        entry.Node = _lru.AddFirst(entry);
        _entries.Add(key, entry);
        _used += cost;
    }

    public void Release(string key)
    {
        if (key.Length == 0 || !_entries.TryGetValue(key, out Entry? entry))
        {
            return;
        }

        entry.Active = Math.Max(0, entry.Active - 1);
        Touch(entry);
    }

    private bool HasCapacity(long cost)
    {
        if (cost > size)
        {
            return false;
        }

        long available = _used;
        for (LinkedListNode<Entry>? node = _lru.Last; node is not null; node = node.Previous)
        {
            if (node.Value.Active == 0)
            {
                available -= node.Value.Cost;
            }

            if (available + cost <= size)
            {
                return true;
            }
        }

        return available + cost <= size;
    }

    private void EvictUntil(long cost)
    {
        while (_used + cost > size)
        {
            LinkedListNode<Entry>? node = _lru.Last;
            while (node is not null && node.Value.Active != 0)
            {
                node = node.Previous;
            }

            if (node is null)
            {
                break;
            }

            _ = _entries.Remove(node.Value.Key);
            _lru.Remove(node);
            _used -= node.Value.Cost;
        }
    }

    private void Touch(Entry entry)
    {
        _lru.Remove(entry.Node);
        entry.Node = _lru.AddFirst(entry);
    }

    private static long Cost(string value) => 128L + 2L * value.Length;
}

internal sealed class ConnectionLimitSettings(ConnectionRule[] rules, int status, DiagnosticLevel level)
{
    private readonly ConnectionRule[] _lockOrder = [.. rules.OrderBy(r => r.Zone.Name, StringComparer.Ordinal)];

    public int Status => status;

    public bool TryAcquire(RequestContext ctx)
    {
        string[] keys = new string[rules.Length];
        for (int i = 0; i < rules.Length; i++)
        {
            string key = rules[i].Zone.Key.Evaluate(ctx);
            if (key.Length > ushort.MaxValue)
            {
                ctx.Config.ErrorLog.Log(DiagnosticLevel.Error, "limit_conn key is more than 65535 characters", ctx);
                key = "";
            }

            keys[i] = key;
        }

        int held = 0;
        try
        {
            for (; held < _lockOrder.Length; held++)
            {
                _lockOrder[held].Zone.Gate.Enter();
            }

            for (int i = 0; i < rules.Length; i++)
            {
                if (!rules[i].Zone.CanAcquire(keys[i], rules[i].Limit))
                {
                    ctx.LimitConnStatus = "REJECTED";
                    Log(ctx, rules[i].Zone, rejected: true);
                    return false;
                }
            }

            for (int i = 0; i < rules.Length; i++)
            {
                rules[i].Zone.Acquire(keys[i]);
            }

            ctx.LimitConnStatus = "PASSED";
            ctx.ConnectionLease = new ConnectionLease(rules.Select((rule, i) => (rule.Zone, Key: keys[i])).Where(x => x.Key.Length > 0).ToArray());
            return true;
        }
        finally
        {
            while (held > 0)
            {
                _lockOrder[--held].Zone.Gate.Exit();
            }
        }
    }

    private void Log(RequestContext ctx, ConnectionZone zone, bool rejected)
    {
        DiagnosticLevel severity = level == DiagnosticLevel.Info
            ? level
            : level switch
            {
                DiagnosticLevel.Error when rejected => DiagnosticLevel.Error,
                DiagnosticLevel.Error => DiagnosticLevel.Warn,
                DiagnosticLevel.Warn => DiagnosticLevel.Notice,
                _ => DiagnosticLevel.Info,
            };
        ctx.Config.ErrorLog.Log(severity, $"limiting connections by zone \"{zone.Name}\"", ctx);
    }
}

internal sealed class ConnectionLease((ConnectionZone Zone, string Key)[] entries) : IDisposable
{
    private int _released;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) != 0)
        {
            return;
        }

        foreach ((ConnectionZone zone, string key) in entries)
        {
            lock (zone.Gate)
            {
                zone.Release(key);
            }
        }
    }
}

using NginxSharp.Configuration;
using NginxSharp.Server.Pipeline;
using NginxSharp.Server.Variables;

namespace NginxSharp.Server.Modules;

internal sealed record RateRule(RateZone Zone, int Burst, int Delay);

internal sealed class RateZone(string name, ComplexValue key, long size, int rate, int period)
{
    private sealed record Entry(string Key, long Time, long Debt);

    private readonly Dictionary<string, LinkedListNode<Entry>> _entries = [with(StringComparer.Ordinal)];
    private readonly LinkedList<Entry> _lru = new();
    private long _used;

    public string Name => name;
    public ComplexValue Key => key;
    public Lock Gate { get; } = new();

    // One request costs a full period; each elapsed millisecond drains 'rate' units.
    // Keeping the fraction avoids drift for rates such as 1r/m.
    public long Probe(string value, long now, RateRule rule, out long debt)
    {
        debt = 0;
        if (Cost(value) > size)
        {
            return -1;
        }

        if (_entries.TryGetValue(value, out LinkedListNode<Entry>? node))
        {
            Entry entry = node.Value;
            long elapsed = now - entry.Time;
            long total = entry.Debt + period;
            debt = elapsed > total / rate ? 0 : total - elapsed * rate;
        }

        if (debt > (long)rule.Burst * period)
        {
            return -1;
        }

        return Math.Max(0, debt - (long)rule.Delay * period + rate - 1) / rate;
    }

    // Budget an estimated fixed node overhead plus the retained UTF-16 key.
    private static long Cost(string value) => 128L + 2L * value.Length;

    public void Commit(string value, long now, long debt)
    {
        if (_entries.TryGetValue(value, out LinkedListNode<Entry>? node))
        {
            _lru.Remove(node);
            node.Value = new Entry(value, now, debt);
            _lru.AddFirst(node);
            return;
        }

        long cost = Cost(value);
        while (_used > size - cost && _lru.Last is { Value: var oldest })
        {
            _ = _entries.Remove(oldest.Key);
            _lru.RemoveLast();
            _used -= Cost(oldest.Key);
        }

        _entries.Add(value, _lru.AddFirst(new Entry(value, now, debt)));
        _used += cost;
    }
}

internal sealed class RateLimitSettings(RateRule[] rules, int status, bool dryRun, DiagnosticLevel level)
{
    private readonly RateZone[] _lockOrder = [.. rules.Select(r => r.Zone).OrderBy(z => z.Name, StringComparer.Ordinal)];

    public int Status => status;

    public async ValueTask<bool> AllowAsync(RequestContext ctx)
    {
        string[] keys = new string[rules.Length];
        for (int i = 0; i < rules.Length; i++)
        {
            string key = rules[i].Zone.Key.Evaluate(ctx);
            if (key.Length > ushort.MaxValue)
            {
                ctx.Config.ErrorLog.Log(DiagnosticLevel.Error, "limit_req key is more than 65535 characters", ctx);
                key = "";
            }

            keys[i] = key;
        }

        (RateZone? zone, long wait) = Reserve(keys);
        if (zone is null)
        {
            return true;
        }

        if (wait == 0)
        {
            ctx.LimitReqStatus = "PASSED";
            return true;
        }

        bool rejected = wait < 0;
        DiagnosticLevel severity = rejected || level == DiagnosticLevel.Info
            ? level
            : level switch
            {
                DiagnosticLevel.Error => DiagnosticLevel.Warn,
                DiagnosticLevel.Warn => DiagnosticLevel.Notice,
                _ => DiagnosticLevel.Info,
            };
        string action = rejected ? "limiting requests" : "delaying request";
        ctx.Config.ErrorLog.Log(severity, $"{action}{(dryRun ? ", dry run" : "")} by zone \"{zone.Name}\"", ctx);
        if (rejected)
        {
            ctx.LimitReqStatus = dryRun ? "REJECTED_DRY_RUN" : "REJECTED";
            return dryRun;
        }

        ctx.LimitReqStatus = dryRun ? "DELAYED_DRY_RUN" : "DELAYED";
        while (!dryRun && wait > 0)
        {
            int chunk = (int)Math.Min(wait, int.MaxValue);
            await Task.Delay(chunk, ctx.Http.RequestAborted);
            wait -= chunk;
        }

        return true;
    }

    // Lock in stable order across locations. A rejection must not debit any other zone.
    internal (RateZone? Zone, long Wait) Reserve(string[] keys, long? timestamp = null)
    {
        long[] debts = new long[rules.Length];
        int held = 0;
        try
        {
            for (; held < _lockOrder.Length; held++)
            {
                _lockOrder[held].Gate.Enter();
            }

            long now = timestamp ?? Environment.TickCount64;
            RateZone? limiting = null;
            long wait = 0;
            for (int i = 0; i < rules.Length; i++)
            {
                if (keys[i].Length == 0)
                {
                    continue;
                }

                RateZone zone = rules[i].Zone;
                long delay = zone.Probe(keys[i], now, rules[i], out debts[i]);
                if (delay < 0)
                {
                    return (zone, -1);
                }

                if (limiting is null || delay > wait)
                {
                    limiting = zone;
                    wait = delay;
                }
            }

            for (int i = 0; i < rules.Length; i++)
            {
                if (keys[i].Length != 0)
                {
                    rules[i].Zone.Commit(keys[i], now, debts[i]);
                }
            }

            return (limiting, wait);
        }
        finally
        {
            while (held > 0)
            {
                _lockOrder[--held].Gate.Exit();
            }
        }
    }
}

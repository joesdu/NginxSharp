using NginxSharp.Configuration;
using NginxSharp.Server.Pipeline;
using NginxSharp.Server.Variables;

namespace NginxSharp.Server.Modules;

internal sealed record ConnectionRule(ConnectionZone Zone, int Limit);

internal sealed class ConnectionZone(string name, ComplexValue key, long size)
{
    private sealed class State
    {
        public Lock Gate { get; } = new();
        public Dictionary<string, int> Active { get; } = [with(StringComparer.Ordinal)];
        public long Used { get; set; }
    }

    private State _state = new();
    private (string Key, long Size) Definition => (key.Raw, size);

    public string Name => name;
    public ComplexValue Key => key;
    public Lock Gate => _state.Gate;

    public void Inherit(ConnectionZone previous)
    {
        if (Definition == previous.Definition)
        {
            _state = previous._state;
        }
    }

    public bool CanAcquire(string value, int limit) => value.Length == 0 ||
        (_state.Active.TryGetValue(value, out int active) ? active < limit : _state.Used <= size - Cost(value));

    public void Acquire(string value)
    {
        if (value.Length == 0)
        {
            return;
        }

        if (!_state.Active.TryGetValue(value, out int active))
        {
            _state.Used += Cost(value);
        }

        _state.Active[value] = active + 1;
    }

    public void Release(string value)
    {
        if (!_state.Active.TryGetValue(value, out int active))
        {
            return;
        }

        if (active == 1)
        {
            _ = _state.Active.Remove(value);
            _state.Used -= Cost(value);
        }
        else
        {
            _state.Active[value] = active - 1;
        }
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

        if (keys.All(string.IsNullOrEmpty))
        {
            return true;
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

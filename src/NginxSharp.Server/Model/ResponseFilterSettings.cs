using NginxSharp.Server.Variables;

namespace NginxSharp.Server.Model;

public sealed record SubFilterRule(ComplexValue Search, ComplexValue Replacement);

public sealed record ResponseFilterSettings(
    SubFilterRule[] SubFilters,
    bool SubFilterOnce,
    HashSet<string> SubFilterTypes,
    bool SubFilterAllTypes,
    bool Ssi)
{
    public static ResponseFilterSettings Disabled { get; } = new([], true, ["text/html"], false, false);

    public bool HasBodyFilter => SubFilters.Length > 0 || Ssi;
}

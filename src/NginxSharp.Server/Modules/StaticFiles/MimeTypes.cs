using System.Collections.Frozen;
using NginxSharp.Configuration.Syntax;

namespace NginxSharp.Server.Modules.StaticFiles;

/// <summary>Extension to MIME type table built from a <c>types { ... }</c> block.</summary>
public sealed class MimeTypes
{
    private readonly FrozenDictionary<string, string> _byExtension;

    private MimeTypes(Dictionary<string, string> map) => _byExtension = map.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>nginx's built-in table used when no <c>types</c> block is configured.</summary>
    public static MimeTypes Default { get; } = new(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["html"] = "text/html",
        ["gif"] = "image/gif",
        ["jpg"] = "image/jpeg",
    });

    public int Count => _byExtension.Count;

    public static MimeTypes Parse(ConfigBlock block)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Directive d in block.Directives)
        {
            foreach (string ext in d.Args)
            {
                map[ext] = d.Name;
            }
        }

        return new MimeTypes(map);
    }

    public string? Get(string path)
    {
        ReadOnlySpan<char> name = Path.GetFileName(path.AsSpan());
        int dot = name.LastIndexOf('.');
        if (dot < 0 || dot == name.Length - 1)
        {
            return null;
        }

        return _byExtension.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(name[(dot + 1)..], out string? type) ? type : null;
    }
}

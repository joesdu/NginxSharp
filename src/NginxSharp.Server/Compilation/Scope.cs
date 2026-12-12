using NginxSharp.Configuration.Syntax;

namespace NginxSharp.Server.Compilation;

/// <summary>
/// A chain of configuration levels (http → server → location → nested location / if) implementing nginx's
/// inheritance rule: the nearest level that defines a directive wins, and array directives
/// (<c>add_header</c>, <c>proxy_set_header</c>, ...) are inherited only when the current level defines none.
/// </summary>
internal sealed class Scope(ConfigBlock block, Scope? parent)
{
    public ConfigBlock Block { get; } = block;

    public Scope? Parent { get; } = parent;

    public Scope Child(ConfigBlock child) => new(child, this);

    public Directive? Get(string name)
    {
        for (Scope? s = this; s is not null; s = s.Parent)
        {
            if (s.Block.Last(name) is { } d)
            {
                return d;
            }
        }

        return null;
    }

    /// <summary>All occurrences of any of <paramref name="names"/> at the nearest level that has at least one, in source order.</summary>
    public IReadOnlyList<Directive> GetAll(params string[] names)
    {
        for (Scope? s = this; s is not null; s = s.Parent)
        {
            var list = s.Block.Directives.Where(d => names.Contains(d.Name)).ToList();
            if (list.Count > 0)
            {
                return list;
            }
        }

        return [];
    }

    public bool Flag(string name, bool defaultValue) => Get(name) is { } d ? d.Args[0] == "on" : defaultValue;

    public string? String(string name) => Get(name)?.Args[0];
}

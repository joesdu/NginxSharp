namespace NginxSharp.Configuration.Syntax;

/// <summary>Position of a token or directive in a configuration file.</summary>
public readonly record struct SourceLocation(string File, int Line)
{
    public static SourceLocation None => new("", 0);

    public override string ToString() => $"{File}:{Line}";
}

/// <summary>A single nginx directive, either simple (<c>name args;</c>) or block (<c>name args { ... }</c>).</summary>
public sealed class Directive(string name, string[] args, bool[] quoted, ConfigBlock? block, SourceLocation location)
{
    public string Name { get; } = name;

    /// <summary>Arguments with quotes removed and escapes resolved.</summary>
    public IReadOnlyList<string> Args { get; } = args;

    /// <summary>Per-argument flag telling whether the argument was quoted in the source.</summary>
    public IReadOnlyList<bool> Quoted { get; } = quoted;

    public ConfigBlock? Block { get; } = block;

    public SourceLocation Location { get; } = location;

    public bool IsBlock => Block is not null;

    public string Arg(int index) => Args[index];

    public override string ToString() =>
        Args.Count == 0 ? Name : $"{Name} {string.Join(' ', Args)}";
}

/// <summary>An ordered list of directives (the main context, or the body of a block directive).</summary>
public sealed class ConfigBlock(IReadOnlyList<Directive> directives)
{
    public static ConfigBlock Empty { get; } = new([]);

    public IReadOnlyList<Directive> Directives { get; } = directives;

    public IEnumerable<Directive> All(string name) => Directives.Where(d => d.Name == name);

    public Directive? First(string name) => Directives.FirstOrDefault(d => d.Name == name);

    public Directive? Last(string name) => Directives.LastOrDefault(d => d.Name == name);
}

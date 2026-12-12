using NginxSharp.Configuration.Syntax;

namespace NginxSharp.Configuration;

/// <summary>Parses one external configuration representation into the canonical directive tree.</summary>
/// <remarks>
/// A format adapter should only translate its representation. Include expansion, source tracking,
/// validation and compilation remain owned by <see cref="ConfigLoader"/>.
/// </remarks>
public interface IConfigFormat
{
    /// <summary>Display name used when diagnosing format selection.</summary>
    string Name { get; }

    /// <summary>Returns whether this adapter owns the supplied configuration path.</summary>
    bool CanParse(string path);

    /// <summary>Parses content into the canonical configuration tree.</summary>
    ConfigBlock Parse(string content, string fileName);
}

/// <summary>The built-in nginx configuration format.</summary>
public sealed class NginxConfigFormat : IConfigFormat
{
    public static NginxConfigFormat Instance { get; } = new();

    private NginxConfigFormat()
    {
    }

    public string Name => "nginx";

    public bool CanParse(string path)
    {
        return Path.GetExtension(path).Equals(".conf", StringComparison.OrdinalIgnoreCase)
        || Path.GetFileName(path).Equals("mime.types", StringComparison.OrdinalIgnoreCase);
    }

    public ConfigBlock Parse(string content, string fileName) => new Syntax.Parser(new Syntax.Lexer(content, fileName), null).ParseDocument();
}

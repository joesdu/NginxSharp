using NginxSharp.Configuration.Syntax;

namespace NginxSharp.Configuration;

/// <summary>A fatal configuration error, rendered like nginx's <c>[emerg]</c> messages.</summary>
public sealed class ConfigException : Exception
{
    public ConfigException(string message, SourceLocation location)
        : base(location.Line > 0 ? $"{message} in {location}" : message)
    {
        Detail = message;
        Location = location;
    }

    public ConfigException(string message, Directive directive) : this(message, directive.Location)
    {
    }

    public ConfigException(string message) : this(message, SourceLocation.None)
    {
    }

    public ConfigException()
    {
        Detail = "";
    }

    public ConfigException(string message, Exception innerException) : base(message, innerException)
    {
        Detail = message;
    }

    public string Detail { get; }

    public SourceLocation Location { get; }

    public static ConfigException InvalidArgs(Directive d) => new($"invalid number of arguments in \"{d.Name}\" directive", d);

    public static ConfigException InvalidValue(Directive d, string value) => new($"invalid value \"{value}\" in \"{d.Name}\" directive", d);

    public static ConfigException Duplicate(Directive d) => new($"\"{d.Name}\" directive is duplicate", d);
}

public enum DiagnosticLevel
{
    Debug,
    Info,
    Notice,
    Warn,
    Error,
    Crit,
    Alert,
    Emerg,
}

/// <summary>A non-fatal message emitted while loading the configuration.</summary>
public sealed record ConfigDiagnostic(DiagnosticLevel Level, string Message, SourceLocation Location)
{
    public override string ToString() =>
        Location.Line > 0 ? $"[{Level.ToString().ToLowerInvariant()}] {Message} in {Location}" : $"[{Level.ToString().ToLowerInvariant()}] {Message}";
}

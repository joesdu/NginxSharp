using NginxSharp.Configuration;
using NginxSharp.Server.Compilation;
using NginxSharp.Server.Model;

namespace NginxSharp.Server.Hosting;

/// <summary>Startup options equivalent to nginx's <c>-p</c>, <c>-c</c>, <c>-g</c> and <c>-e</c>.</summary>
public sealed record StartupOptions(string Prefix, string ConfigFile, string? GlobalDirectives = null, string? ErrorLog = null)
{
    public string ConfigPath => Path.GetFullPath(ConfigFile, Prefix);
}

public static class ConfigBootstrap
{
    /// <summary>Parses, validates and compiles the configuration.</summary>
    /// <exception cref="ConfigException">The configuration is invalid.</exception>
    public static RuntimeConfig Load(StartupOptions options, bool openLogs)
    {
        ConfigDocument document = ConfigLoader.Load(options.ConfigPath, options.Prefix, options.GlobalDirectives);
        return ConfigCompiler.Compile(document, new CompileOptions(openLogs, options.ErrorLog));
    }

    /// <summary>Reads the PID file referenced by the configuration (used by <c>-s</c>).</summary>
    public static int ReadPid(string pidPath)
    {
        string text;
        try
        {
            text = File.ReadAllText(pidPath).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ConfigException($"open() \"{pidPath}\" failed ({(ex is FileNotFoundException or DirectoryNotFoundException ? "2: No such file or directory" : ex.Message)})");
        }

        return int.TryParse(text, out int pid) && pid > 0
            ? pid
            : throw new ConfigException($"invalid PID number \"{text}\" in \"{pidPath}\"");
    }
}

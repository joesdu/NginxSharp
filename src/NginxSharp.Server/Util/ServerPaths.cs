namespace NginxSharp.Server.Util;

/// <summary>Resolves relative paths the way nginx does: most paths against the prefix, include/ssl/auth files against the conf directory.</summary>
public sealed record ServerPaths(string Prefix, string ConfPrefix)
{
    public string Resolve(string path) => Path.GetFullPath(path, Prefix);

    public string ResolveConf(string path) => Path.GetFullPath(path, ConfPrefix);
}

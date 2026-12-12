using NginxSharp.Configuration.Schema;
using NginxSharp.Configuration.Syntax;

namespace NginxSharp.Configuration;

/// <summary>A configuration file that took part in loading, kept for <c>nginx -T</c>.</summary>
public sealed record ConfigSourceFile(string Path, string Content);

/// <summary>The parsed and validated configuration tree.</summary>
public sealed class ConfigDocument(string mainFile, string prefix, string confPrefix, ConfigBlock root, IReadOnlyList<ConfigSourceFile> files, IReadOnlyList<ConfigDiagnostic> diagnostics)
{
    public string MainFile { get; } = mainFile;

    /// <summary>Server prefix (<c>-p</c>), used for relative paths such as <c>root</c> and log files.</summary>
    public string Prefix { get; } = prefix;

    /// <summary>Directory of the main config file, used for relative <c>include</c> paths.</summary>
    public string ConfPrefix { get; } = confPrefix;

    public ConfigBlock Root { get; } = root;

    public IReadOnlyList<ConfigSourceFile> Files { get; } = files;

    public IReadOnlyList<ConfigDiagnostic> Diagnostics { get; } = diagnostics;
}

/// <summary>Reads a configuration file through a format adapter, expands includes and validates it against the directive registry.</summary>
public sealed class ConfigLoader
{
    private const int MaxIncludeDepth = 32;

    public static ConfigDocument Load(
        string mainFile,
        string prefix,
        string? globalDirectives = null,
        IEnumerable<IConfigFormat>? formats = null)
    {
        string fullMain = Path.GetFullPath(mainFile, prefix);
        string confPrefix = Path.GetDirectoryName(fullMain) ?? prefix;
        IConfigFormat[] formatList = formats?.ToArray() ?? [];
        var state = new LoadState(confPrefix, formatList);

        ConfigBlock root = state.ParseFile(fullMain, null, 0);
        if (!string.IsNullOrWhiteSpace(globalDirectives))
        {
            ConfigBlock extra = new Parser(new Lexer(globalDirectives, "command line"), null).ParseDocument();
            foreach (Directive d in extra.Directives)
            {
                if (root.Directives.Any(x => x.Name == d.Name) && DirectiveRegistry.TryGet(d.Name, DirectiveContext.Main, out DirectiveSpec? spec) && !spec.Repeatable)
                {
                    throw ConfigException.Duplicate(d);
                }
            }

            root = new ConfigBlock([.. root.Directives, .. extra.Directives]);
        }

        List<ConfigDiagnostic> diagnostics = [];
        ConfigValidator.Validate(root, diagnostics);
        return new ConfigDocument(fullMain, prefix, confPrefix, root, state.Files, diagnostics);
    }

    /// <summary>Parses configuration text without touching the file system (includes are rejected).</summary>
    public static ConfigBlock ParseText(string text, string fileName = "inline.conf") => new Parser(new Lexer(text, fileName), null).ParseDocument();

    private sealed class LoadState(string confPrefix, IReadOnlyList<IConfigFormat> formats)
    {
        private readonly HashSet<string> _stack = [with(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)];

        public List<ConfigSourceFile> Files { get; } = [];

        public ConfigBlock ParseFile(string path, Directive? origin, int depth)
        {
            string text;
            try
            {
                text = File.ReadAllText(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                string reason = ex is FileNotFoundException or DirectoryNotFoundException ? "2: No such file or directory" : ex.Message;
                string msg = $"open() \"{path}\" failed ({reason})";
                throw origin is null ? new ConfigException(msg) : new ConfigException(msg, origin);
            }

            if (depth > MaxIncludeDepth || !_stack.Add(path))
            {
                throw new ConfigException($"include recursion detected for \"{path}\"", origin?.Location ?? SourceLocation.None);
            }

            Files.Add(new ConfigSourceFile(path, text));
            try
            {
                IConfigFormat format = formats.FirstOrDefault(x => x.CanParse(path))
                    ?? (JsonConfigFormat.Instance.CanParse(path) ? JsonConfigFormat.Instance : NginxConfigFormat.Instance);
                return ExpandIncludes(format.Parse(text, path), depth);
            }
            finally
            {
                _ = _stack.Remove(path);
            }
        }

        private ConfigBlock ExpandIncludes(ConfigBlock block, int depth)
        {
            // Copy only the branches that actually contain an include.
            List<Directive>? expanded = null;
            IReadOnlyList<Directive> source = block.Directives;
            for (int i = 0; i < source.Count; i++)
            {
                Directive directive = source[i];
                if (directive.Name == "include" && !directive.IsBlock)
                {
                    expanded ??= [.. source.Take(i)];
                    expanded.AddRange(Include(directive, depth));
                    continue;
                }

                if (directive.Block is { } child)
                {
                    ConfigBlock updated = ExpandIncludes(child, depth);
                    if (!ReferenceEquals(updated, child))
                    {
                        expanded ??= [.. source.Take(i)];
                        directive = new Directive(directive.Name, [.. directive.Args], [.. directive.Quoted], updated, directive.Location);
                    }
                }

                expanded?.Add(directive);
            }

            return expanded is null ? block : new ConfigBlock(expanded);
        }

        private List<Directive> Include(Directive directive, int depth)
        {
            if (directive.Args.Count != 1)
            {
                throw ConfigException.InvalidArgs(directive);
            }

            List<Directive> result = [];
            foreach (string file in ExpandGlob(Path.GetFullPath(directive.Args[0], confPrefix)))
            {
                result.AddRange(ParseFile(file, directive, depth + 1).Directives);
            }

            return result;
        }

        private static IEnumerable<string> ExpandGlob(string pattern)
        {
            if (pattern.IndexOfAny(['*', '?', '[']) < 0)
            {
                return [pattern];
            }

            string root = Path.GetPathRoot(pattern) ?? "";
            string[] parts = pattern[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
            IEnumerable<string> current = [root];
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i];
                bool last = i == parts.Length - 1;
                current = [.. current.SelectMany(dir =>
                {
                    if (part.IndexOfAny(['*', '?']) < 0)
                    {
                        string next = Path.Combine(dir, part);
                        return last ? (File.Exists(next) ? [next] : []) : (Directory.Exists(next) ? [next] : []);
                    }

                    return !Directory.Exists(dir) ? [] : (IEnumerable<string>)(last ? Directory.GetFiles(dir, part) : Directory.GetDirectories(dir, part)); }).Order(StringComparer.Ordinal)];
            }
            return current;
        }
    }
}

using System.Text.RegularExpressions;
using NginxSharp.Server.Pipeline;

namespace NginxSharp.Server.Modules.Rewrite;

public enum RewriteAction
{
    /// <summary>All instructions ran; continue normally.</summary>
    Continue,

    /// <summary><c>break</c> or <c>rewrite ... break</c>: stop rewrite processing, stay in the current location.</summary>
    Break,

    /// <summary><c>rewrite ... last</c>: stop and search the location again.</summary>
    Last,

    /// <summary><c>return</c> or a redirecting rewrite: the response is decided.</summary>
    Respond,
}

/// <param name="Text">Body for <c>return code text</c>; <see langword="null"/> for a special response.</param>
public readonly record struct RewriteOutcome(RewriteAction Action, bool UriChanged, int Status = 0, string? Text = null, string? Location = null);

/// <summary>Executes a <see cref="RewriteProgram"/> against a request.</summary>
public static class RewriteEngine
{
    public static RewriteOutcome Run(RequestContext ctx, RewriteProgram program)
    {
        bool changed = false;
        RewriteOutcome outcome = Execute(ctx, program, ref changed);
        return outcome with { UriChanged = changed };
    }

    private static RewriteOutcome Execute(RequestContext ctx, RewriteProgram program, ref bool changed)
    {
        foreach (RewriteInstruction instruction in program.Instructions)
        {
            switch (instruction)
            {
                case SetRule set:
                    ctx.SetVariable(set.Name, set.Value.Evaluate(ctx));
                    break;

                case BreakRule:
                    return new RewriteOutcome(RewriteAction.Break, changed);

                case ReturnRule ret:
                    return Return(ctx, ret, changed);

                case IfRule rule:
                    if (!Test(ctx, rule.Condition))
                    {
                        break;
                    }

                    if (rule.Location is not null)
                    {
                        ctx.Location = rule.Location;
                    }

                    RewriteOutcome inner = Execute(ctx, rule.Body, ref changed);
                    if (inner.Action != RewriteAction.Continue)
                    {
                        return inner;
                    }

                    break;

                case RewriteRule rewrite:
                    Match match = rewrite.Regex.Match(ctx.Uri);
                    if (!match.Success)
                    {
                        break;
                    }

                    ctx.SetCaptures(rewrite.Regex, match);
                    RewriteOutcome? result = Apply(ctx, rewrite);
                    if (result is { } r)
                    {
                        return r;
                    }

                    changed = true;
                    if (rewrite.Flag == RewriteFlag.Last)
                    {
                        return new RewriteOutcome(RewriteAction.Last, true);
                    }

                    if (rewrite.Flag == RewriteFlag.Break)
                    {
                        return new RewriteOutcome(RewriteAction.Break, true);
                    }

                    break;
            }
        }

        return new RewriteOutcome(RewriteAction.Continue, changed);
    }

    /// <summary>Applies a matching rewrite. Returns a response outcome for redirects, otherwise updates the URI.</summary>
    private static RewriteOutcome? Apply(RequestContext ctx, RewriteRule rule)
    {
        string value = rule.Replacement.Evaluate(ctx);
        bool redirect = rule.IsAbsolute || rule.Flag is RewriteFlag.Redirect or RewriteFlag.Permanent;
        string uri;
        string? args;
        int q = value.IndexOf('?', StringComparison.Ordinal);
        if (q < 0)
        {
            uri = value;
            args = ctx.Args;
        }
        else
        {
            uri = value[..q];
            string newArgs = value[(q + 1)..];
            if (newArgs.EndsWith('?'))
            {
                args = newArgs[..^1];
            }
            else if (newArgs.Length == 0)
            {
                args = null;
            }
            else
            {
                args = string.IsNullOrEmpty(ctx.Args) ? newArgs : $"{newArgs}&{ctx.Args}";
            }
        }

        if (redirect)
        {
            int status = rule.Flag == RewriteFlag.Permanent ? 301 : 302;
            string location = rule.IsAbsolute ? uri : UriNormalizer.Escape(uri);
            if (!string.IsNullOrEmpty(args))
            {
                location += "?" + args;
            }

            return new RewriteOutcome(RewriteAction.Respond, true, status, null, location);
        }

        ctx.Uri = uri;
        ctx.Args = string.IsNullOrEmpty(args) ? null : args;
        return null;
    }

    private static RewriteOutcome Return(RequestContext ctx, ReturnRule ret, bool changed)
    {
        string? text = ret.Text?.Evaluate(ctx);
        if (ret.Status is 301 or 302 or 303 or 307 or 308)
        {
            return new RewriteOutcome(RewriteAction.Respond, changed, ret.Status, null, text);
        }

        return new RewriteOutcome(RewriteAction.Respond, changed, ret.Status, text);
    }

    public static bool Test(RequestContext ctx, IfCondition condition)
    {
        switch (condition)
        {
            case VariableTest v:
                string value = v.Value.Evaluate(ctx);
                return value.Length > 0 && value != "0";

            case CompareTest c:
                return string.Equals(c.Left.Evaluate(ctx), c.Right.Evaluate(ctx), StringComparison.Ordinal) != c.Negate;

            case RegexTest r:
                Match match = r.Regex.Match(r.Left.Evaluate(ctx));
                if (match.Success && !r.Negate)
                {
                    ctx.SetCaptures(r.Regex, match);
                }

                return match.Success != r.Negate;

            case FileTest f:
                string path = f.Path.Evaluate(ctx);
                bool result = f.Operator switch
                {
                    'f' => File.Exists(path),
                    'd' => Directory.Exists(path),
                    'e' => File.Exists(path) || Directory.Exists(path),
                    'x' => File.Exists(path) && IsExecutable(path),
                    _ => false,
                };
                return result != f.Negate;

            default:
                return false;
        }
    }

    private static bool IsExecutable(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return Path.GetExtension(path).ToLowerInvariant() is ".exe" or ".bat" or ".cmd" or ".com" or ".ps1";
        }

        return (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
    }
}

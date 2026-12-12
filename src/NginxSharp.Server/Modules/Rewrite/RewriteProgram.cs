using System.Text.RegularExpressions;
using NginxSharp.Configuration;
using NginxSharp.Configuration.Syntax;
using NginxSharp.Server.Model;
using NginxSharp.Server.Util;
using NginxSharp.Server.Variables;

namespace NginxSharp.Server.Modules.Rewrite;

public enum RewriteFlag
{
    None,
    Last,
    Break,
    Redirect,
    Permanent,
}

public sealed record RewriteRule(PcreRegex Regex, ComplexValue Replacement, RewriteFlag Flag, bool IsAbsolute);

public sealed record ReturnRule(int Status, ComplexValue? Text);

public sealed record SetRule(string Name, ComplexValue Value);

public sealed record BreakRule
{
    public static readonly BreakRule Instance = new();
}

public sealed record IfRule(IfCondition Condition, RewriteProgram Body, LocationConfig? Location);

/// <summary>One instruction of the rewrite module, executed in configuration order.</summary>
public union RewriteInstruction(RewriteRule, ReturnRule, SetRule, BreakRule, IfRule);

public sealed record VariableTest(ComplexValue Value);

public sealed record CompareTest(ComplexValue Left, ComplexValue Right, bool Negate);

public sealed record RegexTest(ComplexValue Left, PcreRegex Regex, bool Negate);

public sealed record FileTest(ComplexValue Path, char Operator, bool Negate);

/// <summary>A condition of the <c>if</c> directive.</summary>
public union IfCondition(VariableTest, CompareTest, RegexTest, FileTest);

/// <summary>The compiled rewrite directives of a server or location.</summary>
public sealed class RewriteProgram(RewriteInstruction[] instructions)
{
    public static readonly RewriteProgram Empty = new([]);

    public IReadOnlyList<RewriteInstruction> Instructions { get; } = instructions;

    public bool IsEmpty => Instructions.Count == 0;

    public static bool IsRewriteDirective(string name) => name is "rewrite" or "return" or "set" or "break" or "if" or "rewrite_log" or "uninitialized_variable_warn";

    /// <summary>Compiles the rewrite-module directives of <paramref name="block"/>.</summary>
    /// <param name="compileIf">Builds the anonymous location of an <c>if</c> block inside a location (null at server level).</param>
    public static RewriteProgram Compile(ConfigBlock block, VariableRegistry variables, Func<Directive, LocationConfig?>? compileIf)
    {
        List<RewriteInstruction> list = [];
        foreach (var d in block.Directives)
        {
            switch (d.Name)
            {
                case "rewrite":
                    list.Add(CompileRewrite(d, variables));
                    break;
                case "return":
                    list.Add(CompileReturn(d, variables));
                    break;
                case "set":
                    list.Add(new SetRule(MapDefinition.VariableName(d, d.Args[0]), ComplexValue.Parse(d.Args[1], variables)));
                    break;
                case "break":
                    list.Add(BreakRule.Instance);
                    break;
                case "if":
                    list.Add(new IfRule(CompileCondition(d, variables), Compile(d.Block!, variables, null), compileIf?.Invoke(d)));
                    break;
            }
        }

        return list.Count == 0 ? Empty : new RewriteProgram([.. list]);
    }

    private static RewriteRule CompileRewrite(Directive d, VariableRegistry variables)
    {
        var flag = RewriteFlag.None;
        if (d.Args.Count == 3)
        {
            flag = d.Args[2] switch
            {
                "last" => RewriteFlag.Last,
                "break" => RewriteFlag.Break,
                "redirect" => RewriteFlag.Redirect,
                "permanent" => RewriteFlag.Permanent,
                _ => throw new ConfigException($"invalid parameter \"{d.Args[2]}\"", d),
            };
        }

        var replacement = d.Args[1];
        var absolute = IsAbsoluteUrl(replacement);
        return new RewriteRule(NginxRegex.Create(d.Args[0], false, d), ComplexValue.Parse(replacement, variables), flag, absolute);
    }

    private static ReturnRule CompileReturn(Directive d, VariableRegistry variables)
    {
        if (d.Args.Count == 1 && !int.TryParse(d.Args[0], out _))
        {
            if (!IsAbsoluteUrl(d.Args[0]))
            {
                throw new ConfigException($"invalid return code \"{d.Args[0]}\"", d);
            }

            return new ReturnRule(302, ComplexValue.Parse(d.Args[0], variables));
        }

        var status = int.TryParse(d.Args[0], out var s) && s is >= 0 and <= 999 ? s : throw new ConfigException($"invalid return code \"{d.Args[0]}\"", d);
        return new ReturnRule(status, d.Args.Count == 2 ? ComplexValue.Parse(d.Args[1], variables) : null);
    }

    public static bool IsAbsoluteUrl(string value) =>
        value.StartsWith("http://", StringComparison.Ordinal) || value.StartsWith("https://", StringComparison.Ordinal) || value.StartsWith("$scheme", StringComparison.Ordinal);

    public static IfCondition CompileCondition(Directive d, VariableRegistry variables)
    {
        List<string> args = [.. d.Args];
        List<bool> quoted = [.. d.Quoted];
        if (args[0] == "(")
        {
            args.RemoveAt(0);
            quoted.RemoveAt(0);
        }
        else if (args[0].StartsWith('(') && !quoted[0])
        {
            args[0] = args[0][1..];
        }
        else
        {
            throw new ConfigException($"invalid condition \"{args[0]}\"", d);
        }

        if (args.Count > 0 && args[^1] == ")")
        {
            args.RemoveAt(args.Count - 1);
        }
        else if (args.Count > 0 && args[^1].EndsWith(')') && !quoted[^1])
        {
            args[^1] = args[^1][..^1];
        }
        else
        {
            throw new ConfigException($"invalid condition \"{d.Args[^1]}\"", d);
        }

        switch (args.Count)
        {
            case 1 when args[0].StartsWith('$'):
                return new VariableTest(ComplexValue.Parse(args[0], variables));
            case 2:
                {
                    var op = args[0];
                    var negate = op.StartsWith('!');
                    var o = negate ? op[1..] : op;
                    if (o is "-f" or "-d" or "-e" or "-x")
                    {
                        return new FileTest(ComplexValue.Parse(args[1], variables), o[1], negate);
                    }

                    break;
                }

            case 3:
                {
                    var left = ComplexValue.Parse(args[0], variables);
                    switch (args[1])
                    {
                        case "=":
                            return new CompareTest(left, ComplexValue.Parse(args[2], variables), false);
                        case "!=":
                            return new CompareTest(left, ComplexValue.Parse(args[2], variables), true);
                        case "~":
                            return new RegexTest(left, NginxRegex.Create(args[2], false, d), false);
                        case "~*":
                            return new RegexTest(left, NginxRegex.Create(args[2], true, d), false);
                        case "!~":
                            return new RegexTest(left, NginxRegex.Create(args[2], false, d), true);
                        case "!~*":
                            return new RegexTest(left, NginxRegex.Create(args[2], true, d), true);
                    }

                    break;
                }
        }

        throw new ConfigException($"invalid condition \"{string.Join(' ', d.Args)}\"", d);
    }
}

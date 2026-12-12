using System.Text;
using NginxSharp.Server.Pipeline;

namespace NginxSharp.Server.Variables;

public sealed record LiteralPart(string Text);

public sealed record VariablePart(string Name, VariableGetter Getter);

public union ValuePart(LiteralPart, VariablePart);

/// <summary>
/// A configuration string with embedded variables (<c>"$scheme://$host$request_uri"</c>),
/// split into literal and variable parts once at load time.
/// </summary>
public sealed class ComplexValue
{
    private readonly ValuePart[] _parts;

    private ComplexValue(string raw, ValuePart[] parts)
    {
        Raw = raw;
        _parts = parts;
        if (parts.Length == 0)
        {
            Constant = "";
        }
        else if (parts is [LiteralPart literal])
        {
            Constant = literal.Text;
        }
    }

    public string Raw { get; }

    /// <summary>The value when it contains no variables; otherwise <see langword="null"/>.</summary>
    public string? Constant { get; }

    public bool IsConstant => Constant is not null;

    public IEnumerable<string> VariableNames => _parts.Select(p => p switch
    {
        VariablePart v => v.Name,
        _ => null,
    }).OfType<string>();

    public static ComplexValue Literal(string text) => new(text, text.Length == 0 ? [] : [new LiteralPart(text)]);

    public static ComplexValue Parse(string text, VariableRegistry variables)
    {
        if (!text.Contains('$', StringComparison.Ordinal))
        {
            return Literal(text);
        }

        List<ValuePart> parts = [];
        var literal = new StringBuilder();
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c != '$' || i + 1 >= text.Length)
            {
                _ = literal.Append(c);
                i++;
                continue;
            }

            string? name = null;
            char next = text[i + 1];
            if (next == '{')
            {
                int end = text.IndexOf('}', i + 2);
                if (end > i + 2)
                {
                    name = text[(i + 2)..end];
                    i = end + 1;
                }
            }
            else if (next is >= '1' and <= '9')
            {
                name = next.ToString();
                i += 2;
            }
            else
            {
                int start = i + 1;
                int end = start;
                while (end < text.Length && (char.IsAsciiLetterOrDigit(text[end]) || text[end] == '_'))
                {
                    end++;
                }

                if (end > start)
                {
                    name = text[start..end];
                    i = end;
                }
            }

            if (name is null)
            {
                _ = literal.Append(c);
                i++;
                continue;
            }

            if (literal.Length > 0)
            {
                parts.Add(new LiteralPart(literal.ToString()));
                _ = literal.Clear();
            }

            parts.Add(new VariablePart(name, variables.Resolve(name)));
        }

        if (literal.Length > 0)
        {
            parts.Add(new LiteralPart(literal.ToString()));
        }

        return new ComplexValue(text, [.. parts]);
    }

    public string Evaluate(RequestContext ctx)
    {
        if (Constant is not null)
        {
            return Constant;
        }

        if (_parts is [VariablePart single])
        {
            return single.Getter(ctx) ?? "";
        }

        var sb = new StringBuilder();
        foreach (ValuePart part in _parts)
        {
            switch (part)
            {
                case LiteralPart l:
                    _ = sb.Append(l.Text);
                    break;
                case VariablePart v:
                    _ = sb.Append(v.Getter(ctx));
                    break;
            }
        }

        return sb.ToString();
    }

    /// <summary>Evaluates with a per-variable transform; <paramref name="escape"/> receives <see langword="null"/> for unset variables.</summary>
    public string Evaluate(RequestContext ctx, Func<string?, string> escape)
    {
        var sb = new StringBuilder();
        foreach (ValuePart part in _parts)
        {
            switch (part)
            {
                case LiteralPart l:
                    _ = sb.Append(l.Text);
                    break;
                case VariablePart v:
                    _ = sb.Append(escape(v.Getter(ctx)));
                    break;
            }
        }

        return sb.ToString();
    }

    public override string ToString() => Raw;
}

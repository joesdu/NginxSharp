using System.Text;

namespace NginxSharp.Configuration.Syntax;

internal enum TokenKind
{
    Word,
    Semicolon,
    OpenBrace,
    CloseBrace,
    Eof,
}

internal readonly record struct Token(TokenKind Kind, string Text, bool Quoted, int Line);

/// <summary>
/// Tokenizer that mirrors <c>ngx_conf_read_token</c>: words are separated by whitespace, <c>;</c> and <c>{</c>;
/// <c>${var}</c> keeps its braces; quoted strings support <c>\" \' \\ \t \r \n</c> escapes.
/// </summary>
internal sealed class Lexer(string text, string file)
{
    private int _pos;
    private int _line = 1;

    public string File => file;

    public Token Next()
    {
        while (true)
        {
            SkipWhitespace();
            if (_pos >= text.Length)
            {
                return new Token(TokenKind.Eof, "", false, _line);
            }

            var ch = text[_pos];
            switch (ch)
            {
                case '#':
                    while (_pos < text.Length && text[_pos] != '\n')
                    {
                        _pos++;
                    }

                    continue;
                case ';':
                    _pos++;
                    return new Token(TokenKind.Semicolon, ";", false, _line);
                case '{':
                    _pos++;
                    return new Token(TokenKind.OpenBrace, "{", false, _line);
                case '}':
                    _pos++;
                    return new Token(TokenKind.CloseBrace, "}", false, _line);
                case '"' or '\'':
                    return ReadQuoted(ch);
                default:
                    return ReadWord();
            }
        }
    }

    private void SkipWhitespace()
    {
        while (_pos < text.Length && text[_pos] is ' ' or '\t' or '\r' or '\n')
        {
            if (text[_pos] == '\n')
            {
                _line++;
            }

            _pos++;
        }
    }

    private Token ReadWord()
    {
        var line = _line;
        var sb = new StringBuilder();
        while (_pos < text.Length)
        {
            var c = text[_pos];
            if (c == '\\' && _pos + 1 < text.Length)
            {
                AppendEscape(sb, text[_pos + 1]);
                _pos += 2;
                continue;
            }

            if (c == '$' && _pos + 1 < text.Length && text[_pos + 1] == '{')
            {
                var end = text.IndexOf('}', _pos);
                var nl = text.IndexOf('\n', _pos);
                if (end < 0 || (nl >= 0 && nl < end))
                {
                    throw new ConfigException("unexpected end of variable name", new SourceLocation(file, _line));
                }

                sb.Append(text, _pos, end - _pos + 1);
                _pos = end + 1;
                continue;
            }

            if (c is ' ' or '\t' or '\r' or '\n' or ';' or '{')
            {
                break;
            }

            sb.Append(c);
            _pos++;
        }

        return new Token(TokenKind.Word, sb.ToString(), false, line);
    }

    private Token ReadQuoted(char quote)
    {
        var line = _line;
        var sb = new StringBuilder();
        _pos++;
        while (true)
        {
            if (_pos >= text.Length)
            {
                throw new ConfigException("unexpected end of file, expecting \";\" or \"}\"", new SourceLocation(file, _line));
            }

            var c = text[_pos];
            if (c == '\\' && _pos + 1 < text.Length)
            {
                AppendEscape(sb, text[_pos + 1]);
                _pos += 2;
                continue;
            }

            if (c == quote)
            {
                _pos++;
                break;
            }

            if (c == '\n')
            {
                _line++;
            }

            sb.Append(c);
            _pos++;
        }

        if (_pos < text.Length && text[_pos] is not (' ' or '\t' or '\r' or '\n' or ';' or '{' or '}' or ')'))
        {
            throw new ConfigException($"unexpected \"{text[_pos]}\"", new SourceLocation(file, _line));
        }

        return new Token(TokenKind.Word, sb.ToString(), true, line);
    }

    private static void AppendEscape(StringBuilder sb, char next)
    {
        switch (next)
        {
            case '"' or '\'' or '\\':
                sb.Append(next);
                break;
            case 't':
                sb.Append('\t');
                break;
            case 'r':
                sb.Append('\r');
                break;
            case 'n':
                sb.Append('\n');
                break;
            default:
                sb.Append('\\').Append(next);
                break;
        }
    }
}

namespace NginxSharp.Configuration.Syntax;

/// <summary>Builds the directive tree from tokens. <c>include</c> directives are expanded in place.</summary>
internal sealed class Parser(Lexer lexer, Func<Directive, IReadOnlyList<Directive>>? includeHandler)
{
    public ConfigBlock ParseDocument() => ParseBlock(topLevel: true);

    private ConfigBlock ParseBlock(bool topLevel)
    {
        List<Directive> directives = [];
        while (true)
        {
            Token token = lexer.Next();
            switch (token.Kind)
            {
                case TokenKind.Eof when topLevel:
                    return new ConfigBlock(directives);
                case TokenKind.Eof:
                    throw Error("unexpected end of file, expecting \"}\"", token.Line);
                case TokenKind.CloseBrace when topLevel:
                    throw Error("unexpected \"}\"", token.Line);
                case TokenKind.CloseBrace:
                    return new ConfigBlock(directives);
                case TokenKind.Semicolon:
                    throw Error("unexpected \";\"", token.Line);
                case TokenKind.OpenBrace:
                    throw Error("unexpected \"{\"", token.Line);
            }

            Directive directive = ParseDirective(token);
            if (directive.Name == "include" && !directive.IsBlock && includeHandler is not null)
            {
                directives.AddRange(includeHandler(directive));
            }
            else
            {
                directives.Add(directive);
            }
        }
    }

    private Directive ParseDirective(Token nameToken)
    {
        List<string> args = [];
        List<bool> quoted = [];
        while (true)
        {
            Token token = lexer.Next();
            switch (token.Kind)
            {
                case TokenKind.Word:
                    args.Add(token.Text);
                    quoted.Add(token.Quoted);
                    break;
                case TokenKind.Semicolon:
                    return Create(null);
                case TokenKind.OpenBrace:
                    return Create(ParseBlock(topLevel: false));
                case TokenKind.CloseBrace:
                    throw Error("unexpected \"}\"", token.Line);
                default:
                    throw Error("unexpected end of file, expecting \";\" or \"}\"", token.Line);
            }
        }

        Directive Create(ConfigBlock? block) =>
            new(nameToken.Text, [.. args], [.. quoted], block, new SourceLocation(lexer.File, nameToken.Line));
    }

    private ConfigException Error(string message, int line) => new(message, new SourceLocation(lexer.File, line));
}

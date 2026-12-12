using NginxSharp.Server.Model;

namespace NginxSharp.Server.Pipeline;

/// <summary>The phase finished without producing a response; processing continues with the next phase.</summary>
public sealed record Next
{
    public static readonly Next Instance = new();
}

/// <summary>The response has been fully produced.</summary>
public sealed record Handled
{
    public static readonly Handled Instance = new();
}

/// <summary>Finish the request with an nginx "special response" (error_page aware).</summary>
public sealed record Finish(int StatusCode);

/// <summary>Restart location lookup with a new URI (rewrite ... last, index, try_files fallback, error_page).</summary>
public sealed record InternalRedirect(string Uri, string? Args);

/// <summary>Jump to a named location (<c>@name</c>).</summary>
public sealed record NamedRedirect(LocationConfig Location);

/// <summary>Outcome of a request processing phase.</summary>
public union PhaseResult(Next, Handled, Finish, InternalRedirect, NamedRedirect);

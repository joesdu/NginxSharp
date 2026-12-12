using System.Text;
using Microsoft.AspNetCore.Http;
using NginxSharp.Configuration;
using NginxSharp.Server.Model;
using NginxSharp.Server.Pipeline;

namespace NginxSharp.Server.Modules.Access;

/// <summary>The access phase: <c>allow</c>/<c>deny</c>, <c>auth_basic</c>, <c>satisfy</c> and <c>limit_except</c>.</summary>
public static class AccessModule
{
    private enum Verdict
    {
        Declined,
        Ok,
        Forbidden,
        Unauthorized,
    }

    /// <returns>0 when access is granted, otherwise the status code (403 or 401).</returns>
    public static int Check(RequestContext ctx)
    {
        LocationConfig loc = ctx.Location;
        AccessRule[] rules = loc.AccessRules;
        AuthBasicSettings? auth = loc.AuthBasic;
        if (loc.LimitExcept is { } limit && !IsAllowedMethod(limit, ctx.Method))
        {
            rules = limit.Rules.Length > 0 ? limit.Rules : rules;
            auth = limit.Auth ?? auth;
        }

        if (rules.Length == 0 && auth is null)
        {
            return 0;
        }

        Verdict access = CheckRules(ctx, rules);
        if (!loc.SatisfyAny && access == Verdict.Forbidden)
        {
            return StatusCodes.Status403Forbidden;
        }

        if (loc.SatisfyAny && access == Verdict.Ok)
        {
            return 0;
        }

        Verdict basic = CheckBasic(ctx, auth);
        return (loc.SatisfyAny, access, basic) switch
        {
            (_, _, Verdict.Unauthorized) => Unauthorized(ctx, auth!),
            (_, _, Verdict.Forbidden) => StatusCodes.Status500InternalServerError,
            (true, Verdict.Forbidden, Verdict.Declined) => StatusCodes.Status403Forbidden,
            _ => 0,
        };
    }

    private static bool IsAllowedMethod(LimitExceptRule rule, string method) => rule.Methods.Contains(method) || (method == "HEAD" && rule.Methods.Contains("GET"));

    private static Verdict CheckRules(RequestContext ctx, AccessRule[] rules)
    {
        bool unix = ctx.Http.Connection.RemoteIpAddress is null;
        foreach (AccessRule rule in rules)
        {
            bool matches = rule.Unix ? unix : rule.Network is null || (!unix && rule.Network.Value.Contains(ctx.RemoteAddress));
            if (!matches)
            {
                continue;
            }

            if (rule.Allow)
            {
                return Verdict.Ok;
            }

            ctx.Config.ErrorLog.Log(DiagnosticLevel.Error, "access forbidden by rule", ctx);
            return Verdict.Forbidden;
        }

        return Verdict.Declined;
    }

    private static Verdict CheckBasic(RequestContext ctx, AuthBasicSettings? auth)
    {
        if (auth?.Realm is null || auth.UserFile is null)
        {
            return Verdict.Declined;
        }

        string realm = auth.Realm.Evaluate(ctx);
        if (realm == "off")
        {
            return Verdict.Declined;
        }

        string header = ctx.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            return Verdict.Unauthorized;
        }

        string decoded;
        try
        {
            decoded = Encoding.UTF8.GetString(Convert.FromBase64String(header[6..].Trim()));
        }
        catch (FormatException)
        {
            return Verdict.Unauthorized;
        }

        int colon = decoded.IndexOf(':', StringComparison.Ordinal);
        if (colon < 0)
        {
            return Verdict.Unauthorized;
        }

        string user = decoded[..colon];
        string password = decoded[(colon + 1)..];
        HtpasswdResult result = Htpasswd.Verify(auth.UserFile, user, password);
        switch (result)
        {
            case HtpasswdResult.Ok:
                ctx.RemoteUser = user;
                return Verdict.Ok;
            case HtpasswdResult.UserNotFound:
                ctx.Config.ErrorLog.Log(DiagnosticLevel.Error, $"user \"{user}\" was not found in \"{auth.UserFile}\"", ctx);
                break;
            case HtpasswdResult.PasswordMismatch:
                ctx.Config.ErrorLog.Log(DiagnosticLevel.Error, $"user \"{user}\": password mismatch", ctx);
                break;
            case HtpasswdResult.UnsupportedScheme:
                ctx.Config.ErrorLog.Log(DiagnosticLevel.Error, $"user \"{user}\": unsupported password scheme in \"{auth.UserFile}\"", ctx);
                break;
            case HtpasswdResult.FileError:
                ctx.Config.ErrorLog.Log(DiagnosticLevel.Error, $"open() \"{auth.UserFile}\" failed", ctx);
                return Verdict.Forbidden;
        }

        return Verdict.Unauthorized;
    }

    private static int Unauthorized(RequestContext ctx, AuthBasicSettings auth)
    {
        string realm = auth.Realm!.Evaluate(ctx).Replace("\"", "\\\"", StringComparison.Ordinal);
        ctx.Response.Headers.WWWAuthenticate = $"Basic realm=\"{realm}\"";
        return StatusCodes.Status401Unauthorized;
    }
}

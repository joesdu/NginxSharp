using NginxSharp.Configuration;
using NginxSharp.Configuration.Schema;

namespace NginxSharp.Tests.Configuration;

public class ParserTests
{
    [Fact]
    public void ParsesSimpleAndBlockDirectives()
    {
        var root = ConfigLoader.ParseText("""
            worker_processes 1;
            http {
                server { listen 80; server_name a.com b.com; }
            }
            """);

        Assert.Equal(["worker_processes", "http"], root.Directives.Select(d => d.Name));
        var server = root.First("http")!.Block!.First("server")!;
        Assert.Equal(["a.com", "b.com"], server.Block!.First("server_name")!.Args);
        Assert.Equal(3, server.Location.Line);
    }

    [Fact]
    public void HandlesQuotesEscapesCommentsAndVariables()
    {
        var root = ConfigLoader.ParseText("""
            # comment
            log_format main '$remote_addr "$request"' "a\"b" x\;y;  # trailing
            set ${foo}bar "${x}";
            return 200 "line1\nline2";
            """);

        var lf = root.First("log_format")!;
        Assert.Equal(["main", "$remote_addr \"$request\"", "a\"b", "x\\;y"], lf.Args);
        Assert.Equal([false, true, true, false], lf.Quoted);
        Assert.Equal(["${foo}bar", "${x}"], root.First("set")!.Args);
        Assert.Equal("line1\nline2", root.First("return")!.Args[1]);
    }

    [Fact]
    public void SplitsIfConditionTokensLikeNginx()
    {
        var root = ConfigLoader.ParseText("""if ($request_method = "POST") { return 405; }""");
        var d = root.First("if")!;
        Assert.Equal(["($request_method", "=", "POST", ")"], d.Args);
    }

    [Theory]
    [InlineData("http { server { }", "unexpected end of file, expecting \"}\"")]
    [InlineData("}", "unexpected \"}\"")]
    [InlineData("listen 80", "unexpected end of file, expecting \";\" or \"}\"")]
    [InlineData("a \"b\"c;", "unexpected \"c\"")]
    public void ReportsSyntaxErrors(string text, string message)
    {
        var ex = Assert.Throws<ConfigException>(() => ConfigLoader.ParseText(text, "test.conf"));
        Assert.Equal(message, ex.Detail);
        Assert.StartsWith(message + " in test.conf:", ex.Message);
    }

    [Fact]
    public void ExpandsIncludesWithGlobsRelativeToConfDirectory()
    {
        using var dir = new TempDir();
        dir.Write("conf/nginx.conf", "events {} http { include sites/*.conf; include mime.types; }");
        dir.Write("conf/mime.types", "types { text/html html; }");
        dir.Write("conf/sites/b.conf", "server { listen 81; }");
        dir.Write("conf/sites/a.conf", "server { listen 80; }");

        var doc = ConfigLoader.Load("conf/nginx.conf", dir.Path);

        var http = doc.Root.First("http")!.Block!;
        Assert.Equal(["server", "server", "types"], http.Directives.Select(d => d.Name));
        Assert.Equal("80", http.Directives[0].Block!.First("listen")!.Args[0]);
        Assert.Equal(4, doc.Files.Count);
        Assert.Contains("# configuration file", ConfigDumper.Dump(doc), StringComparison.Ordinal);
    }

    [Fact]
    public void MissingIncludeIsAnError()
    {
        using var dir = new TempDir();
        dir.Write("conf/nginx.conf", "include missing.conf;");
        var ex = Assert.Throws<ConfigException>(() => ConfigLoader.Load("conf/nginx.conf", dir.Path));
        Assert.Contains("missing.conf", ex.Message, StringComparison.Ordinal);
        Assert.Contains("No such file", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void GlobalDirectivesFromCommandLineAreAppended()
    {
        using var dir = new TempDir();
        dir.Write("conf/nginx.conf", "events {}");
        var doc = ConfigLoader.Load("conf/nginx.conf", dir.Path, "pid run/x.pid;");
        Assert.Equal("run/x.pid", doc.Root.First("pid")!.Args[0]);
    }

    [Theory]
    [InlineData("foo bar;", "unknown directive \"foo\"")]
    [InlineData("http { proxy_pass http://a; }", "\"proxy_pass\" directive is not allowed here")]
    [InlineData("http { server { listen; } }", "invalid number of arguments in \"listen\" directive")]
    [InlineData("http { gzip maybe; }", "invalid value \"maybe\" in \"gzip\" directive, it must be \"on\" or \"off\"")]
    [InlineData("pid a; pid b;", "\"pid\" directive is duplicate")]
    [InlineData("http { server { location / { location @x {} } } }", null)]
    public void ValidatesDirectives(string text, string? message)
    {
        var root = ConfigLoader.ParseText(text);
        if (message is null)
        {
            ConfigValidator.Validate(root, []);
            return;
        }

        var ex = Assert.Throws<ConfigException>(() => ConfigValidator.Validate(root, []));
        Assert.Equal(message, ex.Detail);
    }

    [Theory]
    [InlineData("limit_conn concurrent 2;")]
    [InlineData("auth_request /auth;")]
    [InlineData("proxy_cache_background_update on;")]
    public void RejectsUnsupportedPoliciesInsteadOfIgnoringThem(string policy)
    {
        var root = ConfigLoader.ParseText("http { " + policy + " }");
        var error = Assert.Throws<ConfigException>(() => ConfigValidator.Validate(root, []));
        Assert.Contains("cannot be safely ignored", error.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void UnsupportedDirectivesProduceWarnings()
    {
        var root = ConfigLoader.ParseText("http { limit_rate 1m; }");
        List<ConfigDiagnostic> diagnostics = [];
        ConfigValidator.Validate(root, diagnostics);
        var warning = Assert.Single(diagnostics);
        Assert.Equal(DiagnosticLevel.Warn, warning.Level);
    }

    [Fact]
    public void UpstreamServerAndHttpServerAreDistinguishedByContext()
    {
        var root = ConfigLoader.ParseText("http { upstream b { server 127.0.0.1:81 weight=2; } server { listen 80; } }");
        ConfigValidator.Validate(root, []);
    }
}

using NginxSharp.Configuration;
using NginxSharp.Configuration.Schema;
using NginxSharp.Configuration.Syntax;

namespace NginxSharp.Tests.Configuration;

[TestClass]
public sealed class ParserTests
{
    [TestMethod]
    public void ParsesSimpleAndBlockDirectives()
    {
        ConfigBlock root = ConfigLoader.ParseText("""
            worker_processes 1;
            http {
                server { listen 80; server_name a.com b.com; }
            }
            """);

        CollectionAssert.AreEqual(new[] { "worker_processes", "http" }, root.Directives.Select(d => d.Name).ToArray());
        Directive server = root.First("http")!.Block!.First("server")!;
        CollectionAssert.AreEqual(new[] { "a.com", "b.com" }, server.Block!.First("server_name")!.Args.ToArray());
        Assert.AreEqual(3, server.Location.Line);
    }

    [TestMethod]
    public void HandlesQuotesEscapesCommentsAndVariables()
    {
        ConfigBlock root = ConfigLoader.ParseText("""
            # comment
            log_format main '$remote_addr "$request"' "a\"b" x\;y;  # trailing
            set ${foo}bar "${x}";
            return 200 "line1\nline2";
            """);

        Directive lf = root.First("log_format")!;
        CollectionAssert.AreEqual(new[] { "main", "$remote_addr \"$request\"", "a\"b", "x\\;y" }, lf.Args.ToArray());
        CollectionAssert.AreEqual(new[] { false, true, true, false }, lf.Quoted.ToArray());
        CollectionAssert.AreEqual(new[] { "${foo}bar", "${x}" }, root.First("set")!.Args.ToArray());
        Assert.AreEqual("line1\nline2", root.First("return")!.Args[1]);
    }

    [TestMethod]
    public void SplitsIfConditionTokensLikeNginx()
    {
        ConfigBlock root = ConfigLoader.ParseText("""if ($request_method = "POST") { return 405; }""");
        Directive d = root.First("if")!;
        CollectionAssert.AreEqual(new[] { "($request_method", "=", "POST", ")" }, d.Args.ToArray());
    }

    [TestMethod]
    [DataRow("http { server { }", "unexpected end of file, expecting \"}\"")]
    [DataRow("}", "unexpected \"}\"")]
    [DataRow("listen 80", "unexpected end of file, expecting \";\" or \"}\"")]
    [DataRow("a \"b\"c;", "unexpected \"c\"")]
    public void ReportsSyntaxErrors(string text, string message)
    {
        ConfigException ex = Assert.ThrowsExactly<ConfigException>(() => ConfigLoader.ParseText(text, "test.conf"));
        Assert.AreEqual(message, ex.Detail);
        Assert.StartsWith(message + " in test.conf:", ex.Message);
    }

    [TestMethod]
    public void ExpandsIncludesWithGlobsRelativeToConfDirectory()
    {
        using var dir = new TempDir();
        _ = dir.Write("conf/nginx.conf", "events {} http { include sites/*.conf; include mime.types; }");
        _ = dir.Write("conf/mime.types", "types { text/html html; }");
        _ = dir.Write("conf/sites/b.conf", "server { listen 81; }");
        _ = dir.Write("conf/sites/a.conf", "server { listen 80; }");

        ConfigDocument doc = ConfigLoader.Load("conf/nginx.conf", dir.Path);

        ConfigBlock http = doc.Root.First("http")!.Block!;
        CollectionAssert.AreEqual(new[] { "server", "server", "types" }, http.Directives.Select(d => d.Name).ToArray());
        Assert.AreEqual("80", http.Directives[0].Block!.First("listen")!.Args[0]);
        Assert.AreEqual(4, doc.Files.Count);
        Assert.Contains("# configuration file", ConfigDumper.Dump(doc), StringComparison.Ordinal);
    }

    [TestMethod]
    public void MissingIncludeIsAnError()
    {
        using var dir = new TempDir();
        _ = dir.Write("conf/nginx.conf", "include missing.conf;");
        ConfigException ex = Assert.ThrowsExactly<ConfigException>(() => ConfigLoader.Load("conf/nginx.conf", dir.Path));
        Assert.Contains("missing.conf", ex.Message, StringComparison.Ordinal);
        Assert.Contains("No such file", ex.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public void GlobalDirectivesFromCommandLineAreAppended()
    {
        using var dir = new TempDir();
        _ = dir.Write("conf/nginx.conf", "events {}");
        ConfigDocument doc = ConfigLoader.Load("conf/nginx.conf", dir.Path, "pid run/x.pid;");
        Assert.AreEqual("run/x.pid", doc.Root.First("pid")!.Args[0]);
    }

    [TestMethod]
    [DataRow("foo bar;", "unknown directive \"foo\"")]
    [DataRow("http { server_tokens 'Apple\\r\\nOther'; }", "\"server_tokens\" must contain only printable ASCII characters")]
    [DataRow("http { proxy_pass http://a; }", "\"proxy_pass\" directive is not allowed here")]
    [DataRow("http { server { listen; } }", "invalid number of arguments in \"listen\" directive")]
    [DataRow("http { gzip maybe; }", "invalid value \"maybe\" in \"gzip\" directive, it must be \"on\" or \"off\"")]
    [DataRow("pid a; pid b;", "\"pid\" directive is duplicate")]
    [DataRow("http { server { location / { location @x {} } } }", null)]
    [DataRow("http { server { location / { grpc_pass grpc://127.0.0.1:9000; grpc_set_header x-test value; } } }", null)]
    [DataRow("http { grpc_pass grpc://127.0.0.1:9000; }", "\"grpc_pass\" directive is not allowed here")]
    [DataRow("http { server { location / { grpc_pass; } } }", "invalid number of arguments in \"grpc_pass\" directive")]
    [DataRow("http { server { location / { grpc_set_header x; } } }", "invalid number of arguments in \"grpc_set_header\" directive")]
    [DataRow("http { fastcgi_pass 127.0.0.1:9000; }", "\"fastcgi_pass\" directive is not allowed here")]
    [DataRow("http { server { location / { fastcgi_pass 127.0.0.1:9000; fastcgi_param SCRIPT_FILENAME $document_root$fastcgi_script_name; } } }", null)]
    [DataRow("http { server { location / { fastcgi_param X value bad; } } }", null)]
    public void ValidatesDirectives(string text, string? message)
    {
        ConfigBlock root = ConfigLoader.ParseText(text);
        if (message is null)
        {
            ConfigValidator.Validate(root, []);
            return;
        }

        ConfigException ex = Assert.ThrowsExactly<ConfigException>(() => ConfigValidator.Validate(root, []));
        Assert.AreEqual(message, ex.Detail);
    }

    [TestMethod]
    [DataRow("http { auth_request /auth; }")]
    [DataRow("http { proxy_cache_background_update on; }")]
    public void RejectsUnsupportedPoliciesInsteadOfIgnoringThem(string policy)
    {
        ConfigBlock root = ConfigLoader.ParseText(policy);
        ConfigException error = Assert.ThrowsExactly<ConfigException>(() => ConfigValidator.Validate(root, []));
        Assert.Contains("cannot be safely ignored", error.Detail, StringComparison.Ordinal);
    }

    [TestMethod]
    public void UnsupportedDirectivesProduceWarnings()
    {
        ConfigBlock root = ConfigLoader.ParseText("http { gzip_static on; }");
        List<ConfigDiagnostic> diagnostics = [];
        ConfigValidator.Validate(root, diagnostics);
        ConfigDiagnostic warning = Assert.ContainsSingle(diagnostics);
        Assert.AreEqual(DiagnosticLevel.Warn, warning.Level);
    }

    [TestMethod]
    public void UpstreamServerAndHttpServerAreDistinguishedByContext()
    {
        ConfigBlock root = ConfigLoader.ParseText("http { upstream b { server 127.0.0.1:81 weight=2; } server { listen 80; } }");
        ConfigValidator.Validate(root, []);
    }
}

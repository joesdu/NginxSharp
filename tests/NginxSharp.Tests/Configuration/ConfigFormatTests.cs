using NginxSharp.Configuration;
using NginxSharp.Configuration.Syntax;

namespace NginxSharp.Tests.Configuration;

[TestClass]
public sealed class ConfigFormatTests
{
    [TestMethod]
    public void CommentsAreAllowedOnlyInJsoncFiles()
    {
        using var dir = new TempDir();
        _ = dir.Write("main.json", """{"http":{"include":"site.JSONC"}}""");
        const string site = """
            /* Site */
            { "server": { // Home
                "return": [302, "https://example.org/*"]
            } }
            """;
        _ = dir.Write("site.JSONC", site);
        ConfigDocument doc = ConfigLoader.Load("main.json", dir.Path);
        Directive redirect = doc.Root.First("http")!.Block!.First("server")!.Block!.First("return")!;
        Assert.AreEqual("https://example.org/*", redirect.Arg(1));
        Assert.AreEqual(3, redirect.Location.Line);
        Assert.Contains("// Home", ConfigDumper.Dump(doc), StringComparison.Ordinal);

        _ = dir.Write("main.jsonc", """{"http":{"include":"site.json"}}""");
        string path = dir.Write("site.json", site);
        ConfigException error = Assert.ThrowsExactly<ConfigException>(() => ConfigLoader.Load("main.jsonc", dir.Path));
        Assert.AreEqual(new SourceLocation(path, 1), error.Location);
    }

    [TestMethod]
    public void JsonPreservesOrderAcrossMixedIncludesAndGlobalDirectives()
    {
        using var dir = new TempDir();
        _ = dir.Write("main.conf", "events {} http { include sites.JSON; }");
        _ = dir.Write("sites.JSON", """
            [{"server":{"listen":8080,"gzip":false,"$directives":[
              {"location":{"$args":["=","/a"],"return":[200,"hello $host"]}},
              {"include":"fallback.conf"}
            ]}}]
            """);
        _ = dir.Write("fallback.conf", "location / { return 404; }");
        ConfigDocument doc = ConfigLoader.Load("main.conf", dir.Path, "pid example.pid;");
        ConfigBlock server = doc.Root.First("http")!.Block!.First("server")!.Block!;
        Assert.AreEqual("off", server.First("gzip")!.Arg(0));
        Assert.AreEqual("example.pid", doc.Root.First("pid")!.Arg(0));
        Directive[] locations = server.All("location").ToArray();
        Assert.AreEqual("/a", locations[0].Arg(1));
        Assert.AreEqual("hello $host", locations[0].Block!.First("return")!.Arg(1));
        Assert.AreEqual("/", locations[1].Arg(0));
        Assert.Contains("$directives", ConfigDumper.Dump(doc), StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("\"gzip\": null")]
    [DataRow("\"gzip\": true, \"gzip\": false")]
    [DataRow("\"gzip\": ]")]
    [DataRow("\"unknown_option\": 1")]
    public void JsonErrorsRetainFileAndLine(string entry)
    {
        using var dir = new TempDir();
        string file = dir.Write("bad.json", "{\"http\":{\n" + entry + "}}");
        ConfigException error = Assert.ThrowsExactly<ConfigException>(() => ConfigLoader.Load(file, dir.Path));
        Assert.AreEqual(new SourceLocation(file, 2), error.Location);
    }

    [TestMethod]
    public void SelectsRegisteredFormatByPath()
    {
        using var dir = new TempDir();
        _ = dir.Write("conf/settings.json", "{ \"listen\": 8080 }");

        ConfigDocument document = ConfigLoader.Load(
            "conf/settings.json",
            dir.Path,
            formats: [new MarkerFormat()]);

        Assert.AreEqual("events", document.Root.Directives[0].Name);
        Assert.AreEqual(Path.Combine("conf", "settings.json"), Path.GetRelativePath(dir.Path, document.Files[0].Path));
    }

    [TestMethod]
    public void SharesUnchangedBranchesAndPreservesIncludeOrder()
    {
        using var dir = new TempDir();
        _ = dir.Write("main.conf", "events {} http { server { listen 8080; include extra.conf; index index.html; } }");
        _ = dir.Write("extra.conf", "root html;");
        var format = new TrackingFormat();
        ConfigDocument document = ConfigLoader.Load("main.conf", dir.Path, formats: [format]);

        Assert.AreSame(format.Original.First("events"), document.Root.First("events"));
        ConfigBlock server = document.Root.First("http")!.Block!.First("server")!.Block!;
        CollectionAssert.AreEqual(new[] { "listen", "root", "index" }, server.Directives.Select(d => d.Name).ToArray());
    }

    private sealed class TrackingFormat : IConfigFormat
    {
        public ConfigBlock Original { get; private set; } = ConfigBlock.Empty;
        public string Name => "tracking";
        public bool CanParse(string path) => Path.GetFileName(path) == "main.conf";

        public ConfigBlock Parse(string content, string fileName) => Original = ConfigLoader.ParseText(content, fileName);
    }

    [TestMethod]
    public void KeepsNginxFormatAsFallback()
    {
        using var dir = new TempDir();
        _ = dir.Write("conf/nginx.conf", "events {}");

        ConfigDocument document = ConfigLoader.Load("conf/nginx.conf", dir.Path, formats: []);

        Assert.AreEqual("events", document.Root.Directives[0].Name);
    }

    private sealed class MarkerFormat : IConfigFormat
    {
        public string Name => "marker";

        public bool CanParse(string path) => Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase);

        public ConfigBlock Parse(string content, string fileName) => ConfigLoader.ParseText("events {}", fileName);
    }
}

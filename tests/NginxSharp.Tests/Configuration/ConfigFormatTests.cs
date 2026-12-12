using NginxSharp.Configuration;
using NginxSharp.Configuration.Syntax;

namespace NginxSharp.Tests.Configuration;

[TestClass]
public sealed class ConfigFormatTests
{
    [TestMethod]
    public void SelectsRegisteredFormatByPath()
    {
        using var dir = new TempDir();
        dir.Write("conf/settings.json", "{ \"listen\": 8080 }");

        var document = ConfigLoader.Load(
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
        dir.Write("main.conf", "events {} http { server { listen 8080; include extra.conf; index index.html; } }");
        dir.Write("extra.conf", "root html;");
        var format = new TrackingFormat();
        var document = ConfigLoader.Load("main.conf", dir.Path, formats: [format]);

        Assert.AreSame(format.Original.First("events"), document.Root.First("events"));
        var server = document.Root.First("http")!.Block!.First("server")!.Block!;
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
        dir.Write("conf/nginx.conf", "events {}");

        var document = ConfigLoader.Load("conf/nginx.conf", dir.Path, formats: []);

        Assert.AreEqual("events", document.Root.Directives[0].Name);
    }

    private sealed class MarkerFormat : IConfigFormat
    {
        public string Name => "marker";

        public bool CanParse(string path) => Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase);

        public ConfigBlock Parse(string content, string fileName) => ConfigLoader.ParseText("events {}", fileName);
    }
}

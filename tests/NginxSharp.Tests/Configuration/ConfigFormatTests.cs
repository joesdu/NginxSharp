using NginxSharp.Configuration;
using NginxSharp.Configuration.Syntax;

namespace NginxSharp.Tests.Configuration;

public sealed class ConfigFormatTests
{
    [Fact]
    public void SelectsRegisteredFormatByPath()
    {
        using var dir = new TempDir();
        dir.Write("conf/settings.json", "{ \"listen\": 8080 }");

        var document = ConfigLoader.Load(
            "conf/settings.json",
            dir.Path,
            formats: [new MarkerFormat()]);

        Assert.Equal("events", document.Root.Directives[0].Name);
        Assert.Equal(Path.Combine("conf", "settings.json"), Path.GetRelativePath(dir.Path, document.Files[0].Path));
    }

    [Fact]
    public void KeepsNginxFormatAsFallback()
    {
        using var dir = new TempDir();
        dir.Write("conf/nginx.conf", "events {}");

        var document = ConfigLoader.Load("conf/nginx.conf", dir.Path, formats: []);

        Assert.Equal("events", document.Root.Directives[0].Name);
    }

    private sealed class MarkerFormat : IConfigFormat
    {
        public string Name => "marker";

        public bool CanParse(string path) => Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase);

        public ConfigBlock Parse(string content, string fileName) => ConfigLoader.ParseText("events {}", fileName);
    }
}

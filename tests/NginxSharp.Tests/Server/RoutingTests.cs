using NginxSharp.Configuration;
using NginxSharp.Server.Model;

namespace NginxSharp.Tests.Server;

public class RoutingTests
{
    private static ServerConfig Server(string serverBody)
    {
        using var dir = new TempDir();
        var config = TestConfig.Compile($"events {{}} http {{ access_log off; server {{ listen 8080; {serverBody} }} }}", dir);
        return config.Http!.Servers[0];
    }

    [Theory]
    [InlineData("/", "= /")]
    [InlineData("/index.html", "/")]
    [InlineData("/documents/document.html", "/documents/")]
    [InlineData("/images/1.gif", "^~ /images/")]
    [InlineData("/documents/1.jpg", "~* \\.(gif|jpg|jpeg)$")]
    public void MatchesLocationsLikeTheNginxDocumentation(string uri, string expected)
    {
        var server = Server("""
            location = / { return 200 "= /"; }
            location / { return 200 "/"; }
            location /documents/ { return 200 "/documents/"; }
            location ^~ /images/ { return 200 "^~ /images/"; }
            location ~* \.(gif|jpg|jpeg)$ { return 200 "~* \.(gif|jpg|jpeg)$"; }
            """);

        var match = server.Locations.Find(uri);
        var label = match.Location!.Kind switch
        {
            LocationKind.Exact => "= " + match.Location.Pattern,
            LocationKind.PrefixNoRegex => "^~ " + match.Location.Pattern,
            LocationKind.RegexCaseless => "~* " + match.Location.Pattern,
            _ => match.Location.Pattern,
        };
        Assert.Equal(expected, label);
    }

    [Fact]
    public void NestedRegexWinsOverOuterRegex()
    {
        var server = Server("""
            location /app/ {
                location ~ \.php$ { return 200 inner; }
            }
            location ~ \.php$ { return 200 outer; }
            """);

        var match = server.Locations.Find("/app/index.php");
        Assert.Equal(@"\.php$", match.Location!.Pattern);
        Assert.NotNull(match.Location.Regex);
        Assert.Same(server.Locations.All[0].Nested!.All[0], match.Location);
        Assert.Same(server.Locations.All[1], server.Locations.Find("/other/x.php").Location);
    }

    [Fact]
    public void LongestPrefixWins()
    {
        var server = Server("location /a/ {} location /a/b/ {} location /a/b/c {}");
        Assert.Equal("/a/b/", server.Locations.Find("/a/b/x").Location!.Pattern);
        Assert.Equal("/a/b/c", server.Locations.Find("/a/b/cde").Location!.Pattern);
        Assert.Null(server.Locations.Find("/z").Location);
    }

    [Fact]
    public void RejectsNestedLocationOutsideParent()
    {
        using var dir = new TempDir();
        var ex = Assert.Throws<ConfigException>(() =>
            TestConfig.Compile("events {} http { server { location /a/ { location /b/ {} } } }", dir));
        Assert.Contains("is outside location", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsProxyPassUriInRegexLocation()
    {
        using var dir = new TempDir();
        var ex = Assert.Throws<ConfigException>(() =>
            TestConfig.Compile("events {} http { server { location ~ ^/x { proxy_pass http://127.0.0.1:81/y; } } }", dir));
        Assert.Contains("cannot have URI part", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SelectsVirtualServerByName()
    {
        using var dir = new TempDir();
        var config = TestConfig.Compile("""
            events {}
            http {
                access_log off;
                server { listen 8080; server_name first.test; }
                server { listen 8080 default_server; server_name _; }
                server { listen 8080; server_name *.example.com; }
                server { listen 8080; server_name www.example.*; }
                server { listen 8080; server_name ~^(?<user>[a-z]+)\.users\.test$; }
                server { listen 8080; server_name .exact.org; }
            }
            """, dir);

        var group = Assert.Single(config.Http!.ListenGroups);
        string Name(string? host) => group.Find(host).Server.PrimaryName;

        Assert.Equal("first.test", Name("first.test"));
        Assert.Equal("_", Name("unknown.test"));
        Assert.Equal("_", Name(null));
        Assert.Equal("*.example.com", Name("api.example.com"));
        Assert.Equal("*.example.com", Name("www.example.com"));
        Assert.Equal("www.example.*", Name("www.example.net"));
        Assert.Equal(@"~^(?<user>[a-z]+)\.users\.test$", Name("bob.users.test"));
        Assert.Equal(".exact.org", Name("exact.org"));
        Assert.Equal(".exact.org", Name("a.exact.org"));
    }

    [Fact]
    public void DuplicateDefaultServerIsAnError()
    {
        using var dir = new TempDir();
        var ex = Assert.Throws<ConfigException>(() => TestConfig.Compile(
            "events {} http { server { listen 80 default_server; } server { listen 80 default_server; } }", dir));
        Assert.Contains("duplicate default server", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void InheritanceFollowsNginxArrayRules()
    {
        var server = Server("""
            add_header X-A a;
            location /inherit/ { }
            location /override/ { add_header X-B b; }
            """);

        Assert.Equal(["X-A"], server.Locations.Find("/inherit/").Location!.AddHeaders.Select(h => h.Name));
        Assert.Equal(["X-B"], server.Locations.Find("/override/").Location!.AddHeaders.Select(h => h.Name));
    }
}

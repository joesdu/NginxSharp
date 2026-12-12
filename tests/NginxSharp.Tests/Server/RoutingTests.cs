using NginxSharp.Configuration;
using NginxSharp.Server.Model;
using NginxSharp.Server.Routing;

namespace NginxSharp.Tests.Server;

[TestClass]
public sealed class RoutingTests
{
    private static ServerConfig Server(string serverBody)
    {
        using var dir = new TempDir();
        RuntimeConfig config = TestConfig.Compile($"events {{}} http {{ access_log off; server {{ listen 8080; {serverBody} }} }}", dir);
        return config.Http!.Servers[0];
    }

    [TestMethod]
    [DataRow("/", "= /")]
    [DataRow("/index.html", "/")]
    [DataRow("/documents/document.html", "/documents/")]
    [DataRow("/images/1.gif", "^~ /images/")]
    [DataRow("/documents/1.jpg", "~* \\.(gif|jpg|jpeg)$")]
    public void MatchesLocationsLikeTheNginxDocumentation(string uri, string expected)
    {
        ServerConfig server = Server("""
            location = / { return 200 "= /"; }
            location / { return 200 "/"; }
            location /documents/ { return 200 "/documents/"; }
            location ^~ /images/ { return 200 "^~ /images/"; }
            location ~* \.(gif|jpg|jpeg)$ { return 200 "~* \.(gif|jpg|jpeg)$"; }
            """);

        LocationMatch match = server.Locations.Find(uri);
        string label = match.Location!.Kind switch
        {
            LocationKind.Exact => "= " + match.Location.Pattern,
            LocationKind.PrefixNoRegex => "^~ " + match.Location.Pattern,
            LocationKind.RegexCaseless => "~* " + match.Location.Pattern,
            _ => match.Location.Pattern,
        };
        Assert.AreEqual(expected, label);
    }

    [TestMethod]
    public void NestedRegexWinsOverOuterRegex()
    {
        ServerConfig server = Server("""
            location /app/ {
                location ~ \.php$ { return 200 inner; }
            }
            location ~ \.php$ { return 200 outer; }
            """);

        LocationMatch match = server.Locations.Find("/app/index.php");
        Assert.AreEqual(@"\.php$", match.Location!.Pattern);
        Assert.IsNotNull(match.Location.Regex);
        Assert.AreSame(server.Locations.All[0].Nested!.All[0], match.Location);
        Assert.AreSame(server.Locations.All[1], server.Locations.Find("/other/x.php").Location);
    }

    [TestMethod]
    public void LongestPrefixWins()
    {
        ServerConfig server = Server("location /a/ {} location /a/b/ {} location /a/b/c {}");
        Assert.AreEqual("/a/b/", server.Locations.Find("/a/b/x").Location!.Pattern);
        Assert.AreEqual("/a/b/c", server.Locations.Find("/a/b/cde").Location!.Pattern);
        Assert.IsNull(server.Locations.Find("/z").Location);
    }

    [TestMethod]
    public void RejectsNestedLocationOutsideParent()
    {
        using var dir = new TempDir();
        ConfigException ex = Assert.ThrowsExactly<ConfigException>(() =>
            TestConfig.Compile("events {} http { server { location /a/ { location /b/ {} } } }", dir));
        Assert.Contains("is outside location", ex.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public void RejectsProxyPassUriInRegexLocation()
    {
        using var dir = new TempDir();
        ConfigException ex = Assert.ThrowsExactly<ConfigException>(() =>
            TestConfig.Compile("events {} http { server { location ~ ^/x { proxy_pass http://127.0.0.1:81/y; } } }", dir));
        Assert.Contains("cannot have URI part", ex.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public void SelectsVirtualServerByName()
    {
        using var dir = new TempDir();
        RuntimeConfig config = TestConfig.Compile("""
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

        ListenGroup group = Assert.ContainsSingle(config.Http!.ListenGroups);
        string Name(string? host) => group.Find(host).Server.PrimaryName;

        Assert.AreEqual("first.test", Name("first.test"));
        Assert.AreEqual("_", Name("unknown.test"));
        Assert.AreEqual("_", Name(null));
        Assert.AreEqual("*.example.com", Name("api.example.com"));
        Assert.AreEqual("*.example.com", Name("www.example.com"));
        Assert.AreEqual("www.example.*", Name("www.example.net"));
        Assert.AreEqual(@"~^(?<user>[a-z]+)\.users\.test$", Name("bob.users.test"));
        Assert.AreEqual(".exact.org", Name("exact.org"));
        Assert.AreEqual(".exact.org", Name("a.exact.org"));
    }

    [TestMethod]
    public void DuplicateDefaultServerIsAnError()
    {
        using var dir = new TempDir();
        ConfigException ex = Assert.ThrowsExactly<ConfigException>(() => TestConfig.Compile(
            "events {} http { server { listen 80 default_server; } server { listen 80 default_server; } }", dir));
        Assert.Contains("duplicate default server", ex.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public void InheritanceFollowsNginxArrayRules()
    {
        ServerConfig server = Server("""
            add_header X-A a;
            location /inherit/ { }
            location /override/ { add_header X-B b; }
            """);

        CollectionAssert.AreEqual(new[] { "X-A" }, server.Locations.Find("/inherit/").Location!.AddHeaders.Select(h => h.Name).ToArray());
        CollectionAssert.AreEqual(new[] { "X-B" }, server.Locations.Find("/override/").Location!.AddHeaders.Select(h => h.Name).ToArray());
    }
}

using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace NginxSharp.Tests.Server;

[TestClass]
public sealed class TlsTests(TestContext testContext)
{
    internal static void WriteSelfSigned(TempDir dir, string name, string host)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={host}", key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(host);
        request.CertificateExtensions.Add(san.Build());
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        dir.Write($"conf/{name}.crt", cert.ExportCertificatePem());
        dir.Write($"conf/{name}.key", key.ExportPkcs8PrivateKeyPem());
    }

    [TestMethod]
    public async Task TerminatesTlsAndSelectsCertificateBySni()
    {
        var port = TestConfig.FreePort();
        await using var server = await RunningServer.StartAsync($$"""
            events {}
            http {
                access_log off;
                ssl_protocols TLSv1.2 TLSv1.3;
                server {
                    listen 127.0.0.1:{{port}} ssl default_server;
                    server_name a.test;
                    ssl_certificate a.crt;
                    ssl_certificate_key a.key;
                    location / { return 200 "a $scheme $ssl_server_name"; }
                }
                server {
                    listen 127.0.0.1:{{port}} ssl;
                    server_name b.test;
                    ssl_certificate b.crt;
                    ssl_certificate_key b.key;
                    location / { return 200 "b $https"; }
                }
            }
            """, dir =>
        {
            WriteSelfSigned(dir, "a", "a.test");
            WriteSelfSigned(dir, "b", "b.test");
        });

        async Task<(string Body, string Subject)> FetchAsync(string host)
        {
            string? subject = null;
            using var handler = new SocketsHttpHandler
            {
                UseProxy = false,
                SslOptions = new SslClientAuthenticationOptions
                {
                    TargetHost = host,
                    RemoteCertificateValidationCallback = (_, cert, _, _) =>
                    {
                        subject = cert?.Subject;
                        return subject == $"CN={host}";
                    },
                },
                ConnectCallback = async (ctx, token) =>
                {
                    var socket = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
                    await socket.ConnectAsync(System.Net.IPAddress.Loopback, port, token);
                    return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
                },
            };
            using var client = new HttpClient(handler);
            var body = await client.GetStringAsync($"https://{host}:{port}/", testContext.CancellationToken);
            return (body, subject!);
        }

        var a = await FetchAsync("a.test");
        Assert.AreEqual("a https a.test", a.Body);
        Assert.AreEqual("CN=a.test", a.Subject);

        var b = await FetchAsync("b.test");
        Assert.AreEqual("b on", b.Body);
        Assert.AreEqual("CN=b.test", b.Subject);
    }

    [TestMethod]
    public void MissingCertificateIsAConfigError()
    {
        using var dir = new TempDir();
        var ex = Assert.ThrowsExactly<NginxSharp.Configuration.ConfigException>(() =>
            TestConfig.Compile("events {} http { server { listen 8443 ssl; } }", dir));
        Assert.Contains("no \"ssl_certificate\" is defined", ex.Message, StringComparison.Ordinal);
    }
}

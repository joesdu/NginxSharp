using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using NginxSharp.Configuration;
using NginxSharp.Server.Model;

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
        using X509Certificate2 cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        _ = dir.Write($"conf/{name}.crt", cert.ExportCertificatePem());
        _ = dir.Write($"conf/{name}.key", key.ExportPkcs8PrivateKeyPem());
    }

    [TestMethod]
    public async Task TerminatesTlsAndSelectsCertificateBySni()
    {
        int port = TestConfig.FreePort();
        await using RunningServer server = await RunningServer.StartAsync($$"""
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
            string body = await client.GetStringAsync($"https://{host}:{port}/", testContext.CancellationToken);
            return (body, subject!);
        }

        (string? Body, string? Subject) = await FetchAsync("a.test");
        Assert.AreEqual("a https a.test", Body);
        Assert.AreEqual("CN=a.test", Subject);

        (string Body, string Subject) b = await FetchAsync("b.test");
        Assert.AreEqual("b on", b.Body);
        Assert.AreEqual("CN=b.test", b.Subject);
    }

    private static void WriteClientCertificate(TempDir dir)
    {
        using var caKey = RSA.Create(2048);
        var caRequest = new CertificateRequest("CN=client-ca", caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 1, true));
        caRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        using X509Certificate2 ca = caRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));

        using var clientKey = RSA.Create(2048);
        var clientRequest = new CertificateRequest("CN=client", clientKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        clientRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        clientRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        clientRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.2")], true));
        using X509Certificate2 client = clientRequest.Create(ca, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(29), [1, 2, 3, 4]);

        _ = dir.Write("conf/client-ca.crt", ca.ExportCertificatePem());
        using X509Certificate2 identity = client.CopyWithPrivateKey(clientKey);
        File.WriteAllBytes(Path.Combine(dir.Path, "conf", "client.pfx"), identity.Export(X509ContentType.Pfx, "test"));
    }

    [TestMethod]
    public async Task LoadsAndValidatesClientCertificateAuthorities()
    {
        using var dir = new TempDir();
        WriteSelfSigned(dir, "local", "localhost");
        WriteClientCertificate(dir);
        await using var config = TestConfig.Compile("""
            events {} http { server {
                listen 8443 ssl;
                ssl_certificate local.crt; ssl_certificate_key local.key;
                ssl_client_certificate client-ca.crt;
                ssl_verify_client on;
                ssl_verify_depth 1;
                location / { return 200 authenticated; }
            } }
            """, dir);

        var tls = config.Http!.Servers[0].Tls!;
        using X509Certificate2 client = X509CertificateLoader.LoadPkcs12FromFile(Path.Combine(dir.Path, "conf", "client.pfx"), "test", X509KeyStorageFlags.Exportable | X509KeyStorageFlags.EphemeralKeySet, Pkcs12LoaderLimits.Defaults);
        Assert.AreEqual(ClientCertificatePolicy.Required, tls.ClientCertificate);
        Assert.AreEqual(1, tls.ClientVerifyDepth);
        Assert.IsTrue(tls.ValidateClientCertificate(client));
    }

    [TestMethod]
    [DataRow("on", 495)]
    [DataRow("optional", 200)]
    public async Task ClientIdentityIsCheckedBeforeRewrite(string policy, int anonymousStatus)
    {
        int port = TestConfig.FreePort();
        await using RunningServer server = await RunningServer.StartAsync($$"""
            events {} http { server {
                listen 127.0.0.1:{{port}} ssl;
                ssl_certificate local.crt; ssl_certificate_key local.key;
                ssl_client_certificate client-ca.crt; ssl_verify_client {{policy}};
                location / { return 200 authenticated; }
            } }
            """, dir => { WriteSelfSigned(dir, "local", "localhost"); WriteClientCertificate(dir); });
        using var other = new TempDir();
        WriteClientCertificate(other);
        async Task<int> Fetch(string? prefix)
        {
            using X509Certificate2? identity = prefix is null ? null : X509CertificateLoader.LoadPkcs12FromFile(Path.Combine(prefix, "conf", "client.pfx"), "test");
            var options = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, cert, _, _) => cert?.Subject == "CN=localhost",
                AllowTlsResume = false,
            };
            if (identity is not null)
            {
                Assert.IsTrue(identity.HasPrivateKey);
                options.ClientCertificates = new X509CertificateCollection { identity };
                options.LocalCertificateSelectionCallback = (_, _, _, _, _) => identity;
            }
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, SslOptions = options });
            using HttpResponseMessage response = await client.GetAsync($"https://127.0.0.1:{port}/", testContext.CancellationToken);
            return (int)response.StatusCode;
        }

        Assert.AreEqual(anonymousStatus, await Fetch(null));
        Assert.AreEqual(200, await Fetch(server.Prefix));
        Assert.AreEqual(495, await Fetch(other.Path));
    }

    [TestMethod]
    public void MissingCertificateIsAConfigError()
    {
        using var dir = new TempDir();
        ConfigException ex = Assert.ThrowsExactly<NginxSharp.Configuration.ConfigException>(() =>
            TestConfig.Compile("events {} http { server { listen 8443 ssl; } }", dir));
        Assert.Contains("no \"ssl_certificate\" is defined", ex.Message, StringComparison.Ordinal);
    }
}

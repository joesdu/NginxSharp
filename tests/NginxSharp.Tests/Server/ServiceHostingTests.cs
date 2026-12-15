using Microsoft.Extensions.Hosting;
using NginxSharp.Server.Hosting;

namespace NginxSharp.Tests.Server;

[TestClass]
public sealed class ServiceHostingTests
{
    [TestMethod]
    public async Task HostedServiceUsesTheExistingPidAndControlChannel()
    {
        using var dir = new TempDir();
        int port = TestConfig.FreePort();
        _ = dir.Write("conf/nginx.conf", $"events {{}} http {{ server {{ listen {port}; return 200 ok; }} }} pid logs/service.pid;");
        var options = new StartupOptions(dir.Path, "conf/nginx.conf");
        var lifetime = new TestApplicationLifetime();
        var service = new NginxHostedService(options, lifetime);

        await service.StartAsync(CancellationToken.None);
        string pidPath = Path.Combine(dir.Path, "logs", "service.pid");
        Assert.IsTrue(File.Exists(pidPath));

        string response = await ControlChannel.SendAsync(Environment.ProcessId, "quit", TimeSpan.FromSeconds(5));
        Assert.AreEqual("ok", response);
        Assert.IsTrue(lifetime.StopRequested);

        await service.StopAsync(CancellationToken.None);
        Assert.IsFalse(File.Exists(pidPath));
    }

    private sealed class TestApplicationLifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource _stopping = new();

        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => _stopping.Token;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public bool StopRequested { get; private set; }

        public void StopApplication()
        {
            StopRequested = true;
            _ = _stopping.CancelAsync();
        }
    }
}

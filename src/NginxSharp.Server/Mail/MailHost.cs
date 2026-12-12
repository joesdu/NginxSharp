using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using NginxSharp.Configuration;
using NginxSharp.Server.Model;

namespace NginxSharp.Server.Mail;

internal sealed class MailHost(Func<RuntimeConfig> current)
{
    private readonly CancellationTokenSource _stop = new();
    private readonly List<TcpListener> _listeners = [];
    private readonly List<Task> _loops = [];
    private readonly HashSet<Task> _sessions = [];
    private readonly SemaphoreSlim _slots = new(512);

    public void Start()
    {
        foreach (MailSettings settings in current().MailServers)
        {
            var listener = new TcpListener(settings.Endpoint);
            _listeners.Add(listener);
            listener.Start();
        }

        foreach (TcpListener listener in _listeners)
        {
            _loops.Add(AcceptAsync(listener, _stop.Token));
        }
    }

    private async Task AcceptAsync(TcpListener listener, CancellationToken token)
    {
        EndPoint endpoint = listener.LocalEndpoint;
        try
        {
            while (!token.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(token);
                }
                catch (SocketException) when (!token.IsCancellationRequested)
                {
                    await Task.Delay(100, token);
                    continue;
                }

                MailSettings? settings = current().MailServers.FirstOrDefault(m => m.Endpoint.Equals(endpoint));
                if (settings is null || !_slots.Wait(0, CancellationToken.None))
                {
                    client.Dispose();
                    continue;
                }

                Task session = ServeAsync(client, settings, token);
                lock (_sessions)
                {
                    _ = _sessions.Add(session);
                }

                _ = ForgetAsync(session);
            }
        }
        catch (Exception ex) when (token.IsCancellationRequested && ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }
    }

    private async Task ForgetAsync(Task session)
    {
        await session;
        lock (_sessions)
        {
            _ = _sessions.Remove(session);
        }
    }

    private async Task ServeAsync(TcpClient client, MailSettings settings, CancellationToken token)
    {
        using TcpClient ownedClient = client;
        try
        {
            var peer = (IPEndPoint)client.Client.RemoteEndPoint!;
            NetworkStream stream = client.GetStream();
            if (settings.Tls is { } tls)
            {
                using var ssl = new SslStream(stream);
                using var handshake = CancellationTokenSource.CreateLinkedTokenSource(token);
                handshake.CancelAfter(settings.Timeout);
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = tls.Certificates[0],
                    EnabledSslProtocols = tls.Protocols,
                }, handshake.Token);
                await MailSession.RunAsync(ssl, settings, peer, token);
            }
            else
            {
                await MailSession.RunAsync(stream, settings, peer, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            // Never include authentication strings or backend replies in logs.
            current().ErrorLog.Log(DiagnosticLevel.Warn, $"{settings.Protocol} session closed ({ex.GetType().Name})");
        }
        finally
        {
            _ = _slots.Release();
        }
    }

    public async Task StopAsync()
    {
        await _stop.CancelAsync();
        foreach (TcpListener listener in _listeners)
        {
            listener.Stop();
        }

        await Task.WhenAll(_loops);
        Task[] sessions;
        lock (_sessions)
        {
            sessions = [.. _sessions];
        }

        await Task.WhenAll(sessions);
        _slots.Dispose();
        _stop.Dispose();
    }
}

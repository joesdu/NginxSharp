using System.Net;
using System.Net.Sockets;
using NginxSharp.Configuration;
using NginxSharp.Server.Logging;
using NginxSharp.Server.Model;
using NginxSharp.Server.Upstreams;

namespace NginxSharp.Server.Hosting;

/// <summary>Owns bounded TCP and UDP stream proxy listeners for one configuration generation.</summary>
internal sealed class StreamProxyHost(Func<RuntimeConfig> current)
{
    private readonly CancellationTokenSource _stop = new();
    private readonly List<TcpListener> _tcpListeners = [];
    private readonly List<UdpClient> _udpListeners = [];
    private readonly List<Task> _loops = [];
    private readonly HashSet<Task> _sessions = [];
    private readonly SemaphoreSlim _slots = new(512);

    public void Start(StreamConfig config)
    {
        try
        {
            // Unchanged listeners keep their index on reload. Resolve the group per new session.
            for (int index = 0; index < config.Servers.Count; index++)
            {
                StreamServerConfig server = config.Servers[index];
                if (server.Listen.Protocol == StreamProtocol.Tcp)
                {
                    var listener = new TcpListener(server.Listen.Address ?? IPAddress.Any, server.Listen.Port);
                    listener.Start();
                    _tcpListeners.Add(listener);
                    _loops.Add(AcceptTcpAsync(listener, index, _stop.Token));
                }
                else
                {
                    var socket = new Socket((server.Listen.Address ?? IPAddress.Any).AddressFamily, SocketType.Dgram, ProtocolType.Udp);
                    socket.Bind(new IPEndPoint(server.Listen.Address ?? IPAddress.Any, server.Listen.Port));
                    var listener = new UdpClient { Client = socket };
                    _udpListeners.Add(listener);
                    _loops.Add(ServeUdpAsync(listener, index, _stop.Token));
                }
            }
        }
        catch
        {
            StopAsync(TimeSpan.FromSeconds(1)).GetAwaiter().GetResult();
            throw;
        }
    }

    private async Task AcceptTcpAsync(TcpListener listener, int index, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                TcpClient client = await listener.AcceptTcpClientAsync(token);
                if (!_slots.Wait(0, CancellationToken.None))
                {
                    client.Dispose();
                    continue;
                }

                Task session = ProxyTcpAsync(client, current().Stream!.Servers[index].ProxyPass, token);
                lock (_sessions) _sessions.Add(session);
                _ = ForgetAsync(session);
            }
        }
        catch (Exception ex) when (token.IsCancellationRequested && ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }
    }

    private async Task ProxyTcpAsync(TcpClient client, StreamProxyTarget target, CancellationToken token)
    {
        using (client)
        {
            try
            {
                HashSet<UpstreamPeer> tried = [];
                while (!token.IsCancellationRequested)
                {
                    UpstreamPeer? peer = target.Upstream?.SelectStream(tried);
                    if (target.Upstream is not null && peer is null)
                    {
                        current().ErrorLog.Log(DiagnosticLevel.Warn, $"no live upstreams in {target}");
                        return;
                    }

                    bool connected = false;
                    try
                    {
                        using TcpClient upstream = new();
                        using (var connect = CancellationTokenSource.CreateLinkedTokenSource(token))
                        {
                            connect.CancelAfter(current().Stream!.ConnectTimeout);
                            await upstream.ConnectAsync(peer?.Host ?? target.Host, peer?.Port ?? target.Port, connect.Token);
                        }

                        connected = true;
                        await ProxyBidirectionalAsync(client.GetStream(), upstream.GetStream(), token);
                        return;
                    }
                    catch (Exception ex) when (!connected && peer is not null && !token.IsCancellationRequested &&
                        ex is SocketException or OperationCanceledException)
                    {
                        // Only retry before either direction could have transferred data.
                        tried.Add(peer);
                    }
                    finally
                    {
                        peer?.Release(!connected && !token.IsCancellationRequested);
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                current().ErrorLog.Log(DiagnosticLevel.Warn, $"stream proxy session closed ({ex.GetType().Name})");
            }
            finally
            {
                _slots.Release();
            }
        }
    }

    private static async Task ProxyBidirectionalAsync(Stream left, Stream right, CancellationToken token)
    {
        Task a = CopyAsync(left, right, token);
        Task b = CopyAsync(right, left, token);
        await Task.WhenAny(a, b);
    }

    private static async Task CopyAsync(Stream source, Stream destination, CancellationToken token)
    {
        byte[] buffer = new byte[64 * 1024];
        try
        {
            while (true)
            {
                int count = await source.ReadAsync(buffer, token);
                if (count == 0) return;
                await destination.WriteAsync(buffer.AsMemory(0, count), token);
                await destination.FlushAsync(token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (IOException)
        {
        }
        catch (SocketException)
        {
        }
    }

    private async Task ServeUdpAsync(UdpClient listener, int index, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                UdpReceiveResult packet = await listener.ReceiveAsync(token);
                if (!_slots.Wait(0, CancellationToken.None)) continue;
                Task session = ProxyUdpAsync(listener, packet, current().Stream!.Servers[index].ProxyPass, token);
                lock (_sessions) _sessions.Add(session);
                _ = ForgetAsync(session);
            }
        }
        catch (Exception ex) when (token.IsCancellationRequested && ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }
    }

    private async Task ProxyUdpAsync(UdpClient listener, UdpReceiveResult packet, StreamProxyTarget target, CancellationToken token)
    {
        UpstreamPeer? peer = target.Upstream?.SelectStream();
        bool received = false;
        try
        {
            if (target.Upstream is not null && peer is null)
            {
                return;
            }

            string host = peer?.Host ?? target.Host;
            int port = peer?.Port ?? target.Port;
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            connectCts.CancelAfter(current().Stream!.ConnectTimeout);
            IPAddress address = IPAddress.TryParse(host, out IPAddress? ip) ? ip :
                (await Dns.GetHostAddressesAsync(host, connectCts.Token)).First();
            using var client = new UdpClient(address.AddressFamily);
            client.Connect(address, port);
            await client.SendAsync(packet.Buffer, connectCts.Token);
            UdpReceiveResult response = await client.ReceiveAsync(connectCts.Token);
            received = true;
            await listener.SendAsync(response.Buffer, response.Buffer.Length, packet.RemoteEndPoint);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            current().ErrorLog.Log(DiagnosticLevel.Warn, $"stream UDP session closed ({ex.GetType().Name})");
        }
        finally
        {
            peer?.Release(!received && !token.IsCancellationRequested);
            _slots.Release();
        }
    }

    private async Task ForgetAsync(Task session)
    {
        try { await session; }
        finally { lock (_sessions) _ = _sessions.Remove(session); }
    }

    public async Task StopAsync(TimeSpan timeout)
    {
        _ = timeout;
        await _stop.CancelAsync();
        foreach (TcpListener listener in _tcpListeners) listener.Stop();
        foreach (UdpClient listener in _udpListeners) listener.Dispose();
        try { await Task.WhenAll(_loops.Concat(GetSessions())); }
        catch (Exception) when (_stop.IsCancellationRequested) { }
        _slots.Dispose();
        _stop.Dispose();
    }

    private Task[] GetSessions()
    {
        lock (_sessions) return [.. _sessions];
    }
}

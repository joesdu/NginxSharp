using System.Diagnostics;
using System.Net.Sockets;

namespace NginxSharp.Server.Upstreams;

/// <summary>
/// Idle connections of an upstream group kept for reuse (<c>keepalive</c>): at most <paramref name="capacity"/>, the
/// least recently used are closed first, and none older than <paramref name="timeout"/> is handed out.
/// </summary>
internal sealed class IdleConnections(int capacity, TimeSpan timeout) : IDisposable
{
    private readonly Lock _gate = new();
    private readonly LinkedList<(UpstreamPeer Peer, Socket Socket, long Since)> _idle = [];
    private bool _disposed;

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _idle.Count;
            }
        }
    }

    public Socket? Rent(UpstreamPeer peer)
    {
        while (true)
        {
            List<Socket> expired = [];
            Socket? found = null;
            lock (_gate)
            {
                for (LinkedListNode<(UpstreamPeer Peer, Socket Socket, long Since)>? node = _idle.Last; node is not null;)
                {
                    LinkedListNode<(UpstreamPeer Peer, Socket Socket, long Since)>? previous = node.Previous;
                    if (Stopwatch.GetElapsedTime(node.Value.Since) > timeout)
                    {
                        expired.Add(node.Value.Socket);
                        _idle.Remove(node);
                    }
                    else if (found is null && node.Value.Peer == peer)
                    {
                        found = node.Value.Socket;
                        _idle.Remove(node);
                    }

                    node = previous;
                }
            }

            foreach (Socket socket in expired)
            {
                socket.Dispose();
            }

            // An idle connection that is readable was closed by the server (or sent data nobody asked for).
            if (found is not null && found.Poll(0, SelectMode.SelectRead))
            {
                found.Dispose();
                continue;
            }

            return found;
        }
    }

    public void Return(UpstreamPeer peer, Socket socket)
    {
        Socket? evicted = null;
        lock (_gate)
        {
            if (_disposed || capacity <= 0)
            {
                evicted = socket;
            }
            else
            {
                _ = _idle.AddLast((peer, socket, Stopwatch.GetTimestamp()));
                if (_idle.Count > capacity)
                {
                    evicted = _idle.First!.Value.Socket;
                    _idle.RemoveFirst();
                }
            }
        }

        evicted?.Dispose();
    }

    public void Dispose()
    {
        List<Socket> sockets;
        lock (_gate)
        {
            _disposed = true;
            sockets = [.. _idle.Select(i => i.Socket)];
            _idle.Clear();
        }

        foreach (Socket socket in sockets)
        {
            socket.Dispose();
        }
    }
}

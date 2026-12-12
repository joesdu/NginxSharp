using System.IO.Pipes;

namespace NginxSharp.Server.Hosting;

/// <summary>
/// Local control channel used by <c>-s reload|stop|quit|reopen</c>. A named pipe (a Unix domain socket on Linux/macOS)
/// named after the master PID, restricted to the current user.
/// </summary>
public sealed class ControlChannel : IAsyncDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;

    public ControlChannel(int pid, Func<string, Task<string>> handler)
    {
        PipeName = NameFor(pid);
        _loop = Task.Run(() => LoopAsync(handler, _cts.Token));
    }

    public string PipeName { get; }

    public static string NameFor(int pid) => $"nginxsharp-{pid}";

    public static async Task<string> SendAsync(int pid, string command, TimeSpan timeout)
    {
        await using var client = new NamedPipeClientStream(".", NameFor(pid), PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var cts = new CancellationTokenSource(timeout);
        await client.ConnectAsync(cts.Token);
        using var reader = new StreamReader(client, leaveOpen: true);
        await using var writer = new StreamWriter(client, leaveOpen: true) { AutoFlush = true };
        await writer.WriteLineAsync(command.AsMemory(), cts.Token);
        return await reader.ReadLineAsync(cts.Token) ?? "";
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        try
        {
            await _loop;
        }
        catch (OperationCanceledException)
        {
        }

        _cts.Dispose();
    }

    private async Task LoopAsync(Func<string, Task<string>> handler, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(token);
                using var reader = new StreamReader(server, leaveOpen: true);
                await using var writer = new StreamWriter(server, leaveOpen: true) { AutoFlush = true };
                string command = (await reader.ReadLineAsync(token))?.Trim() ?? "";
                string response;
                try
                {
                    response = await handler(command);
                }
                catch (Exception ex)
                {
                    response = "error: " + ex.Message;
                }

                await writer.WriteLineAsync(response.AsMemory(), token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (IOException)
            {
            }
        }
    }
}

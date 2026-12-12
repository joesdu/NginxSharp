using System.Net;
using System.Net.Sockets;
using System.Text;

namespace NginxSharp.Server.Mail;

internal static class MailSession
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private const int MaxLine = 8192;

    private sealed record Login(string User, string Password, string Tag = "");

    internal static async Task RunAsync(Stream client, MailSettings settings, IPEndPoint peer, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(settings.Timeout);
        var front = new Connection(client, deadline.Token);
        try
        {
            Login? login = settings.Protocol switch
            {
                "pop3" => await PopAsync(front, settings),
                "imap" => await ImapAsync(front, settings),
                "smtp" => await SmtpAsync(front, settings),
                _ => null
            };
            if (login is null)
            {
                return;
            }

            IPEndPoint? endpoint;
            try
            {
                endpoint = Valid(login.User) && Valid(login.Password)
                    ? await MailAuth.AuthenticateAsync(settings, peer, login.User, login.Password, deadline.Token)
                    : null;
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException && !deadline.IsCancellationRequested)
            {
                endpoint = null;
            }
            if (endpoint is null || !IPAddress.IsLoopback(endpoint.Address))
            {
                await front.SendAsync(settings.Protocol switch
                {
                    "pop3" => "-ERR Authentication failed",
                    "imap" => $"{login.Tag} NO Authentication failed",
                    _ => "535 5.7.8 Authentication failed"
                });
                return;
            }

            using var backend = new TcpClient(endpoint.AddressFamily);
            Connection upstream;
            try
            {
                await backend.ConnectAsync(endpoint, deadline.Token);
                upstream = new Connection(backend.GetStream(), deadline.Token);
                await HandshakeAsync(upstream, settings, login);
            }
            catch (Exception e) when (e is IOException or SocketException or InvalidDataException or DecoderFallbackException)
            {
                await front.SendAsync(settings.Protocol switch
                {
                    "pop3" => "-ERR Server unavailable",
                    "imap" => $"{login.Tag} NO Server unavailable",
                    _ => "454 4.7.0 Server unavailable"
                });
                return;
            }

            await front.SendAsync(settings.Protocol switch
            {
                "pop3" => "+OK Logged in",
                "imap" => $"{login.Tag} OK LOGIN completed",
                _ => "235 2.7.0 Authentication successful"
            });
            deadline.CancelAfter(settings.ProxyTimeout);
            await Task.WhenAll(
                front.RelayToAsync(upstream, deadline, settings.ProxyTimeout, backend.Client),
                upstream.RelayToAsync(front, deadline, settings.ProxyTimeout, null));
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
        catch (Exception e) when (e is IOException or SocketException or InvalidDataException or DecoderFallbackException)
        {
            // Drop malformed frames and broken connections without logging protocol data.
        }
    }

    private static bool Valid(string value) => value.Length > 0 && !value.Any(char.IsControl);

    private static IEnumerable<string> Capabilities(MailSettings settings)
    {
        foreach (string capability in settings.Capabilities)
        {
            string text = capability.Trim();
            if (!Valid(text) || text.StartsWith('.'))
            {
                continue;
            }

            string name = text.Split([' ', '='], 2)[0].ToUpperInvariant();
            if (name is not ("STARTTLS" or "STLS" or "AUTH" or "SASL" or "LOGINDISABLED"))
            {
                yield return text;
            }
        }
    }

    private static async Task<Login?> PopAsync(Connection client, MailSettings settings)
    {
        await client.SendAsync($"+OK {settings.ServerName} POP3 ready");
        string? user = null;
        while (true)
        {
            (string? command, string? args) = Command(await client.ReadAsync());
            switch (command)
            {
                case "CAPA" when args.Length == 0:
                    await client.SendAsync("+OK Capability list follows");
                    await client.SendAsync("USER");
                    await client.SendAsync("SASL PLAIN LOGIN");
                    foreach (string cap in Capabilities(settings))
                    {
                        if (!cap.Equals("USER", StringComparison.OrdinalIgnoreCase))
                        {
                            await client.SendAsync(cap);
                        }
                    }

                    await client.SendAsync(".");
                    break;
                case "USER" when Valid(args) && !args.Contains(' '):
                    user = args;
                    await client.SendAsync("+OK Password required");
                    break;
                case "PASS" when user is not null && args.Length > 0:
                    return new Login(user, args);
                case "AUTH" when args.Length == 0:
                    await client.SendAsync("+OK Supported mechanisms");
                    await client.SendAsync("PLAIN");
                    await client.SendAsync("LOGIN");
                    await client.SendAsync(".");
                    break;
                case "AUTH":
                    Login? login = await SaslAsync(client, args, "+");
                    if (login is not null && !login.User.Any(char.IsWhiteSpace))
                    {
                        return login;
                    }

                    await client.SendAsync("-ERR Invalid authentication");
                    return null;
                case "NOOP" when args.Length == 0:
                    await client.SendAsync("+OK");
                    break;
                case "QUIT" when args.Length == 0:
                    await client.SendAsync("+OK Goodbye");
                    return null;
                default:
                    user = null;
                    await client.SendAsync("-ERR Invalid command");
                    break;
            }
        }
    }

    private static async Task<Login?> ImapAsync(Connection client, MailSettings settings)
    {
        await client.SendAsync($"* OK {settings.ServerName} IMAP ready");
        while (true)
        {
            string line = await client.ReadAsync();
            int space = line.IndexOf(' ');
            if (space <= 0 || line[..space].Any(c => c is < '!' or > '~' || "(){%*+\\\"".Contains(c)))
            {
                await client.SendAsync("* BAD Invalid tag");
                return null;
            }
            string tag = line[..space];
            (string? command, string? args) = Command(line[(space + 1)..]);
            switch (command)
            {
                case "CAPABILITY" when args.Length == 0:
                    IEnumerable<string> caps = new[] { "IMAP4rev1", "AUTH=PLAIN", "AUTH=LOGIN", "SASL-IR" }
                        .Concat(Capabilities(settings)).Distinct(StringComparer.OrdinalIgnoreCase);
                    await client.SendAsync("* CAPABILITY " + string.Join(' ', caps));
                    break;
                case "NOOP" when args.Length == 0:
                    break;
                case "LOGOUT" when args.Length == 0:
                    await client.SendAsync("* BYE Goodbye");
                    await client.SendAsync($"{tag} OK LOGOUT completed");
                    return null;
                case "LOGIN":
                    int position = 0;
                    string? user = ImapString(args, ref position);
                    if (user is not null && position < args.Length && args[position++] == ' ' &&
                        ImapString(args, ref position) is { } password && position == args.Length)
                    {
                        return new Login(user, password, tag);
                    }

                    await client.SendAsync($"{tag} BAD Invalid LOGIN arguments");
                    return null;
                case "AUTHENTICATE":
                    Login? login = await SaslAsync(client, args, "+");
                    if (login is not null)
                    {
                        return login with { Tag = tag };
                    }

                    await client.SendAsync($"{tag} BAD Invalid authentication");
                    return null;
                default:
                    await client.SendAsync($"{tag} BAD Invalid command");
                    continue;
            }
            await client.SendAsync($"{tag} OK {command} completed");
        }
    }

    private static string? ImapString(string text, ref int position)
    {
        if (position >= text.Length)
        {
            return null;
        }

        if (text[position] != '"')
        {
            int start = position;
            while (position < text.Length && text[position] != ' ')
            {
                if ("(){%*\\\"".Contains(text[position++]))
                {
                    return null;
                }
            }

            return text[start..position];
        }
        position++;
        var value = new StringBuilder();
        while (position < text.Length)
        {
            char c = text[position++];
            if (c == '"')
            {
                return value.ToString();
            }

            if (c == '\\')
            {
                if (position == text.Length || text[position] is not ('\\' or '"'))
                {
                    return null;
                }

                c = text[position++];
            }
            _ = value.Append(c);
        }
        return null;
    }

    private static async Task<Login?> SmtpAsync(Connection client, MailSettings settings)
    {
        await client.SendAsync($"220 {settings.ServerName} ESMTP ready");
        bool greeted = false;
        while (true)
        {
            (string? command, string? args) = Command(await client.ReadAsync());
            switch (command)
            {
                case "EHLO" when Valid(args):
                    await client.SendAsync($"250-{settings.ServerName}");
                    foreach (string cap in Capabilities(settings))
                    {
                        await client.SendAsync("250-" + cap);
                    }

                    await client.SendAsync("250 AUTH PLAIN LOGIN");
                    greeted = true;
                    break;
                case "HELO" when Valid(args):
                    await client.SendAsync($"250 {settings.ServerName}");
                    greeted = true;
                    break;
                case "AUTH" when greeted:
                    Login? login = await SaslAsync(client, args, "334");
                    if (login is not null)
                    {
                        return login;
                    }

                    await client.SendAsync("501 5.5.2 Invalid authentication");
                    return null;
                case "AUTH":
                    await client.SendAsync("503 5.5.1 Send EHLO first");
                    break;
                case "QUIT":
                    await client.SendAsync("221 2.0.0 Goodbye");
                    return null;
                case "NOOP":
                case "RSET":
                    await client.SendAsync("250 2.0.0 OK");
                    break;
                default:
                    await client.SendAsync("530 5.7.0 Authentication required");
                    break;
            }
        }
    }

    private static (string Command, string Args) Command(string line)
    {
        int space = line.IndexOf(' ');
        return space < 0 ? (line.ToUpperInvariant(), "") : (line[..space].ToUpperInvariant(), line[(space + 1)..]);
    }

    private static async Task<Login?> SaslAsync(Connection client, string args, string prefix)
    {
        (string? mechanism, string? initial) = Command(args);
        if (mechanism is not ("PLAIN" or "LOGIN"))
        {
            return null;
        }

        if (initial.Length == 0)
        {
            await client.SendAsync(prefix + (mechanism == "LOGIN" ? " VXNlcm5hbWU6" : " "));
            initial = await client.ReadAsync();
        }
        try
        {
            if (initial.Any(char.IsWhiteSpace))
            {
                return null;
            }

            string decoded = Utf8.GetString(Convert.FromBase64String(initial));
            if (mechanism == "PLAIN")
            {
                string[] fields = decoded.Split('\0');
                return fields.Length == 3 && (fields[0].Length == 0 || fields[0] == fields[1])
                    ? new Login(fields[1], fields[2]) : null;
            }
            if (!Valid(decoded))
            {
                return null;
            }

            await client.SendAsync(prefix + " UGFzc3dvcmQ6");
            string response = await client.ReadAsync();
            return response.Any(char.IsWhiteSpace) ? null : new Login(decoded, Utf8.GetString(Convert.FromBase64String(response)));
        }
        catch (FormatException) { return null; }
        catch (DecoderFallbackException) { return null; }
    }

    private static async Task HandshakeAsync(Connection upstream, MailSettings settings, Login login)
    {
        switch (settings.Protocol)
        {
            case "pop3":
                RequireStatus(await upstream.ReadAsync(), "+OK");
                await upstream.SendAsync("USER " + login.User);
                RequireStatus(await upstream.ReadAsync(), "+OK");
                await upstream.SendAsync("PASS " + login.Password);
                RequireStatus(await upstream.ReadAsync(), "+OK");
                return;
            case "imap":
                RequireStatus(await upstream.ReadAsync(), "* OK");
                await upstream.SendAsync($"{login.Tag} LOGIN {Quote(login.User)} {Quote(login.Password)}");
                for (int i = 0; i < 100; i++)
                {
                    string reply = await upstream.ReadAsync();
                    if (reply.StartsWith("* ", StringComparison.Ordinal))
                    {
                        if (reply.StartsWith("* BYE", StringComparison.OrdinalIgnoreCase) || reply.EndsWith('}'))
                        {
                            throw new InvalidDataException();
                        }

                        continue;
                    }
                    if (!reply.StartsWith(login.Tag + " ", StringComparison.Ordinal))
                    {
                        throw new InvalidDataException();
                    }

                    RequireStatus(reply[(login.Tag.Length + 1)..], "OK");
                    return;
                }
                throw new InvalidDataException();
            case "smtp":
                await SmtpReplyAsync(upstream, "220");
                await upstream.SendAsync("EHLO " + settings.ServerName);
                await SmtpReplyAsync(upstream, "250");
                if (settings.SmtpAuth)
                {
                    byte[] payload = Utf8.GetBytes($"\0{login.User}\0{login.Password}");
                    await upstream.SendAsync("AUTH PLAIN " + Convert.ToBase64String(payload));
                    await SmtpReplyAsync(upstream, "235");
                }
                return;
            default:
                throw new InvalidDataException();
        }
    }

    private static string Quote(string text)
    {
        return "\"" + text.Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
    }

    private static void RequireStatus(string line, string status)
    {
        if (!line.Equals(status, StringComparison.OrdinalIgnoreCase) &&
            !line.StartsWith(status + " ", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException();
        }
    }

    private static async Task SmtpReplyAsync(Connection upstream, string status)
    {
        for (int i = 0; i < 100; i++)
        {
            string line = await upstream.ReadAsync();
            if (!line.StartsWith(status, StringComparison.Ordinal))
            {
                throw new InvalidDataException();
            }

            if (line.Length == 3 || line[3] == ' ')
            {
                return;
            }

            if (line[3] != '-')
            {
                throw new InvalidDataException();
            }
        }
        throw new InvalidDataException();
    }

    private sealed class Connection(Stream stream, CancellationToken token)
    {
        private readonly byte[] _buffer = new byte[MaxLine];
        private int _start, _end;
        private Stream Transport => stream;

        public async Task<string> ReadAsync()
        {
            token.ThrowIfCancellationRequested();
            int scan = _start;
            while (true)
            {
                int lf = Array.IndexOf(_buffer, (byte)'\n', scan, _end - scan);
                if (lf >= 0)
                {
                    if (lf == _start || _buffer[lf - 1] != '\r')
                    {
                        throw new InvalidDataException();
                    }

                    string line = Utf8.GetString(_buffer, _start, lf - _start - 1);
                    _start = lf + 1;
                    return line.Any(char.IsControl) ? throw new InvalidDataException() : line;
                }
                if (_start > 0)
                {
                    Buffer.BlockCopy(_buffer, _start, _buffer, 0, _end - _start);
                    _end -= _start;
                    _start = 0;
                }
                if (_end == MaxLine)
                {
                    throw new InvalidDataException();
                }

                scan = _end;
                int count = await stream.ReadAsync(_buffer.AsMemory(_end), token);
                if (count == 0)
                {
                    throw new EndOfStreamException();
                }

                _end += count;
            }
        }

        public async Task SendAsync(string line)
        {
            if (line.Any(char.IsControl) || Utf8.GetByteCount(line) > MaxLine - 2)
            {
                throw new InvalidDataException();
            }

            await stream.WriteAsync(Utf8.GetBytes(line + "\r\n"), token);
            await stream.FlushAsync(token);
        }

        public async Task RelayToAsync(Connection destination, CancellationTokenSource idle, TimeSpan timeout, Socket? backend)
        {
            try
            {
                // Drain read-ahead from authentication before switching to raw byte copies.
                while (true)
                {
                    if (_start < _end)
                    {
                        await destination.Transport.WriteAsync(_buffer.AsMemory(_start, _end - _start), token);
                        await destination.Transport.FlushAsync(token);
                        idle.CancelAfter(timeout);
                    }
                    _start = 0;
                    _end = await stream.ReadAsync(_buffer, token);
                    if (_end == 0)
                    {
                        break;
                    }
                }
                if (backend is not null)
                {
                    backend.Shutdown(SocketShutdown.Send);
                    return; // Allow a final response after client half-close.
                }
            }
            catch
            {
                await idle.CancelAsync();
                throw;
            }
            await idle.CancelAsync();
        }
    }
}

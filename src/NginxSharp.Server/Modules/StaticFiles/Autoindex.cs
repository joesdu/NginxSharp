using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using NginxSharp.Server.Pipeline;

namespace NginxSharp.Server.Modules.StaticFiles;

/// <summary>Directory listings in nginx's html, json and xml formats.</summary>
public static class Autoindex
{
    public static async Task WriteAsync(RequestContext ctx, string directory)
    {
        var dir = new DirectoryInfo(directory);
        var entries = dir.EnumerateFileSystemInfos()
            .Where(e => !e.Name.StartsWith('.'))
            .OrderByDescending(e => e is DirectoryInfo)
            .ThenBy(e => e.Name, StringComparer.Ordinal)
            .ToList();

        var loc = ctx.Location;
        string body;
        string type;
        switch (loc.AutoindexFormat)
        {
            case "json":
                type = "application/json";
                body = Json(entries);
                break;
            case "xml":
                type = "text/xml";
                body = Xml(entries);
                break;
            default:
                type = "text/html";
                body = Html(ctx.Uri, entries, loc.AutoindexExactSize, loc.AutoindexLocaltime);
                break;
        }

        var bytes = Encoding.UTF8.GetBytes(body);
        ctx.Status = ctx.OverrideStatus ?? 200;
        ctx.Response.StatusCode = ctx.Status;
        ctx.Response.ContentType = type;
        ctx.Response.ContentLength = bytes.Length;
        if (ctx.Method != "HEAD")
        {
            await ctx.Response.Body.WriteAsync(bytes, ctx.Http.RequestAborted);
        }
    }

    private static string Html(string uri, List<FileSystemInfo> entries, bool exactSize, bool localTime)
    {
        var title = WebUtility.HtmlEncode(uri);
        var sb = new StringBuilder();
        sb.Append("<html>\r\n<head><title>Index of ").Append(title).Append("</title></head>\r\n<body>\r\n<h1>Index of ").Append(title)
          .Append("</h1><hr><pre><a href=\"../\">../</a>\r\n");
        foreach (var e in entries)
        {
            var isDir = e is DirectoryInfo;
            var name = isDir ? e.Name + "/" : e.Name;
            var display = name.Length > 50 ? name[..47] + "..>" : name;
            sb.Append("<a href=\"").Append(Uri.EscapeDataString(e.Name)).Append(isDir ? "/" : "").Append("\">")
              .Append(WebUtility.HtmlEncode(display)).Append("</a>")
              .Append(' ', 51 - display.Length);
            var time = localTime ? e.LastWriteTime : e.LastWriteTimeUtc;
            sb.Append(time.ToString("dd-MMM-yyyy HH:mm", CultureInfo.InvariantCulture));
            var size = isDir ? "-" : exactSize ? ((FileInfo)e).Length.ToString(CultureInfo.InvariantCulture) : HumanSize(((FileInfo)e).Length);
            sb.Append(' ').Append(size.PadLeft(19)).Append("\r\n");
        }

        sb.Append("</pre><hr></body>\r\n</html>\r\n");
        return sb.ToString();
    }

    private static string HumanSize(long size) => size switch
    {
        < 1024 => size.ToString(CultureInfo.InvariantCulture),
        < 1024 * 1024 => $"{size / 1024}K",
        < 1024L * 1024 * 1024 => $"{size / (1024 * 1024)}M",
        _ => $"{size / (1024L * 1024 * 1024)}G",
    };

    private static string Json(List<FileSystemInfo> entries)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartArray();
        foreach (var entry in entries)
        {
            writer.WriteStartObject();
            writer.WriteString("name", entry.Name);
            writer.WriteString("type", entry is FileInfo ? "file" : "directory");
            writer.WriteString("mtime", entry.LastWriteTimeUtc.ToString("R", CultureInfo.InvariantCulture));
            if (entry is FileInfo file)
            {
                writer.WriteNumber("size", file.Length);
            }

            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan) + "\n";
    }

    private static string Xml(List<FileSystemInfo> entries)
    {
        var sb = new StringBuilder("<?xml version=\"1.0\"?>\r\n<list>\r\n");
        foreach (var e in entries)
        {
            var mtime = e.LastWriteTimeUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            if (e is FileInfo f)
            {
                sb.Append($"<file mtime=\"{mtime}\" size=\"{f.Length}\">{WebUtility.HtmlEncode(e.Name)}</file>\r\n");
            }
            else
            {
                sb.Append($"<directory mtime=\"{mtime}\">{WebUtility.HtmlEncode(e.Name)}</directory>\r\n");
            }
        }

        return sb.Append("</list>\r\n").ToString();
    }
}

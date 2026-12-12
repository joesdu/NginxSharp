using System.Text;

namespace NginxSharp.Configuration;

/// <summary>Produces the output of <c>nginx -T</c>: every loaded file prefixed by a header comment.</summary>
public static class ConfigDumper
{
    public static string Dump(ConfigDocument document)
    {
        var sb = new StringBuilder();
        foreach (var file in document.Files)
        {
            sb.Append("# configuration file ").Append(file.Path).AppendLine(":");
            sb.Append(file.Content);
            if (!file.Content.EndsWith('\n'))
            {
                sb.AppendLine();
            }

            sb.AppendLine();
        }

        return sb.ToString();
    }
}

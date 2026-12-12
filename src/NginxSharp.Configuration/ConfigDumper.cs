using System.Text;

namespace NginxSharp.Configuration;

/// <summary>Produces the output of <c>nginx -T</c>: every loaded file prefixed by a header comment.</summary>
public static class ConfigDumper
{
    public static string Dump(ConfigDocument document)
    {
        var sb = new StringBuilder();
        foreach (ConfigSourceFile file in document.Files)
        {
            _ = sb.Append("# configuration file ").Append(file.Path).AppendLine(":");
            _ = sb.Append(file.Content);
            if (!file.Content.EndsWith('\n'))
            {
                _ = sb.AppendLine();
            }

            _ = sb.AppendLine();
        }

        return sb.ToString();
    }
}

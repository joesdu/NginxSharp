using System.Text;
using System.Text.Json;
using NginxSharp.Configuration.Syntax;

namespace NginxSharp.Configuration;

/// <summary>JSON objects are blocks; arrays of objects preserve repeated directives and their order.</summary>
public sealed class JsonConfigFormat : IConfigFormat
{
    public static JsonConfigFormat Instance { get; } = new();

    public string Name => "json";

    private static bool IsJsonc(string path) => path.EndsWith(".jsonc", StringComparison.OrdinalIgnoreCase);

    public bool CanParse(string path) => IsJsonc(path) || path.EndsWith(".json", StringComparison.OrdinalIgnoreCase);

    public ConfigBlock Parse(string content, string fileName)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(content);
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions
        {
            CommentHandling = IsJsonc(fileName) ? JsonCommentHandling.Skip : JsonCommentHandling.Disallow,
        });
        var parser = new Document(bytes, fileName);
        try
        {
            _ = reader.Read();
            ConfigBlock root = reader.TokenType switch
            {
                JsonTokenType.StartObject => parser.Block(ref reader, null),
                JsonTokenType.StartArray => parser.Sequence(ref reader),
                _ => throw new ConfigException("expected a JSON object or directive list", parser.At(ref reader)),
            };
            _ = reader.Read(); // Reject trailing content.
            return root;
        }
        catch (JsonException ex)
        {
            throw new ConfigException($"invalid JSON: {ex.Message}", new SourceLocation(fileName, (int)(ex.LineNumber ?? 0) + 1));
        }
        catch (InvalidOperationException ex)
        {
            throw new ConfigException($"invalid JSON value: {ex.Message}", parser.At(ref reader));
        }
    }

    private sealed class Document(byte[] bytes, string fileName)
    {
        private int _offset;
        private int _line = 1;

        public SourceLocation At(ref Utf8JsonReader reader)
        {
            while (_offset < reader.TokenStartIndex)
            {
                if (bytes[_offset++] == '\n')
                {
                    _line++;
                }
            }

            return new SourceLocation(fileName, _line);
        }

        public ConfigBlock Sequence(ref Utf8JsonReader reader)
        {
            List<Directive> result = [];
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    throw new ConfigException("expected a directive object", At(ref reader));
                }

                result.AddRange(Block(ref reader, null).Directives);
            }

            return new ConfigBlock(result);
        }

        public ConfigBlock Block(ref Utf8JsonReader reader, List<string>? blockArgs)
        {
            List<Directive> result = [];
            HashSet<string> names = [with(StringComparer.Ordinal)];
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                SourceLocation location = At(ref reader);
                string name = reader.GetString()!;
                if (!names.Add(name))
                {
                    throw new ConfigException($"duplicate JSON key \"{name}\"; use $directives for repeated entries", location);
                }

                _ = reader.Read();
                if (name == "$args" && blockArgs is not null)
                {
                    Arguments(ref reader, blockArgs);
                    continue;
                }

                if (name == "$directives" && reader.TokenType == JsonTokenType.StartArray)
                {
                    result.AddRange(Sequence(ref reader).Directives);
                    continue;
                }

                List<string> args = [];
                ConfigBlock? child = null;
                if (reader.TokenType == JsonTokenType.StartObject)
                {
                    child = Block(ref reader, args);
                }
                else
                {
                    Arguments(ref reader, args);
                }

                result.Add(new Directive(name, [.. args], new bool[args.Count], child, location));
            }

            return new ConfigBlock(result);
        }

        private void Arguments(ref Utf8JsonReader reader, List<string> args)
        {
            if (reader.TokenType != JsonTokenType.StartArray)
            {
                args.Add(Scalar(ref reader));
                return;
            }

            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                args.Add(Scalar(ref reader));
            }
        }

        private string Scalar(ref Utf8JsonReader reader)
        {
            return reader.TokenType switch
            {
                JsonTokenType.String => reader.GetString()!,
                JsonTokenType.Number => Encoding.UTF8.GetString(reader.ValueSpan),
                JsonTokenType.True => "on",
                JsonTokenType.False => "off",
                _ => throw new ConfigException("expected a string, number or boolean argument", At(ref reader)),
            };
        }
    }
}

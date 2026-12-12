namespace NginxSharp.Cli;

/// <summary>Command line in nginx syntax: <c>[-?hvVtTq] [-s signal] [-p prefix] [-e filename] [-c filename] [-g directives]</c>.</summary>
internal sealed record CommandLine
{
    public bool Help { get; private set; }

    public bool Version { get; private set; }

    public bool VersionDetails { get; private set; }

    public bool Test { get; private set; }

    public bool Dump { get; private set; }

    public bool Quiet { get; private set; }

    public string? Signal { get; private set; }

    public string? Prefix { get; private set; }

    public string? ErrorLog { get; private set; }

    public string? ConfigFile { get; private set; }

    public string? GlobalDirectives { get; private set; }

    public static CommandLine Parse(string[] args)
    {
        var cmd = new CommandLine();
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg.Length < 2 || arg[0] != '-')
            {
                throw new ArgumentException($"invalid option: \"{arg}\"");
            }

            for (int j = 1; j < arg.Length; j++)
            {
                char c = arg[j];
                switch (c)
                {
                    case '?' or 'h':
                        cmd.Help = true;
                        break;
                    case 'v':
                        cmd.Version = true;
                        break;
                    case 'V':
                        cmd.Version = true;
                        cmd.VersionDetails = true;
                        break;
                    case 't':
                        cmd.Test = true;
                        break;
                    case 'T':
                        cmd.Test = true;
                        cmd.Dump = true;
                        break;
                    case 'q':
                        cmd.Quiet = true;
                        break;
                    case 's' or 'p' or 'e' or 'c' or 'g':
                        string value;
                        if (j + 1 < arg.Length)
                        {
                            value = arg[(j + 1)..];
                        }
                        else if (i + 1 < args.Length)
                        {
                            value = args[++i];
                        }
                        else
                        {
                            throw new ArgumentException($"option \"-{c}\" requires " + c switch
                            {
                                's' => "parameter",
                                'p' => "directory name",
                                'e' or 'c' => "file name",
                                _ => "parameter",
                            });
                        }

                        switch (c)
                        {
                            case 's':
                                cmd.Signal = value is "stop" or "quit" or "reopen" or "reload"
                                    ? value
                                    : throw new ArgumentException($"invalid option: \"-s {value}\"");
                                break;
                            case 'p':
                                cmd.Prefix = value;
                                break;
                            case 'e':
                                cmd.ErrorLog = value;
                                break;
                            case 'c':
                                cmd.ConfigFile = value;
                                break;
                            case 'g':
                                cmd.GlobalDirectives = value;
                                break;
                        }

                        j = arg.Length;
                        break;
                    default:
                        throw new ArgumentException($"invalid option: \"{arg[j..]}\"");
                }
            }
        }

        return cmd;
    }

    public const string Usage = """
        Usage: nginxsharp [-?hvVtTq] [-s signal] [-p prefix]
                          [-e filename] [-c filename] [-g directives]

        Options:
          -?,-h         : this help
          -v            : show version and exit
          -V            : show version and configure options then exit
          -t            : test configuration and exit
          -T            : test configuration, dump it and exit
          -q            : suppress non-error messages during configuration testing
          -s signal     : send signal to a master process: stop, quit, reopen, reload
          -p prefix     : set prefix path (default: /etc/nginxsharp on Linux, current directory on Windows)
          -e filename   : set error log file (default: logs/error.log)
          -c filename   : set configuration file (default: nginxsharp.conf on Linux, conf/nginxsharp.conf otherwise)
          -g directives : set global directives out of configuration file

        """;
}

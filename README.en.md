# NginxSharp

[![CI](https://github.com/joesdu/NginxSharp/actions/workflows/ci.yml/badge.svg)](https://github.com/joesdu/NginxSharp/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)

NginxSharp is a web server written in .NET 11 and C# 15 that understands nginx-style configuration. It is intended for environments where native nginx cannot be installed, for pure-.NET deployments, and for reusing existing `nginx.conf` files on Windows or Linux.

> This is an early development release (0.1.4). Cleartext HTTP/2 prior knowledge is supported; HTTP/3 requires TLS, QUIC, and platform support. It is not a drop-in replacement for nginx. Compatibility is defined by the covered tests and `docs/COMPATIBILITY.md`.

[中文 README](README.md) · [Architecture](docs/ARCHITECTURE.md) · [Operations manual](docs/OPERATIONS.md) · [Compatibility matrix](docs/COMPATIBILITY.md) · [Roadmap](docs/ROADMAP.md)

## Features

- nginx-style parsing, `include`, `-g`, configuration testing, and `-T` dumps
- `server_name`, exact/prefix/regex/named `location`, and nested location routing
- Static files with `root`, `alias`, `index`, `try_files`, autoindex, and cache-related headers
- `rewrite`, `return`, `set`, `if`, `error_page`, and internal redirects
- `allow`/`deny`, `auth_basic`, header filters, gzip, charset, and request-size limits
- `proxy_pass`, forwarded headers, timeouts, retries, WebSocket, upstream load balancing, DNS-resolved members, `unix:` upstreams, on-disk `proxy_cache`, and gRPC forwarding with retries
- TLS/SNI, HTTP/2, multiple listeners, reloads, mTLS, `limit_conn`/`limit_rate`, `stub_status`, stream TCP/UDP (with TLS and Unix sockets), logging, and a named-pipe control channel
- Unit tests and real Kestrel integration tests

`http` and `stream` support separate named `upstream` groups. FastCGI, uWSGI and layer 4 proxying support limited subsets. Unknown directives and unsupported critical policies such as `auth_request`, `scgi_pass` and some cache options fail configuration testing. Other compatibility directives may only warn or have no effect. Passing `-t` does not establish production parity. See the [operations manual](docs/OPERATIONS.md).

## Quick start

### Requirements

- .NET SDK `11.0.101` (pinned by `global.json`)
- Windows, Linux, or macOS; development and CI currently focus on Windows/Linux

### Build and test

```powershell
git clone https://github.com/joesdu/NginxSharp.git
cd NginxSharp
dotnet build
dotnet test
```

### Native AOT publish

Native AOT is supported with size-optimized publishing (Windows requires the Visual C++ Desktop Development toolchain):

```powershell
dotnet publish src/NginxSharp.Cli -c Release -p:PublishProfile=win-x64-aot -o artifacts/publish-aot
```

You can also pass `-r win-x64 -p:PublishAot=true -p:OptimizationPreference=Size` explicitly. Supported Native AOT targets are `linux-x64`, `linux-arm64`, `linux-musl-x64`, `linux-musl-arm64`, `win-x64`, `win-arm64`, `osx-x64`, and `osx-arm64`. Native AOT produces a single file without a .NET Runtime dependency. See the [operations manual](docs/OPERATIONS.md).

### JSON and JSONC configuration

For comments, use the [annotated JSONC example](conf/nginxsharp.jsonc) with `-c conf\nginxsharp.jsonc`.

From the repository root, run `dotnet run --project src\NginxSharp.Cli -- -p . -c conf\nginxsharp.json` and visit `http://127.0.0.1:8080/health`. See the [JSON example](conf/nginxsharp.json) and [format guide](docs/OPERATIONS.md).

### Run the default site

```powershell
dotnet run --project src/NginxSharp.Cli -- -p .
```

On Linux, the default configuration is `/etc/nginxsharp/nginxsharp.conf`; on Windows, it is `conf/nginxsharp.conf` under the process's current working directory. The default listener is port `80`. Non-administrator users should copy the configuration and choose an unprivileged port. You can also run the built executable:

```powershell
src/NginxSharp.Cli/bin/Debug/net11.0/nginxsharp.exe -p <prefix>
```

### Validate configuration

```powershell
nginxsharp -t
nginxsharp -T
nginxsharp -v
nginxsharp -V
```

See [docs/OPERATIONS.md](docs/OPERATIONS.md) for startup, reload, logging, TLS, reverse proxy, and troubleshooting procedures.

## Repository layout

- `src/NginxSharp.Configuration`: lexing, parsing, includes, directive registry, and validation
- `src/NginxSharp.Server`: compiler, routing, request pipeline, modules, logging, and hosting
- `src/NginxSharp.Cli`: nginx-style command line
- `tests/NginxSharp.Tests`: unit and integration tests
- `conf/`, `html/`: default configuration and sample site

## Mail proxy

See the [loopback example](conf/mail.example.conf) and [authentication requirements](docs/OPERATIONS.md). A separate authentication service and local mail backend are required. External listeners require implicit TLS.

## Contributing

Read [CONTRIBUTING.md](CONTRIBUTING.md) and the root [AGENTS.md](AGENTS.md) first. Bug reports should include a minimal configuration, the exact command, environment details, and relevant logs. Report security issues using [SECURITY.md](SECURITY.md).

## License

NginxSharp is released under the [MIT License](LICENSE).

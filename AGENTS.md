# AGENTS.md

NginxSharp: an nginx-config-compatible web server written in .NET 11 / C# 15. Design notes are in `docs/ARCHITECTURE.md`; the milestone plan is in `docs/ROADMAP.md`.

## Environment
- Windows dev machine. Run shell commands with **PowerShell**: the default bash points at a broken WSL install.
- SDK is pinned by `global.json` (11.0.101). `LangVersion` is 15, and C# 15 `union` types are used, e.g. `PhaseResult` and `RewriteInstruction`.
- `TreatWarningsAsErrors` and `AnalysisLevel=latest-recommended` are on, so every analyzer warning breaks the build.

## Commands
- Build: `dotnet build`
- Test: `dotnet test`. This uses Microsoft Testing Platform via `global.json` and xUnit v3. Filter with `dotnet test -- --filter-method "*Name*"`.
- Run: `src/NginxSharp.Cli/bin/Debug/net11.0/nginxsharp.exe -p <prefix>`. The prefix defaults to the executable's directory, so `conf/` and `html/` are copied next to it.
- Config test: `nginxsharp -t` / `-T`. Signals: `nginxsharp -s reload|stop|quit|reopen`, delivered over the named pipe `nginxsharp-<pid>`.
- Publish: `dotnet publish src/NginxSharp.Cli -c Release -o artifacts/publish`

## Layout
- `src/NginxSharp.Configuration`: lexer, parser, include expansion, directive registry (`Schema/DirectiveRegistry.cs`) and validator. Has no ASP.NET dependency.
- `src/NginxSharp.Server`: compiler (`Compilation/`), runtime model, routing, modules (rewrite, access, static, proxy, gzip, headers), logging, and hosting (Kestrel, reload, control channel).
- `src/NginxSharp.Cli`: nginx-style command line.
- `tests/NginxSharp.Tests`: unit tests plus integration tests that start a real Kestrel instance (`RunningServer`).

## Conventions
- New directive: register it in `DirectiveRegistry` with its contexts, argument count and support level, then read it in `ConfigCompiler*.cs` through `Scope`. `Scope` implements nginx's inheritance rule.
- Error messages follow nginx's wording (`unknown directive "x"`, `... is not allowed here`). Tests assert on them.
- Regexes must go through `NginxRegex.Create`, which returns a `PcreRegex`. It renumbers named groups the way PCRE does, so `$1`/`$2` match nginx.
- Test HTTP clients must set `UseProxy = false`: this machine has a system proxy configured.
- Source files use CRLF line endings (see `.gitattributes`).

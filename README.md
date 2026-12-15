# NginxSharp

[![CI](https://github.com/joesdu/NginxSharp/actions/workflows/ci.yml/badge.svg)](https://github.com/joesdu/NginxSharp/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)

NginxSharp 是一个使用 .NET 11 和 C# 15 编写、兼容 nginx 配置语法的 Web 服务器。它面向无法安装原生 nginx、需要纯 .NET 部署，或希望在 Windows 与 Linux 上复用现有 `nginx.conf` 的场景。

> 当前版本为早期开发版本（0.1.4）。支持明文 HTTP/2 prior knowledge；HTTP/3 需要 TLS、QUIC 和目标平台支持。兼容性以测试覆盖和 `docs/COMPATIBILITY.md` 为准，不承诺完全替代 nginx。

[English README](README.en.md) · [架构设计](docs/ARCHITECTURE.md) · [操作说明](docs/OPERATIONS.md) · [兼容性矩阵](docs/COMPATIBILITY.md) · [开发计划](docs/ROADMAP.md)

## 特性

- nginx 风格配置解析、`include`、`-g`、语法检查和 `-T` 配置输出
- `server_name`、精确/前缀/正则/named `location` 路由及嵌套匹配
- 静态文件、`root`、`alias`、`index`、`try_files`、自动目录索引、缓存相关响应头
- `rewrite`、`return`、`set`、`if`、`error_page` 和内部重定向
- `allow`/`deny`、`auth_basic`、请求头过滤、gzip、字符集和请求体大小限制
- `proxy_pass`、请求头转发、超时、重试、WebSocket、upstream 负载均衡、DNS 动态成员、`unix:` 上游、磁盘 `proxy_cache` 和带重试的 gRPC 转发
- TLS/SNI、HTTP/2、多监听、热重载、mTLS、`limit_conn`/`limit_rate`、`stub_status`、stream TCP/UDP（含 TLS 和 Unix socket）、日志和命名管道控制通道
- 单元测试与真实 Kestrel 集成测试

`http` 和 `stream` 各自支持命名 `upstream` 组。FastCGI、uWSGI 和四层代理仅支持部分功能。未知指令和不支持的关键策略（如 `auth_request`、`scgi_pass` 和部分缓存策略）会使配置检查失败；其他兼容指令可能仅告警或不生效。`-t` 成功不等于可直接接管生产流量，详见[操作说明](docs/OPERATIONS.md)。

## 快速开始

### 环境要求

- .NET SDK `11.0.101`（版本由 `global.json` 固定）
- Windows、Linux 或 macOS；当前仓库开发与 CI 以 Windows/Linux 为主

### 构建和测试

```powershell
git clone https://github.com/joesdu/NginxSharp.git
cd NginxSharp
dotnet build
dotnet test
```

### Native AOT 发布

Native AOT 已支持体积优先发布（需要 Windows 上的 Visual C++ Desktop Development 工具链）：

```powershell
dotnet publish src/NginxSharp.Cli -c Release -p:PublishProfile=win-x64-aot -o artifacts/publish-aot
```

也可以显式指定参数：`-r win-x64 -p:PublishAot=true -p:OptimizationPreference=Size`。Native AOT 目标包括 `linux-x64`、`linux-arm64`、`linux-musl-x64`、`linux-musl-arm64`、`win-x64`、`win-arm64`、`osx-x64` 和 `osx-arm64`。它会生成不依赖 .NET Runtime 的单文件；详见 [操作说明](docs/OPERATIONS.md)。

### JSON 和 JSONC 配置

需要注释时，请使用[带注释的 JSONC 样例](conf/nginxsharp.jsonc)，启动参数改为 `-c conf\nginxsharp.jsonc`。

从仓库根目录运行 `dotnet run --project src\NginxSharp.Cli -- -p . -c conf\nginxsharp.json`，访问 `http://127.0.0.1:8080/health`。参见 [JSON 样例](conf/nginxsharp.json) 和 [配置规则](docs/OPERATIONS.md)。

### 启动默认站点

```powershell
dotnet run --project src/NginxSharp.Cli -- -p .
```

Linux 默认配置路径为 `/etc/nginxsharp/nginxsharp.conf`，Windows 默认使用程序启动时当前目录下的 `conf/nginxsharp.conf`；默认监听 `80` 端口。非管理员用户可复制配置并改用高位端口。也可以运行已构建的可执行文件：

```powershell
src/NginxSharp.Cli/bin/Debug/net11.0/nginxsharp.exe -p <prefix>
```

### 检查配置

```powershell
nginxsharp -t
nginxsharp -T
nginxsharp -v
nginxsharp -V
```

完整的启动、重载、日志、TLS、反向代理和故障排查说明见 [docs/OPERATIONS.md](docs/OPERATIONS.md)。

## 项目结构

- `src/NginxSharp.Configuration`：词法分析、解析、include、指令注册与校验
- `src/NginxSharp.Server`：编译器、路由、请求管线、模块、日志和宿主
- `src/NginxSharp.Cli`：nginx 风格命令行
- `tests/NginxSharp.Tests`：单元和集成测试
- `conf/`、`html/`：默认配置与示例站点

## 邮件代理

参见[回环邮件代理示例](conf/mail.example.conf)与[认证服务要求](docs/OPERATIONS.md)。需要独立认证服务和本机邮件后端；外部监听要求隐式 TLS。

## 参与贡献

请先阅读 [CONTRIBUTING.md](CONTRIBUTING.md) 和仓库根目录的 [AGENTS.md](AGENTS.md)。提交问题前请附上最小配置、完整命令、运行环境和相关日志；安全问题请按 [SECURITY.md](SECURITY.md) 的流程报告。

## 许可证

本项目使用 [MIT License](LICENSE)。

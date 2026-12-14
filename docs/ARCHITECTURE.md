# NginxSharp 架构设计

NginxSharp 是用 .NET 11 / C# 15 写的 Web 服务器，兼容 nginx 配置。目标是在跑不了 nginx 的服务器上（受限的 Windows 主机、没有包管理器的容器、不允许装原生二进制的环境），**直接拿现有的 `nginx.conf` 来用**，提供静态站点、反向代理、负载均衡、TLS 终止和重写等常用能力。

## 1. 设计原则

| 原则 | 说明 |
| --- | --- |
| 配置兼容优先 | 词法、语法、`include`、继承规则、location 和 server_name 匹配都按 nginx 的语义实现，错误信息也沿用 nginx 的格式（`nginxsharp: [emerg] ... in file:line`）。 |
| 能用平台的就不自己造 | HTTP/1.1、HTTP/2、TLS 用 Kestrel，上游连接池用 `SocketsHttpHandler`。只有 nginx 特有的语义（阶段、变量、匹配规则）自己实现。 |
| 编译后再执行 | 配置在加载时一次性“编译”成不可变的运行时模型（预编译正则、变量求值器、匹配表），请求路径上不再解析字符串。 |
| 原子热重载 | 新配置先完整校验，通过后整体原子替换。校验失败就保留旧配置，与 nginx `-s reload` 的行为一致。 |
| 明确兼容性边界 | 未知指令与不能安全忽略的策略报错；其他未实现指令可能告警或仅兼容语法。 |

## 2. 解决方案结构

```
NginxSharp.slnx
├─ Directory.Build.props          # net11.0 / LangVersion 15 / Nullable / 警告即错误
├─ Directory.Packages.props       # 中央包版本管理
├─ src/
│  ├─ NginxSharp.Configuration/   # 纯配置层，不依赖 ASP.NET
│  │   ├─ Syntax/                 # Lexer、Parser、AST（ConfigBlock / Directive）
│  │   ├─ Includes/               # include 展开（支持通配符）
│  │   ├─ Schema/                 # 指令注册表：上下文、参数个数、是否已实现
│  │   └─ ConfigDumper            # -T 输出
│  ├─ NginxSharp.Server/          # 运行时（引用 Microsoft.AspNetCore.App）
│  │   ├─ Model/                  # 编译后的 HttpConfig / ServerConfig / LocationConfig / Upstream
│  │   ├─ Variables/              # 变量表、复合值（"$scheme://$host$uri"）
│  │   ├─ Routing/                # server_name 选择、location 匹配
│  │   ├─ Pipeline/               # 请求上下文与阶段调度
│  │   ├─ Modules/                # rewrite / access / auth_basic / static / proxy / headers / gzip / log
│  │   ├─ Upstreams/              # 负载均衡、被动健康检查
│  │   ├─ Logging/                # error_log、access_log
│  │   ├─ Mail/                   # POP3 / IMAP / SMTP 代理与 auth_http
│  │   └─ Hosting/                # Kestrel 监听、TLS SNI、热重载、控制通道
│  └─ NginxSharp.Cli/             # 可执行文件 nginxsharp（兼容 nginx 的命令行参数）
├─ tests/NginxSharp.Tests/        # MSTest：解析、匹配、变量、端到端 HTTP
├─ conf/                          # nginxsharp.conf、mime.types 默认配置
└─ html/                          # index.html、50x.html
```

依赖方向：`Cli → Server → Configuration`，单向依赖，没有循环。

## 3. 配置层（NginxSharp.Configuration）

`IConfigFormat` 将外部文本转换成统一的 `ConfigBlock` 指令树；`ConfigLoader` 负责文件读取、include 展开、源文件追踪、校验和诊断。每个文件先匹配调用方注册的适配器，再由 `JsonConfigFormat` 处理 `.json` 和 `.jsonc`，其余文件使用 `NginxConfigFormat`。`Utf8JsonReader` 直接构建指令树，仅对 `.jsonc` 跳过注释，不拼接 nginx 文本，也不依赖反射序列化。

格式适配器的边界：

- 不直接编译运行时配置，也不绕过 `ConfigValidator`；
- 返回与 nginx 解析器相同的 `ConfigBlock`、`Directive` 和 `SourceLocation` 模型；
- 由加载器统一处理 include、全局 `-g` 指令、源文件清单和错误生命周期；
- 新格式应在配置项目中提供适配器测试，并验证 `-t`、`-T` 和热重载仍使用同一条管线。

### 3.1 词法与语法
- **Lexer**：处理 `#` 注释、单双引号字符串（支持 `\"`、`\\`、`\n`、`\t` 转义）、`${var}`、`{ } ;` 分隔符，每个 token 都记录文件名和行号。
- **Parser**：生成 `ConfigBlock`（指令列表）和 `Directive(Name, Args, Block?, Location)`，块指令与简单指令共用同一个节点类型。
- **include**：在解析阶段原地展开。相对路径按主配置文件所在目录（conf prefix）解析，支持 `*` 通配，匹配结果按文件名排序，并检测循环 include。
- **`-g` 全局指令**：作为一段额外配置文本解析，追加到 main 上下文。

### 3.2 指令注册表（Schema）
每条指令登记：允许的上下文（`main`、`events`、`http`、`server`、`location`、`if`、`upstream`、`limit_except` 等）、参数个数约束（`NoArgs`、`Take1`、`Take12`、`OneMore` ...）、是否块指令、实现状态（`Implemented` / `Ignored`）。
校验器遍历 AST，输出与 nginx 一致的错误：
```
nginxsharp: [emerg] unknown directive "foo" in G:\site\conf\nginx.conf:12
nginxsharp: [emerg] "proxy_pass" directive is not allowed here in ...:30
nginxsharp: [emerg] invalid number of arguments in "listen" directive in ...:8
```

## 4. 运行时模型（编译期）

`ConfigCompiler` 把 AST 编译成**不可变**的 `RuntimeConfig`：

```
RuntimeConfig
├─ MainConfig      (pid, error_log, worker_* 只做兼容记录)
└─ HttpConfig
    ├─ MimeTypes, LogFormats, Maps, Upstreams
    └─ ListenGroups  ← 按 (地址, 端口) 分组
        └─ ServerConfig[]  (server_name 表 + default_server)
            ├─ ServerRewrite 指令序列
            └─ LocationTree
                ├─ Exact     : Dictionary<string, LocationConfig>
                ├─ Prefix    : 按长度降序（含 ^~ 标记），可嵌套
                ├─ Regex     : 按配置顺序（~ / ~*）
                └─ Named     : @name
```

**继承规则**：直接按 nginx 的语义实现。从当前层向外逐层查找，用最近一层的定义；数组类指令（`add_header`、`proxy_set_header`、`error_page`、`allow/deny` ...）只要当前层定义了**任意一条**，就完全不继承上层。所以只需要一个通用的 `DirectiveScope` 链，编译 location 时生成强类型设置对象（`ProxySettings`、`StaticSettings` 等），请求时不再查找。

**C# 15 的使用**：
- `union` 类型表示处理结果和指令值，例如 `union PhaseResult(Continue, Finished, InternalRedirect, ...)`，再用 switch 做穷举匹配；
- 集合表达式 `with(...)` 参数预设容量，例如 `[with(capacity: n), ..]`；
- `field` 关键字、扩展成员（C# 14）用来减少样板代码。

## 5. 请求处理管线

对应 nginx 的 phase 模型：

```
Kestrel ──► Dispatcher
            1. SERVER_SELECT   监听地址 + Host/SNI → ServerConfig
            2. SERVER_REWRITE  server 级 set / rewrite / return / if
            3. FIND_CONFIG     location 匹配 ◄───────────┐
            4. REWRITE         location 级 rewrite 指令   │ URI 改变（最多 10 次）
               └─ rewrite ... last ─────────────────────┘
            5. ACCESS          allow/deny、auth_basic、satisfy
            6. TRY_FILES       try_files（可内部跳转到 @named 或 =code）
            7. CONTENT         return │ proxy_pass │ static/index/autoindex
            8. FILTER          add_header、expires、gzip、charset
            9. LOG             access_log（log_format 变量）
```

- **error_page**：内容阶段产生错误码时，按 `error_page` 做内部跳转（支持 `=code`、`@named`、外部 URL 时 302）。
- **if**：条件为真时执行块内的 rewrite 类指令。如果块里还有其他指令（例如 `proxy_pass`），就切换到 if 块对应的匿名 location 配置（与 nginx 的 “if is evil” 行为一致）。
- **变量**：`VariableRegistry` 提供内置变量（`$host`、`$uri`、`$args`、`$arg_*`、`$http_*`、`$cookie_*`、`$sent_http_*`、`$remote_addr`、`$status`、`$request_time`、`$upstream_*` ...），加上 `set`、`map` 定义的变量和正则捕获（`$1..$9`、命名捕获）。`ComplexValue` 在编译期把字符串拆成“字面量 + 变量引用”片段。

## 6. 反向代理与上游

- 每个上游一个 `SocketsHttpHandler`（连接池、keepalive），按 `proxy_connect_timeout`、`proxy_read_timeout` 控制超时。
- `proxy_pass` 的 URI 替换规则与 nginx 一致：带 URI 时替换掉 location 前缀，不带 URI 时原样传递；`proxy_pass` 里有变量时整体按变量求值。
- 默认请求头与 nginx 一致：`Host: $proxy_host`、`Connection: close`。用 `proxy_set_header` 覆盖，值为空字符串就删除该头。
- **WebSocket / Upgrade**：上游返回 101 时，双向拷贝原始流。
- **负载均衡**：平滑加权轮询（nginx 同款算法）、`least_conn`、`ip_hash`、`hash $key [consistent]`、`backup`、`down`。
- **被动健康检查**：`max_fails` / `fail_timeout`，配合 `proxy_next_upstream`（error / timeout / http_5xx）做重试。
- `proxy_redirect default`、`proxy_hide_header`、`proxy_pass_header`、`X-Forwarded-*` 变量支持。

## 7. 宿主与生命周期

- **监听**：每个 `listen` 对应一个 Kestrel endpoint（`ssl`、`http2`、`default_server`、`[::]:80`、`unix:` 在支持的平台上可用）。
- **TLS**：`ssl_certificate` / `ssl_certificate_key` 读取 PEM，通过 `ServerCertificateSelector` 按 SNI 选证书；`ssl_protocols` 映射到 `SslProtocols`。
- **热重载**：新配置先完整编译和校验，失败就保留旧配置并写日志。监听集合没变时，只原子替换 `RuntimeConfig`（证书也跟着生效）；监听集合变了，就新建 Kestrel 实例接管后再优雅关停旧实例。
- **控制通道**：`-s reload|stop|quit|reopen` 先读 pid 文件，再通过命名管道 `nginxsharp-<pid>` 发命令。Windows 和 Linux 都能用（.NET 命名管道在 Unix 上基于 UDS）。Unix 上还额外响应 `SIGHUP`（reload）和 `SIGTERM`、`SIGQUIT`。
- **日志**：`error_log` 格式与 nginx 一致（`2026/12/12 10:00:00 [error] 1234#0: *5 ...`），`access_log` 带缓冲写入，`reopen` 时重新打开文件（方便日志轮转）。
- **服务生命周期**：CLI 在 Windows Service 或 systemd 环境中自动切换到 Generic Host 生命周期，并将 `NginxHost` 作为 `IHostedService` 托管；配置加载、pid 文件、命名管道控制和优雅停止仍走同一条 hosting 管线。直接在终端启动时保持现有控制台和 POSIX signal 行为。

## 8. 命令行（与 nginx 一致）

```
nginxsharp [-?hvVtTq] [-s signal] [-p prefix] [-e filename] [-c filename] [-g directives]
```

## 9. 兼容性边界

实际支持级别、NoOp 指令、未实现模块和变量限制维护在 [`docs/COMPATIBILITY.md`](COMPATIBILITY.md)。架构文档只描述已存在的执行管线，不把兼容性接受误认为运行时实现。

## 10. 测试策略

- **单元测试**：Lexer、Parser、include、Schema 校验、继承规则、location 和 server_name 匹配（用 nginx 文档中的示例做对照）、变量求值、负载均衡算法。
- **集成测试**：在随机端口启动真实 Kestrel，验证静态文件、`try_files`、`rewrite`、`return`、`error_page`、反向代理（启一个本地上游）、gzip、`add_header` 继承。

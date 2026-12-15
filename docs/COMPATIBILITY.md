# NginxSharp 兼容性矩阵

本文档描述当前 `v0.1.5` 的实际支持边界。`-t` 通过只表示配置可被解析和编译，不表示所有 nginx 行为均已实现。

## 支持级别

| 级别 | 含义 |
| --- | --- |
| 已实现 | 有运行时实现，并有单元或集成测试覆盖。 |
| 部分实现 | 只覆盖明确限制的子集；限制必须先阅读操作说明。 |
| NoOp | 为兼容现有配置而接受，但在 NginxSharp 中不改变行为。 |
| 不支持 | 会产生警告或拒绝配置；不能依赖其 nginx 语义。 |

## 功能矩阵

| 功能 | 状态 | 说明 |
| --- | --- | --- |
| 配置解析、include、`-g`、`-T`、Schema 校验 | 已实现 | nginx 语法与 JSON/JSONC 适配器共用编译管线。 |
| server/location 路由 | 已实现 | 精确、前缀、正则、named、嵌套和 `default_server`。 |
| 静态文件 | 已实现 | `root`、`alias`、`index`、`try_files`、autoindex、Range、ETag。 |
| rewrite/access/auth_basic | 已实现 | 覆盖常用 rewrite 条件、allow/deny、htpasswd 和 satisfy。 |
| 反向代理/upstream | 已实现 | URI 替换、头部、超时、WebSocket、重试、负载均衡和 `unix:` 上游（`proxy_pass http://unix:/path:/uri`、`server unix:/path`）。 |
| upstream `resolve` | 部分实现 | `resolver`（http、stream 或 upstream 块）配合 `server name:port resolve`：内置 A/AAAA 解析（UDP，截断时改用 TCP），按 TTL 或 `valid=` 刷新，`ipv6=off` 只查 A。地址不变的节点保留失败状态；解析失败时保留上次地址。不支持 SRV（`service=`）；其他主机名仍由系统解析。 |
| HTTP/2、TLS、SNI | 已实现 | h2c prior knowledge、TLS HTTP/2 和 SNI。 |
| TLS session/cipher controls | 部分实现 | `ssl_session_cache` 的 `off`、`none`、`builtin[:size]`、`shared:name:size` 映射到平台进程内缓存（单进程下 `shared` 与 `builtin` 等价，容量由 TLS 提供方管理）。`ssl_session_timeout` 不短于平台会话寿命时保留恢复，否则告警并禁用恢复。`ssl_ciphers` 按 OpenSSL 规则求值：Linux 应用为有序 `CipherSuitesPolicy`；Windows 校验系统启用的 TLS 1.2 套件都被允许，否则拒绝加载。`ssl_prefer_server_ciphers on` 和精确会话寿命不支持。 |
| HTTP/3/QUIC | 部分实现 | 通过 `listen ... quic`；Windows 包含 OpenSSL-backed MsQuic，Linux 使用平台 OpenSSL MsQuic；仍需要 TLS 1.3、QUIC 库和平台支持。`http3 off` 的 server 对 HTTP/3 请求返回 421，全部关闭时不打开该 QUIC 监听（nginx 在握手阶段拒绝）。`quic_retry` 是 MsQuic 进程级设置，任一 server 开启即作用于全部 QUIC 监听。 |
| 邮件代理 | 部分实现 | POP3、IMAP、SMTP 代理和 auth_http；不提供邮箱存储或 STARTTLS/STLS。 |
| `proxy_buffering` / `proxy_request_buffering` | 部分实现 | 开关有效；`proxy_buffer_size` / `proxy_buffers` 限制响应内存阈值（最多 64 KiB），`proxy_max_temp_file_size` 限制响应暂存前缀（最多 1 MiB，0 禁止落盘），`proxy_temp_path` 仅支持单个静态目录。请求体缓冲独立。 |
| `proxy_cache` | 部分实现 | `proxy_cache_path` 磁盘缓存（`levels`、原子写入、启动加载、`max_size` LRU、`inactive`），仅公开 GET、200、定长响应。缓存策略不变时跨重载和重启保留。支持 `proxy_cache_lock`、`proxy_cache_use_stale`、`proxy_cache_revalidate`、`proxy_cache_background_update` 和响应的 `stale-while-revalidate` / `stale-if-error` / `must-revalidate`。不支持 `proxy_cache_min_uses`、`proxy_cache_methods`、`Vary` 和 `min_free`；loader/manager 调优参数告警后忽略。 |
| `limit_req` | 已实现 | 进程内区域、burst、delay、dry-run；同名且定义不变的 zone 跨重载继承 debt。 |
| `real_ip`、PROXY protocol、`geo` | 已实现 | 支持 IPv4/IPv6 CIDR、递归 real IP 和 PROXY v1/v2。 |
| `limit_conn` / `limit_rate` | 已实现 | 进程内连接计数和响应限速；同名且定义不变的 `limit_conn_zone` 跨重载继承活跃计数，响应限速按请求继续生效。 |
| mTLS | 部分实现 | 支持 `ssl_client_certificate`、`ssl_verify_client` 和验证深度；证书吊销检查尚未实现。 |
| `stub_status` / Prometheus 指标 | 部分实现 | `stub_status` 与显式 `prometheus_metrics` 均为进程内统计；不支持完整 nginx 状态集或多进程聚合。 |
| 主动 upstream 健康检查 | 部分实现 | 支持 `health_check interval=... timeout=... uri=... status=...`；仅 HTTP 健康探测，状态为进程内。 |
| FastCGI / uWSGI | 部分实现 | `fastcgi_pass` / `uwsgi_pass` 支持 TCP、`unix:` 和 HTTP 命名组，显式 `*_param` 和 `*_connect_timeout` / `*_send_timeout` / `*_read_timeout`。请求体先缓冲，`*_next_upstream` / `_tries` / `_timeout` 按 nginx 规则重试；响应头校验后流式转发，中途失败中断连接。`fastcgi_keep_conn on` 配合上游 `keepalive` 复用连接。有请求体时需要已知长度。uWSGI 只支持标准 WSGI 请求、以断开连接结束的响应。 |
| SCGI | 不支持 | `scgi_pass` 当前只被识别为不支持的配置，不建立 SCGI netstring 协议连接。 |
| gRPC | 部分实现 | 支持 HTTP/2 `grpc_pass`、请求头、响应 trailers、`grpc_connect_timeout` 和 `grpc_next_upstream` / `_tries` / `_timeout`。未建立连接或被 REFUSED_STREAM 拒绝的调用可切换；其他失败需 `non_idempotent`，请求体超过 64 KiB 后不再重放。不解析 gRPC 服务配置中的重试策略。 |
| `stream {}` TCP/UDP 代理 | 部分实现 | 固定目标、`unix:` 或独立命名 `upstream` 组（含 `resolve` 成员），支持加权轮询、`least_conn`、`backup`、`down`、`max_fails` 和 `fail_timeout`。`listen ... ssl` 终止 TLS，`proxy_ssl` 向上游发起 TLS。TCP 只在建连或上游 TLS 握手失败时切换，UDP 按报文选节点且不重发。不支持变量、`ssl_preread` 和 UDP 上的 TLS 或 Unix socket。 |
| `sub_filter`、`sub_filter_once`、`sub_filter_types`、SSI | 有限支持 | 支持有界的 UTF-8 `sub_filter` 和 `ssi echo`；不执行 SSI `exec`，也不包含文件。详见 [`FILTERS.md`](FILTERS.md)。 |
| Windows Service / systemd | 已实现 | 自动识别 Windows Service 和 systemd 生命周期；服务模式复用配置、pid、命名管道和优雅停止。安装步骤见操作说明。 |
| 增量热重载 | 不支持 | 当前配置成功后整体替换运行时模型。 |

## 明确的 NoOp 配置

以下类别只为兼容常见 nginx 配置而接受：worker/daemon 参数、sendfile 和 socket 调优、部分 HTTP/2 缓冲设置、文件打开缓存、哈希表大小、`proxy_busy_buffers_size` 和 `proxy_temp_file_write_size` 等。

`ssl_session_timeout` 不是 NoOp：短于平台会话寿命（Linux OpenSSL 300 秒，Windows Schannel `ServerCacheTime`，默认 10 小时）时告警并禁用 TCP TLS 会话恢复，而非设置精确过期时间。`ssl_session_cache` 的容量和 `shared:` zone 名会告警并由平台管理。

## 变量边界

常用请求、代理、TLS、日志变量已实现。以下变量目前是占位或简化值，不应作为生产策略依据：

- `$connection_requests` 固定为 `1`；
- `$request_body` 和 `$tcpinfo_rtt` 没有实际值；
- `$ssl_session_reused` 只反映是否为 HTTPS，不等同于 nginx 的会话复用结果。

新增指令或变量时，必须同时更新本矩阵、注册表、编译器、操作说明和测试。
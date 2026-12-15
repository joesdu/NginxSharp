# NginxSharp 兼容性矩阵

本文档描述当前 `v0.1.4` 的实际支持边界。`-t` 通过只表示配置可被解析和编译，不表示所有 nginx 行为均已实现。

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
| 反向代理/upstream | 已实现 | URI 替换、头部、超时、WebSocket、重试和负载均衡。 |
| HTTP/2、TLS、SNI | 已实现 | h2c prior knowledge、TLS HTTP/2 和 SNI。 |
| TLS session/cipher controls | 部分实现 | `ssl_session_tickets`、`ssl_session_cache` 和 Linux/OpenSSL `ssl_ciphers` 可映射到 Kestrel；跨平台共享 session cache、可统一控制的 session timeout、完整 nginx cipher-string 解析和 TCP/QUIC session 互通均未实现。 |
| HTTP/3/QUIC | 部分实现 | 通过 `listen ... quic`；Windows 包含 OpenSSL-backed MsQuic，Linux 使用平台 OpenSSL MsQuic；仍需要 TLS 1.3、QUIC 库和平台支持。`http3`/`quic_retry` 指令本身不支持。 |
| 邮件代理 | 部分实现 | POP3、IMAP、SMTP 代理和 auth_http；不提供邮箱存储或 STARTTLS/STLS。 |
| `proxy_buffering` / `proxy_request_buffering` | 部分实现 | 开关有效；`proxy_buffer_size` / `proxy_buffers` 限制响应内存阈值（最多 64 KiB），`proxy_max_temp_file_size` 限制响应暂存前缀（最多 1 MiB，0 禁止落盘），`proxy_temp_path` 仅支持单个静态目录。请求体缓冲独立。 |
| `proxy_cache` | 部分实现 | 进程内内存缓存，仅公开 GET、200、定长响应；支持 `proxy_cache_lock` 和 `proxy_cache_lock_timeout`，重载清空，不提供磁盘持久化或后台更新。 |
| `limit_req` | 已实现 | 进程内区域、burst、delay、dry-run；同名且定义不变的 zone 跨重载继承 debt。 |
| `real_ip`、PROXY protocol、`geo` | 已实现 | 支持 IPv4/IPv6 CIDR、递归 real IP 和 PROXY v1/v2。 |
| `limit_conn` / `limit_rate` | 已实现 | 进程内连接计数和响应限速；同名且定义不变的 `limit_conn_zone` 跨重载继承活跃计数，响应限速按请求继续生效。 |
| mTLS | 部分实现 | 支持 `ssl_client_certificate`、`ssl_verify_client` 和验证深度；证书吊销检查尚未实现。 |
| `stub_status` / Prometheus 指标 | 部分实现 | `stub_status` 与显式 `prometheus_metrics` 均为进程内统计；不支持完整 nginx 状态集或多进程聚合。 |
| 主动 upstream 健康检查 | 部分实现 | 支持 `health_check interval=... timeout=... uri=... status=...`；仅 HTTP 健康探测，状态为进程内。 |
| FastCGI / uWSGI | 部分实现 | `fastcgi_pass` / `uwsgi_pass` 支持固定 TCP 地址或 HTTP 命名组，显式 `*_param`、`*_read_timeout`。有请求体时需要已知长度，响应上限 8 MiB。无 Unix socket、复用或重试。uWSGI 只支持标准 WSGI 请求、非分块且以断开连接结束的响应。 |
| SCGI | 不支持 | `scgi_pass` 当前只被识别为不支持的配置，不建立 SCGI netstring 协议连接。 |
| gRPC | 部分实现 | 支持 HTTP/2 `grpc_pass`、请求头和响应 trailers；不支持完整 gRPC 重试策略。 |
| `stream {}` TCP/UDP 代理 | 部分实现 | 固定目标或独立命名 `upstream` 组，支持加权轮询、`least_conn`、`backup`、`down`、`max_fails` 和 `fail_timeout`。TCP 只在建连失败时切换，UDP 按报文选节点且不重发。不支持变量、TLS、Unix socket 或动态成员。 |
| `sub_filter`、`sub_filter_once`、`sub_filter_types`、SSI | 有限支持 | 支持有界的 UTF-8 `sub_filter` 和 `ssi echo`；不执行 SSI `exec`，也不包含文件。详见 [`FILTERS.md`](FILTERS.md)。 |
| Windows Service / systemd | 已实现 | 自动识别 Windows Service 和 systemd 生命周期；服务模式复用配置、pid、命名管道和优雅停止。安装步骤见操作说明。 |
| 增量热重载 | 不支持 | 当前配置成功后整体替换运行时模型。 |

## 明确的 NoOp 配置

以下类别只为兼容常见 nginx 配置而接受：worker/daemon 参数、sendfile 和 socket 调优、部分 HTTP/2 缓冲设置、文件打开缓存、哈希表大小、`proxy_busy_buffers_size` 和 `proxy_temp_file_write_size` 等。

`ssl_session_timeout` 不是 NoOp：显式设置时会告警并禁用 TCP TLS 会话恢复，而非设置精确过期时间。`ssl_session_cache` 仅接受 `off`、`none`、`builtin`；共享或指定容量的缓存会导致配置检查失败。

## 变量边界

常用请求、代理、TLS、日志变量已实现。以下变量目前是占位或简化值，不应作为生产策略依据：

- `$connection_requests` 固定为 `1`；
- `$request_body` 和 `$tcpinfo_rtt` 没有实际值；
- `$ssl_session_reused` 只反映是否为 HTTPS，不等同于 nginx 的会话复用结果。

新增指令或变量时，必须同时更新本矩阵、注册表、编译器、操作说明和测试。
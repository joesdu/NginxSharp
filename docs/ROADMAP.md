# NginxSharp 开发计划

## 里程碑

### M1：可运行的核心（本次交付）
- [x] 解决方案骨架、构建规范、中央包管理
- [x] 配置层：Lexer / Parser / include / `-g` / Schema 校验 / `-T` 输出
- [x] 运行时模型：继承规则、变量、`map`、`set`、mime types
- [x] 路由：server_name（精确 / 通配 / 正则 / default_server）、location（`=` / `^~` / 前缀 / `~` / `~*` / `@` / 嵌套）
- [x] rewrite 模块：`rewrite`（last / break / redirect / permanent）、`return`、`set`、`if`（含 `-f -d -e -x`、`~ ~* = !=`）、`break`
- [x] access：`allow` / `deny`、`auth_basic`（htpasswd：`{PLAIN}`、`{SHA}`、`$apr1$`、`{SSHA}`）、`satisfy`
- [x] 静态文件：`root` / `alias` / `index` / `try_files` / `autoindex` / ETag / Last-Modified / Range / `If-Modified-Since`
- [x] `error_page`、`internal`、`add_header [always]`、`expires`、`gzip*`、`client_max_body_size`、`server_tokens`、`default_type`、`charset`
- [x] 反向代理：`proxy_pass`（URI 替换）、`proxy_set_header`、`proxy_hide_header`、`proxy_pass_header`、超时、`proxy_redirect`、`proxy_next_upstream`、WebSocket
- [x] upstream：加权轮询、`least_conn`、`ip_hash`、`hash`、`backup`、`down`、`max_fails` / `fail_timeout`
- [x] 宿主：多监听、TLS + SNI、HTTP/2、热重载、命名管道控制通道、pid 文件
- [x] CLI：`-v -V -t -T -q -c -p -e -g -s`
- [x] 日志：`error_log`（级别）、`access_log` / `log_format`（含 `off`、缓冲、`reopen`）
- [x] 邮件代理：POP3 / IMAP / SMTP、`auth_http`、隐式 TLS（不含邮箱存储和 STARTTLS/STLS）

### M2：生产强化
- [x] `limit_req`（进程内区域、突发、延迟与 dry run）
- [x] `limit_conn` / `limit_rate`（进程内连接计数与响应限速）
- [x] 跨重载限流状态（按 zone 定义继承；定义变化时重置）
- [x] `real_ip`、PROXY protocol、`geo` CIDR 匹配
- [x] `proxy_buffering`、`proxy_request_buffering` 开关
- [x] 代理响应缓冲：内存阈值、临时文件上限和目录（非完整 nginx 缓冲调度）
- [x] `ssl_client_certificate`（mTLS，证书链验证）
- [x] TCP TLS：映射 `ssl_session_tickets`、`ssl_session_cache off|none|builtin` 和 Linux/OpenSSL 上的显式 `ssl_ciphers` 子集。
- [ ] 跨平台共享 TLS session cache 和精确过期时间：`SslStream` 不开放共享缓存、密钥管理和会话寿命接口。`shared:` 和指定容量的缓存拒绝加载；设置 `ssl_session_timeout` 会告警并禁用恢复。MsQuic 只处理 QUIC，不能接管 TCP TLS。
- [ ] 完整 nginx cipher-string：Windows Schannel 不支持 `CipherSuitesPolicy`；Linux 目前只映射明确列出的套件，不能保证 OpenSSL 别名、排除和排序表达式的语义。
- [x] 作为 Windows 服务 / systemd 运行（`Microsoft.Extensions.Hosting.WindowsServices`）
- [x] 主动健康检查（有限 HTTP `health_check` 指令；状态为进程内）
- [x] 指标端点（有限 `stub_status` 与 Prometheus 文本输出）

### M3：扩展模块
- [x] `stream` TCP/UDP：固定目标或独立的命名 `upstream` 组，支持权重、`least_conn`、`backup`、`down`、被动失败记录和 TCP 建连失败切换。HTTP 命名组已在 M1 实现。
- [ ] 动态上游、四层 TLS 和 Unix socket：当前编译期固定成员，只建立明文 TCP/UDP 连接；动态解析需管理 DNS 失效和会话归属，TLS 和本地套接字还需独立的连接处理。
- [x] FastCGI responder 和 uWSGI 标准请求：固定 TCP 端点或 HTTP 命名组，显式参数、定长请求体、超时与有界响应解析。
- [ ] CGI 流式响应、连接复用和重试：当前每请求单连接，完整校验后才发送；流式转发需要处理半途失败，不能直接重放已发送的请求体。
- [x] `proxy_cache` / `proxy_cache_path`：有界进程内缓存，以及 `proxy_cache_lock` / `proxy_cache_lock_timeout` 同键回源控制。
- [ ] 磁盘持久化和跨重载复用：缓存按配置代次隔离，还需稳定的分区键、策略变更失效、原子写入和淘汰机制。
- [ ] 过期回退、重新验证和后台更新：当前过期即淘汰，缺少保留旧值的生命周期和独立于请求的刷新任务。
- [x] `grpc_pass`：HTTP/2 转发和响应 trailers。
- [ ] gRPC 重试：尚无法判断流式调用能否安全重放，避免重复执行非幂等操作。
- [x] 有界 UTF-8 `sub_filter` / `sub_filter_once` / `sub_filter_types` 与 SSI `echo`。出于安全考虑不执行 SSI `exec` 或读取包含文件。
- [x] HTTP/3：`listen ... quic`，依赖 Kestrel、TLS 1.3 和平台 MsQuic；Windows 使用 OpenSSL 版 MsQuic。
- [ ] `http3` / `quic_retry`：尚未实现按虚拟主机开关，现有 Kestrel 接口也不提供等价的 Retry 控制。

### M4：性能与运维
- [x] 基准测试工具链（PowerShell + k6 对比 nginx/Native AOT；结果不作为 CI 门禁）
- [ ] 热路径零分配优化与跨平台基线（尚未完成可重复的 Linux/Windows 基线及分配剖析）
- [x] Native AOT 发布（按需启用、体积优先）
- [ ] 评估静态正则源生成及动态配置正则的运行开销（尚未完成基准和源生成可行性评估）
- [ ] 配置差异热重载：只重建变化的 server（当前热重载仍整体编译并原子替换运行时模型）

## 兼容性策略
1. **勾选范围**：`[x]` 只表示该条目列出的能力已实现，不代表整个 nginx 模块完全兼容。`[ ]` 列出缺口和原因。
2. **兼容性边界**：未实现且不能安全忽略的策略拒绝加载；受限实现明确记录限制；仅兼容语法且可安全忽略的指令可能告警后忽略。完整状态见 [`docs/COMPATIBILITY.md`](COMPATIBILITY.md)。
3. **未知指令**：报 `[emerg]`，`-t` 失败，与 nginx 一致。

## 已知差异
- 单进程多线程模型，`worker_*` 系列指令只做兼容，不生效。
- 正则使用 .NET `Regex`（兼容 PCRE 常见语法，`(?P<name>)` 会自动转成 `(?<name>)`）。
- `if` 只支持 rewrite 模块指令加上常见的内容类指令。

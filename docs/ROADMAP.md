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
- [x] TCP TLS：映射 `ssl_session_tickets`、`ssl_session_cache` 和 `ssl_ciphers`（见下两项）。
- [x] TLS 会话缓存分级接受：单进程下 `shared:name:size` 与 `builtin[:size]` 都等价于平台进程内缓存（指定容量时告警）。`ssl_session_timeout` 不短于平台会话寿命（Linux OpenSSL 300 秒，Windows Schannel `ServerCacheTime`，默认 10 小时）时保留恢复，否则告警并禁用恢复。
- [ ] 精确会话寿命：`SslStream` 不开放会话寿命和票据密钥接口，比平台寿命更短的 `ssl_session_timeout` 只能以禁用恢复来保证不超期。
- [x] 完整 nginx cipher-string：内置 OpenSSL 规则求值器（别名、`!`/`-`/`+`、组合条件、`@STRENGTH`、`@SECLEVEL`），以 OpenSSL 4.1 差分测试校验。Linux 生成有序 `CipherSuitesPolicy`；Windows 不能按进程设置套件，改为校验系统已启用的 TLS 1.2 套件都在允许范围内，否则拒绝加载。
- [x] 作为 Windows 服务 / systemd 运行（`Microsoft.Extensions.Hosting.WindowsServices`）
- [x] 主动健康检查（有限 HTTP `health_check` 指令；状态为进程内）
- [x] 指标端点（有限 `stub_status` 与 Prometheus 文本输出）

### M3：扩展模块
- [x] `stream` TCP/UDP：固定目标或独立的命名 `upstream` 组，支持权重、`least_conn`、`backup`、`down`、被动失败记录和 TCP 建连失败切换。HTTP 命名组已在 M1 实现。
- [x] 动态上游：`resolver` 与 `server name:port resolve`（http 和 stream），内置 A/AAAA 解析，按 TTL 或 `valid=` 刷新；未变化的地址保留失败状态和活跃连接，解析失败时保留上次地址。不支持 SRV（`service=`）。
- [x] 四层 TLS 和 Unix socket：stream `listen ... ssl`（证书、协议、cipher、客户端证书、握手超时）、`proxy_ssl*` 上游 TLS（信任链、名称校验、SNI、客户端证书）；stream 和 HTTP 的 `unix:` 监听与上游（`proxy_pass http://unix:/path:/uri`、`fastcgi_pass unix:`、`server unix:`）。UDP 不支持 TLS 和 Unix socket。
- [x] FastCGI responder 和 uWSGI 标准请求：固定 TCP 端点或 HTTP 命名组，显式参数、定长请求体、超时与有界响应解析。
- [x] CGI 流式响应、连接复用和重试：请求体先缓冲以便重放，`*_next_upstream` / `_tries` / `_timeout` 按 nginx 规则切换（已发送的非幂等请求需 `non_idempotent`）。响应头校验后流式转发，中途失败中断客户端连接。`fastcgi_keep_conn on` 配合上游 `keepalive` 复用连接。
- [x] `proxy_cache` / `proxy_cache_path`：有界进程内缓存，以及 `proxy_cache_lock` / `proxy_cache_lock_timeout` 同键回源控制。
- [x] 磁盘持久化和跨重载复用：`proxy_cache_path` 写入磁盘（`levels`，临时文件加原子改名），启动时加载索引并清理残留；分区键是缓存策略的稳定哈希，定义不变时跨重载和重启保留，策略变化即失效；按 `max_size` LRU 和 `inactive` 淘汰。
- [x] 过期回退、重新验证和后台更新：`proxy_cache_use_stale`、`proxy_cache_revalidate`（条件请求，304 刷新原条目）、`proxy_cache_background_update`，以及响应中的 `stale-while-revalidate` / `stale-if-error` / `must-revalidate`。后台刷新有并发上限，随配置代次取消。
- [x] `grpc_pass`：HTTP/2 转发和响应 trailers。
- [x] gRPC 重试：`grpc_next_upstream` / `_tries` / `_timeout`。未建立连接或被 HTTP/2 REFUSED_STREAM 拒绝的调用一定未执行，可切换；其他失败按非幂等处理，需 `non_idempotent`。请求体超过 64 KiB 后不再重放。
- [x] 有界 UTF-8 `sub_filter` / `sub_filter_once` / `sub_filter_types` 与 SSI `echo`。出于安全考虑不执行 SSI `exec` 或读取包含文件。
- [x] HTTP/3：`listen ... quic`，依赖 Kestrel、TLS 1.3 和平台 MsQuic；Windows 使用 OpenSSL 版 MsQuic。
- [x] `http3` / `quic_retry`：`http3 off` 的 server 对 HTTP/3 请求返回 421（客户端改用 TCP），某个 QUIC 监听的所有 server 都关闭时不打开该监听。`quic_retry` 通过 MsQuic 进程级参数实现，任一 server 开启即作用于全部 QUIC 监听，混用时告警。

### M4：性能与运维
- [x] 基准测试工具链（PowerShell + k6 对比 nginx/Native AOT；结果不作为 CI 门禁）
- [x] 热路径零分配优化与跨平台基线（复杂变量值热路径避免中间字符串构造；`benchmarks/baseline.ps1` 记录 Windows/Linux/macOS 运行时元数据并运行分配基线）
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

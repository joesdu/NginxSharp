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
- [x] TLS provider mapping：`ssl_ciphers`（Linux/OpenSSL）、`ssl_session_tickets`、`ssl_session_cache`、`ssl_session_timeout`
- [ ] 跨平台共享 TLS session cache 与完整 nginx cipher-string 语法
- [x] 作为 Windows 服务 / systemd 运行（`Microsoft.Extensions.Hosting.WindowsServices`）
- [x] 主动健康检查（有限 HTTP `health_check` 指令；状态为进程内）
- [x] 指标端点（有限 `stub_status` 与 Prometheus 文本输出）

### M3：扩展模块
- [x] `proxy_cache` / `proxy_cache_path`（有限进程内内存缓存；磁盘缓存和完整 nginx 策略待完成）
- [ ] `fastcgi_pass`（PHP-FPM）、`uwsgi_pass`
- [x] `grpc_pass`（HTTP/2 gRPC 转发）
- [x] `stream {}`（固定上游 TCP/UDP 四层代理；不含变量、TLS、Unix socket 或动态 upstream）
- [x] 有界 `sub_filter` / `sub_filter_once` / `sub_filter_types` 与安全 SSI `echo`（不支持 `exec`、文件包含）
- [x] HTTP/3（`listen ... quic`，Kestrel QUIC；需要 TLS 与平台支持）

### M4：性能与运维
- [x] 基准测试工具链（PowerShell + k6 对比 nginx/Native AOT；结果不作为 CI 门禁）
- [ ] 热路径零分配优化与跨平台基线
- [x] Native AOT 发布（按需启用、体积优先）
- [ ] 评估静态正则源生成及动态配置正则的运行开销
- [ ] 配置差异热重载：只重建变化的 server

## 兼容性策略
1. **已实现**：行为与 nginx 文档一致，有测试覆盖。
2. **兼容性边界**：未实现的关键策略（如 `auth_request`、`limit_conn`、未支持的缓存策略）拒绝加载；其他兼容指令可能只告警或接受后不生效。完整状态见 [`docs/COMPATIBILITY.md`](COMPATIBILITY.md)。`proxy_cache` 当前仅支持有限进程内内存缓存，不提供磁盘持久化。
3. **未知指令**：报 `[emerg]`，`-t` 失败，与 nginx 一致。

## 已知差异
- 单进程多线程模型，`worker_*` 系列指令只做兼容，不生效。
- 正则使用 .NET `Regex`（兼容 PCRE 常见语法，`(?P<name>)` 会自动转成 `(?<name>)`）。
- `if` 只支持 rewrite 模块指令加上常见的内容类指令。

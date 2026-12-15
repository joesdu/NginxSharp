# NginxSharp 操作说明

本文档说明从构建、配置检查到运行维护的日常操作。命令示例使用 PowerShell；Linux/macOS 可将路径分隔符替换为 `/`，并使用生成的 `nginxsharp` 可执行文件。

## 1. 目录和 prefix

运行时 prefix 是配置、HTML、日志和 pid 文件的相对路径根目录。Linux 默认 prefix 为 `/etc/nginxsharp`，Windows 默认 prefix 为程序启动时的当前目录；也可通过 `-p` 或 `NGINXSHARP_PREFIX` 指定。Linux 默认配置文件为 prefix 下的 `nginxsharp.conf`，Windows 默认配置文件为 prefix 下的 `conf\nginxsharp.conf`。

```powershell
nginxsharp -p C:\sites\example -c conf\nginxsharp.conf
```

`-c` 相对于 prefix 解析；Linux 默认值是 `nginxsharp.conf`，Windows 默认值是 `conf\nginxsharp.conf`。因此 Linux 将 `/etc/nginxsharp/nginxsharp.conf` 作为默认配置，安装到该目录后可直接使用 `nginxsharp -t`、`nginxsharp -s reload` 等命令；默认静态文件目录由配置中的 `root` 决定。

### JSON 和 JSONC 配置

需要注释时使用 `-c conf\nginxsharp.jsonc`。`.jsonc` 允许 `//` 单行注释和 `/* ... */` 块注释，`.json` 保持严格格式。两种格式均不允许尾逗号。

在仓库根目录运行 `dotnet run --project src\NginxSharp.Cli -- -p . -c conf\nginxsharp.json -t`，去掉 `-t` 启动示例。访问 `http://127.0.0.1:8080/health` 返回 `ok`，首页使用 `html/index.html`。重载时沿用 `-p . -c conf\nginxsharp.json -s reload`。

- 主文件与每个 `include` 按扩展名独立选择格式，`.json` 和 `.jsonc` 不区分大小写。其他文件默认使用 nginx 语法。`-g` 仍使用 nginx 指令，`-T` 按加载顺序显示各文件原文（含注释）。
- 键是指令名，字符串为一个完整参数，不按空格拆分。数字保留文本形式，布尔值映射到 `on` / `off`，多个参数使用数组，无参指令用 `[]`。
- 对象表示块，`$args` 给出块参数，例如 `"location": {"$args": "/", "return": [200, "hello $host"]}`。重复的 `server`、`location`、`add_header` 等用 `$directives` 数组按顺序排列，文件顶层也可直接使用指令对象数组。禁止重复 JSON 键和 `null`。

## 2. 配置生命周期

修改配置后，先在目标 prefix 中检查：

```powershell
nginxsharp -p C:\sites\example -t
nginxsharp -p C:\sites\example -T > config-dump.txt
```

`-t` 只解析和校验，不监听端口；`-T` 额外输出展开 include 后的配置。检查通过后再重载运行中的进程：

```powershell
nginxsharp -p C:\sites\example -s reload
```

重载会先加载、校验并编译新配置；失败时旧配置继续服务。监听地址变化时，宿主会创建新的 Kestrel 实例后再切换。不要直接覆盖正在使用的证书或配置；建议先写临时文件，再原子替换。

## 3. 启动、停止和优雅退出

```powershell
nginxsharp -p C:\sites\example
nginxsharp -p C:\sites\example -s stop
nginxsharp -p C:\sites\example -s quit
nginxsharp -p C:\sites\example -s reopen
```

`stop` 立即停止，`quit` 等待请求优雅结束，`reopen` 重新打开日志文件。运行进程会在配置指定的位置写入 pid 文件，并通过 `nginxsharp-<pid>` 命名管道接收控制命令。请确保发送信号时使用同一个 prefix 和配置文件。

### 3.1 Windows Service

服务进程由 Windows Service Control Manager 启动时会自动使用 Windows Service 生命周期；直接在 PowerShell 中运行 `nginxsharp` 仍是普通控制台进程。先用目标 prefix 检查配置，再注册服务：

```powershell
nginxsharp.exe -p C:\sites\example -t
New-Service -Name NginxSharp -DisplayName NginxSharp -BinaryPathName '"C:\nginxsharp\nginxsharp.exe" -p C:\sites\example' -StartupType Automatic
Start-Service NginxSharp
```

服务停止会等待当前请求完成；配置重载仍使用同一个 prefix 和配置文件：`nginxsharp.exe -p C:\sites\example -s reload`。删除服务前先执行 `Stop-Service NginxSharp`，再执行 `sc.exe delete NginxSharp`。服务账号必须能读取配置、证书和静态文件，并能写入 `pid` 与日志目录。

### 3.2 systemd

将以下单元保存为 `/etc/systemd/system/nginxsharp.service`，按部署目录调整 `ExecStart` 和 `WorkingDirectory`：

```ini
[Unit]
Description=NginxSharp web server
After=network-online.target
Wants=network-online.target

[Service]
Type=notify
ExecStart=/opt/nginxsharp/nginxsharp -p /etc/nginxsharp
ExecReload=/opt/nginxsharp/nginxsharp -p /etc/nginxsharp -s reload
WorkingDirectory=/etc/nginxsharp
Restart=on-failure
TimeoutStopSec=120

[Install]
WantedBy=multi-user.target
```

```sh
/opt/nginxsharp/nginxsharp -p /etc/nginxsharp -t
sudo systemctl daemon-reload
sudo systemctl enable --now nginxsharp.service
sudo systemctl reload nginxsharp.service
sudo systemctl stop nginxsharp.service
```

systemd 启动时 NginxSharp 自动使用 systemd 生命周期并以优雅方式停止；日志仍由 `error_log` 控制，`journalctl -u nginxsharp.service` 可查看服务标准输出和错误。服务用户必须能读取配置、证书和静态文件，并能写入 `pid` 与日志目录。

## 4. 常用配置

最小静态站点：

```nginx
events {}
http {
    include mime.types;
    server {
        listen 8080;
        server_name localhost;
        root html;
        index index.html;
    }
}
```

反向代理示例：

```nginx
location /api/ {
    proxy_pass http://127.0.0.1:8081/;
    proxy_set_header Host $host;
    proxy_set_header X-Real-IP $remote_addr;
    proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
    proxy_set_header X-Forwarded-Proto $scheme;
}
```

配置相对路径按 nginx 配置文件所在目录（prefix 下的 `conf`）解析。生产环境应明确配置 `error_log`、`access_log`、`client_max_body_size`、TLS 证书和必要的访问控制。

### 自定义 Server 响应头

在 `http`、`server` 或 `location` 中设置 `server_tokens Apple;`，响应即为 `Server: Apple`。下层可覆盖上层；含空格的标识用引号，例如 `server_tokens "Apple Cloud";`。仅支持可打印 ASCII 文本。默认 `on` 和 `build` 显示产品及版本，`off` 只显示 `NginxSharp`。内置错误页和重定向页使用相同标识。`server_name` 仍用于域名匹配，不要再用 `add_header Server` 追加重复值。

执行 `nginxsharp -t` 检查后重载，用 `curl -I http://localhost/` 查看响应头。

### 响应体过滤

`sub_filter` 和安全 SSI `echo` 的配置、编码行为和 8 MiB 输入上限见 [`FILTERS.md`](FILTERS.md)。例如：

```nginx
server {
    listen 8080;
    root html;
    sub_filter "http://old.example/" "https://new.example/";
    sub_filter_once on;
    sub_filter_types text/html;
    location / { ssi on; }
}
```

修改后先执行 `nginxsharp -p C:\sites\example -t`，确认通过后再执行 `nginxsharp -p C:\sites\example -s reload`。SSI 不会执行命令或读取文件。

## 5. TLS

使用 PEM 证书和私钥：

```nginx
server {
    listen 443 ssl http2;
    server_name example.com;
    ssl_certificate conf/certs/example.crt;
    ssl_certificate_key conf/certs/example.key;
    root html;
}
```

证书、私钥和日志不应提交到 Git。更换证书后先执行 `-t`，再执行 `-s reload`；如果启动失败，检查私钥权限、证书链、端口占用和证书的 SAN。

## 6. 日志与故障排查

- 配置失败：执行 `-t`，查看输出中的文件和行号；未知指令、上下文错误和参数数量错误会导致失败。
- 端口绑定失败：确认端口未被占用，低端口是否需要管理员权限，并检查 `listen` 地址族。
- 页面返回 404：检查 `root`/`alias`、`index`、`try_files` 和 prefix；用 `-T` 确认 include 后的最终配置。
- 代理失败：确认上游可访问，检查 `proxy_pass` 的 URI 替换规则、超时和上游日志。
- 重载无效：确认 pid 文件属于当前实例，并使用相同的 `-p`、`-c`；检查 error log。
- 日志轮转：轮转文件后执行 `-s reopen`，避免继续写入旧文件句柄。

默认端口测试建议使用 `8080` 等高位端口；本机配置了系统代理时，测试 HTTP 客户端必须关闭代理（`UseProxy = false`）。

### 访问限流、状态和 mTLS

连接数和响应速率限制使用进程内状态；重载时同名且定义不变的限流 zone 会保留状态，修改 zone key、大小或速率后会创建新状态：

```nginx
http {
    limit_conn_zone $binary_remote_addr zone=per_ip:10m;
    server {
        listen 8080;
        limit_conn per_ip 20;
        limit_conn_status 429;
        limit_rate 512k;
        location = /nginx_status { stub_status; }
        location = /metrics { prometheus_metrics; allow 127.0.0.1; deny all; }
    }
}
```

mTLS 需要在 TLS server 中配置受信任 CA：

```nginx
server {
    listen 8443 ssl;
    ssl_certificate server.crt;
    ssl_certificate_key server.key;
    ssl_client_certificate clients-ca.crt;
    ssl_verify_client on;
    ssl_verify_depth 2;
}
```

先用 `nginxsharp -p C:\sites\example -c conf\site.conf -t` 校验，再重载。限流 zone 只有定义等价时跨重载保留；Prometheus 端点使用显式 `prometheus_metrics;`，默认不暴露。TLS cipher 映射需要 Linux/OpenSSL；证书吊销检查尚未实现。

## 7. 边缘代理隔离验收（自 v0.1.1 起）

下面只演示受控回环代理发送 PROXY 协议的情形。示例网段为文档保留地址，不是 Cloudflare 白名单。保存为独立 prefix 下的 `conf/edge.conf`，用 `nginxsharp -p <prefix> -c conf/edge.conf -t` 检查。不要在生产 prefix 共享 PID 或日志。

```nginx
error_log stderr notice;
events {}
http {
    geo $proxy_protocol_addr $trusted_edge {
        default 0;
        192.0.2.0/24 1;
    }
    limit_req_zone $binary_remote_addr zone=login:1m rate=5r/m;
    server {
        listen 127.0.0.1:18443 proxy_protocol;
        set_real_ip_from 127.0.0.1;
        real_ip_header proxy_protocol;
        if ($trusted_edge = 0) { return 403; }
        location /login {
            limit_req zone=login burst=2 nodelay;
            limit_req_status 429;
            proxy_cache off;
            proxy_pass http://127.0.0.1:18081;
        }
        location /upload/ {
            client_max_body_size 100m;
            proxy_request_buffering off;
            proxy_buffering off;
            proxy_pass http://127.0.0.1:18081;
        }
    }
}
```

- 只有可信代理能接触 PROXY 监听端口。v1/v2 头在 TLS 前读取；若 Xray 已终止 TLS，不要重复配置 `ssl`。普通 HTTP 客户端不能直接探测这个端口。核对 Xray 实际传来的地址是边缘节点还是用户。`$realip_remote_addr` 是连接对端，`$proxy_protocol_addr` 是代理声明的地址，`$remote_addr` 是信任规则处理后的地址。
- 上例按 PROXY 声明地址限流。若该地址是 CDN 节点，不能据此区分用户。仅在独立核验 CDN 来源、可信上游确保覆盖客户端头后，才可改用 `real_ip_header CF-Connecting-IP`。`real_ip_recursive on` 适用于可信转发链。`geo` 支持 IPv4/IPv6 CIDR、default 和 include；不支持完整 ranges 语法。
- 限流在 rewrite 后、访问控制前执行；`return` 提前结束的请求不会进入限流。可先用 `limit_req_dry_run on` 和 `$limit_req_status` 观察。同名且定义不变的限流区在进程内跨重载继承状态。
- `proxy_cache_path` 仅以路径标识内存区，支持 `keys_zone`、`max_size`、`inactive`。支持 `proxy_cache zone|off`、`proxy_cache_valid [200] 时间`、键和绕过条件。仅用于公开、定长的 GET 200 响应，每区上限 64 MiB / 4096 条，每响应 1 MiB；不提供磁盘缓存，重载清空。登录、用户数据及流式业务应显式关闭缓存。
- 单独测试普通上传、超限、断连清理、长连接首字节和上游超时。HTTP/1.0 上游遇到未知长度上传时仍须缓冲。请明确配置 `client_max_body_size`，关闭请求缓冲时不要依赖请求重放。响应缓冲设置不影响上传。
- 使用独立 `nginxsharp.service`，不要停用 `nginx.service`。`error_log stderr notice` 配合 systemd 的 journal 输出；为 fail2ban 单独检查 `journalmatch = _SYSTEMD_UNIT=nginxsharp.service` 和实际日志格式，或单独配置文件日志。先离线核对匹配结果和被识别的 IP，禁止在代理地址被当成用户时启用封禁。核对 Xray 单元依赖、证书权限、配置重载和回滚后再计划切流。

### 代理响应缓冲与临时文件

保存为 `conf/buffers.conf`，用 `nginxsharp -p <prefix> -c conf/buffers.conf -t` 校验：

```nginx
events {}
http {
    proxy_buffers 4 8k;
    proxy_max_temp_file_size 256k;
    proxy_temp_path run/proxy-temp;
    server {
        listen 127.0.0.1:18080;
        location / { proxy_pass http://127.0.0.1:18081; }
    }
}
```

- `http`、`server`、`location` 中最近一层的 `proxy_buffers 数量 大小`（数量至少 2，取乘积）或 `proxy_buffer_size 大小` 设置响应体内存阈值；同层优先使用前者。默认和上限均为 64 KiB，不控制响应头大小。
- 超过阈值时，整个响应前缀移入临时文件。`proxy_max_temp_file_size` 限制此前缀，默认和上限均为 1 MiB；设为 `0` 时只缓冲到内存阈值，不写临时文件。达到上限后先发出已缓冲的字节，再流式转发剩余内容，不截断响应。`proxy_buffering off`、SSE 和 `X-Accel-Buffering: no` 直接流式转发。
- `proxy_temp_path` 默认为系统临时目录；相对路径按 prefix 解析，不支持变量及目录层级参数。首次落盘才创建目录，`-t` 不检查写权限。请使用非站点目录并限制访问；无法落盘且尚未发送响应头时返回 502。临时文件在前缀转发结束或失败时删除，不能作为缓存复用。

### 命名上游、缓存锁和应用网关

将下例保存为 `conf/upstreams.conf`，用 `nginxsharp -p <prefix> -c conf/upstreams.conf -t` 校验。`http` 和 `stream` 的组名互相独立。HTTP 代理写 `proxy_pass http://backend;`，四层代理和应用网关直接写组名。

```nginx
events {}
http {
    upstream backend { server 127.0.0.1:18081; server 127.0.0.1:18082; }
    upstream php_fpm { server 127.0.0.1:9000; }
    upstream python_app { server 127.0.0.1:3031; }
    proxy_cache_path cache keys_zone=assets:1m;
    server {
        listen 127.0.0.1:18080;
        location /public/ {
            proxy_cache assets;
            proxy_cache_valid 200 1m;
            proxy_cache_lock on;
            proxy_cache_lock_timeout 5s;
            proxy_pass http://backend;
        }
        location = /index.php {
            fastcgi_param SCRIPT_FILENAME /srv/site/index.php;
            fastcgi_param SCRIPT_NAME $fastcgi_script_name;
            fastcgi_param QUERY_STRING $query_string;
            fastcgi_param REQUEST_METHOD $request_method;
            fastcgi_param CONTENT_TYPE $content_type if_not_empty;
            fastcgi_pass php_fpm;
            fastcgi_read_timeout 60s;
        }
        location / {
            uwsgi_param REQUEST_METHOD $request_method;
            uwsgi_param PATH_INFO $uri;
            uwsgi_param QUERY_STRING $query_string;
            uwsgi_param SERVER_NAME $host;
            uwsgi_param SERVER_PORT $server_port;
            uwsgi_param SERVER_PROTOCOL $server_protocol;
            uwsgi_param CONTENT_TYPE $content_type if_not_empty;
            uwsgi_pass python_app;
            uwsgi_read_timeout 60s;
        }
    }
}
stream {
    upstream backend {
        least_conn;
        server 127.0.0.1:19001 weight=2 max_fails=2 fail_timeout=10s;
        server 127.0.0.1:19002;
        server 127.0.0.1:19003 backup;
    }
    server { listen 127.0.0.1:19000; proxy_pass backend; }
}
```

- `stream` 默认加权轮询，`least_conn` 按权重比较活跃连接数。`down` 跳过节点，主节点不可用时选 `backup`。TCP 仅在建连失败且尚未转发数据时尝试下一节点。`listen 127.0.0.1:19000 udp;` 按报文选节点，等待一次响应，不重发。仅修改组成员并重载时，已有 TCP 连接保留，新连接使用新组。成员必须带端口，不支持动态发现。
- `proxy_cache_lock` 默认关闭。开启后，同一缓存键只允许一条请求填充缓存，等待者重新检查是否可命中。等待超时（默认 5 秒）或锁容量耗尽时独立回源，不写缓存。私有响应不会共享。
- 网关使用固定 `host:port` 或 HTTP 命名上游。每请求一条 TCP 连接，不复用或重试。请按后端实际路径设置 `SCRIPT_FILENAME` 并限制后端监听来源。`$fastcgi_script_name` 是当前 URI，不拆分 PATH_INFO。仅传递显式参数和由实际请求长度确定的 `CONTENT_LENGTH`；需要的请求头请显式映射。当前层定义参数后不继承上层参数。带请求体但长度未知时返回 411。
- `*_read_timeout` 默认 60 秒，同时用于建连、读写超时，超时返回 504。响应完整缓冲后发送，头部最多 64 KiB，头部和正文合计最多 8 MiB。uWSGI 仅支持标准 WSGI（修饰字节均为 0），参数块最多 65535 字节，响应以 EOF 结束。分块、超限或格式错误的上游响应返回 502。

## 邮件代理（自 v0.1.3 起）

`mail` 和 `http` 同属顶层，可独立或同时运行。默认站点不开放邮件端口。独立示例 `conf\mail.example.conf`：

```powershell
nginxsharp -t -c conf\mail.example.conf
nginxsharp -c conf\mail.example.conf
```

示例需要自行部署 `127.0.0.1:19000/auth` 认证服务和独立邮件后端。它不是邮箱存储或投递服务。`-t` 不会连接认证服务。与其他实例并行时使用独立 prefix 和 PID。

- `auth_http` 为 GET，携带 `Auth-Method: plain`、`Auth-Protocol`、`Client-IP`、`Auth-Login-Attempt` 和经百分号编码的 `Auth-User`、`Auth-Pass`。认证端按 UTF-8 解码一次，禁止记录这些请求头；仅允许回环 HTTP 或证书有效的 HTTPS，不跟随重定向。
- 成功须返回 HTTP 200 和 `Auth-Status: OK`、`Auth-Server: 127.0.0.1`、`Auth-Port: <后端端口>`，后端限回环 IP、明文协议、不同于入口端口。不支持凭据改写。失败拒绝并断开。不得将认证结果指向代理自身。
- 客户端支持 POP3 USER/PASS、IMAP LOGIN、SMTP 经 EHLO 后 AUTH，亦支持 SASL PLAIN/LOGIN。POP3/IMAP 向后端登录；SMTP 默认使用可信本机中继，`proxy_smtp_auth on` 要求上游 AUTH PLAIN 成功。不支持匿名 SMTP 投递。
- 明文仅允许回环地址。外部客户端必须使用隐式 TLS，例如在 `mail` 中配置 `ssl_certificate mail.crt; ssl_certificate_key mail.key;`，在对应 `server` 用 `listen 993 ssl; protocol imap;`。不支持 STARTTLS/STLS。能力声明需与后端一致。
- `timeout` 控制登录阶段，`auth_http_timeout` 限制认证请求，`proxy_timeout` 为双向转发空闲超时。最多 512 个并发会话，登录行限 8 KiB。相同监听地址重载仅影响新连接，改变地址或停服将断开已有会话。

## 8. 发布

普通发布：

```powershell
dotnet publish src/NginxSharp.Cli -c Release -o artifacts/publish
```

**Xray 已终止 TLS**：使用 `listen 127.0.0.1:18443 proxy_protocol; http2 on;`，不加 `ssl`。先解析 PROXY v1/v2，再按连接前言识别 HTTP/1.1 与 h2c prior knowledge，不处理 HTTP/1.1 Upgrade 到 h2c。隔离测试时让 Xray 的测试入口分别转发两种协议，逐域名核对状态码、真实 IP 和日志。不能只看 `-t` 和监听状态。

**直接终止 TLS**：同一 server 内分开写 `listen 443 ssl; listen 443 quic; http2 on;`，配置证书、私钥及 TLS 1.3。TCP 用 ALPN，UDP 用 HTTP/3。Windows 发布包使用 `Microsoft.Native.Quic.MsQuic.OpenSSL` 提供 OpenSSL-backed MsQuic；Linux 使用 .NET/MsQuic 的 OpenSSL provider。需要平台 QUIC 支持，开放相应 UDP 端口；按需显式配置 `add_header Alt-Svc 'h3=":443"; ma=86400' always;`。QUIC 不接受 TCP PROXY 头，也不会通过 Xray 的明文 TCP 转发自动启用。

Native AOT 需要在目标操作系统上构建。仓库提供以下 .NET Native AOT 目标配置：

| RID | 平台 |
| --- | --- |
| `linux-x64` / `linux-arm64` | glibc Linux x64 / ARM64 |
| `linux-musl-x64` / `linux-musl-arm64` | Alpine/musl Linux x64 / ARM64 |
| `win-x64` / `win-arm64` | Windows x64 / ARM64 |
| `osx-x64` / `osx-arm64` | macOS Intel / Apple Silicon |

Nginx 也支持 FreeBSD、Solaris 等系统，但 .NET 11 Native AOT 没有对应的官方 CLI 运行时标识，因此它们不在本项目 AOT 矩阵中；这些平台需要等待 .NET 支持，或使用 framework-dependent/容器化部署方案。

Linux x64（Ubuntu 安装 `clang`、`lld`、`zlib1g-dev` 后）：

```sh
dotnet publish src/NginxSharp.Cli -c Release -r linux-x64 -p:PublishAot=true -o artifacts/linux-x64
./artifacts/linux-x64/nginxsharp -t
```

部署时保留外部 `conf/` 和 `html/`；`.dbg` / `.pdb` 是调试符号，可单独归档。

Windows x64：

```powershell
dotnet publish src/NginxSharp.Cli -c Release -p:PublishProfile=win-x64-aot -o artifacts/publish-aot
```

Native AOT 需要目标平台的 C/C++ 链接工具链；Windows 需要 Visual Studio 的 Desktop Development with C++ workload，Linux 通常需要 clang、lld 和 libc 开发包。AOT 发布已经启用裁剪、单文件和 `OptimizationPreference=Size`。当前 JSON 日志和 JSON 目录索引使用 AOT 兼容的显式写出路径，不依赖运行时反射序列化。

发布后先验证：

```powershell
artifacts/publish-aot/nginxsharp.exe -v
artifacts/publish-aot/nginxsharp.exe -p artifacts/publish-aot -t
```

发布目录包含 `nginxsharp`、`conf` 和 `html`。部署前复制一个独立 prefix，使用 `-t` 检查目标配置，再按本节示例交给 Windows Service 或 systemd 启动。项目提供服务生命周期集成，但不替代服务管理器本身的安装、权限和升级策略。

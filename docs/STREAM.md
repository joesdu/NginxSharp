# Stream proxy

NginxSharp supports a bounded `stream {}` block for TCP and UDP forwarding. It is intentionally smaller than nginx's stream module: each stream server has one or more `listen` sockets and one `proxy_pass` target, which is a fixed `host:port`, a `unix:` socket, or a named `upstream` group. TCP listeners can terminate TLS and connections to upstreams can use TLS. Group members can be re-resolved from DNS. Variables, URI schemes, `ssl_preread`, and TLS or Unix sockets over UDP are not supported.

```nginx
events {}
stream {
    server {
        listen 127.0.0.1:9000;
        proxy_pass 127.0.0.1:9100;
    }
    server {
        listen 127.0.0.1:9001 udp;
        proxy_pass 127.0.0.1:9101;
    }
}
```

`listen` accepts `[address:]port` or `unix:/path`, then `ssl` or `udp`; the default is plain TCP. `proxy_pass` takes a `host:port` endpoint, `unix:/path`, or an upstream group name. TCP sessions are bidirectionally copied with a bounded 512-session limit. UDP forwards one datagram and waits for one upstream response, also subject to that limit. Excess TCP connections are closed and excess UDP datagrams are dropped.

## TLS, Unix sockets and resolved members

```nginx
events {}
stream {
    resolver 127.0.0.53 valid=30s;
    upstream db { server db.internal:5432 resolve; server 127.0.0.1:5433 backup; }
    server {
        listen 127.0.0.1:15432 ssl;
        ssl_certificate db.crt;
        ssl_certificate_key db.key;
        ssl_verify_client optional;
        ssl_client_certificate clients-ca.crt;
        proxy_pass db;
    }
    server {
        listen unix:/run/nginxsharp/cache.sock;
        proxy_pass 10.0.0.5:6380;
        proxy_ssl on;
        proxy_ssl_verify on;
        proxy_ssl_trusted_certificate cache-ca.crt;
        proxy_ssl_name cache.internal;
        proxy_ssl_server_name on;
    }
}
```

- `listen ... ssl` uses the server's `ssl_certificate` / `ssl_certificate_key` (the first pair: stream servers have no `server_name`), `ssl_protocols`, `ssl_ciphers`, the session directives, `ssl_verify_client`, and `ssl_handshake_timeout` (default 60s). These directives can also be set in the `stream` block.
- `proxy_ssl on` opens TLS to the upstream. Use `proxy_ssl_protocols`, `proxy_ssl_certificate` / `proxy_ssl_certificate_key` for a client certificate, and `proxy_ssl_verify` with `proxy_ssl_trusted_certificate`, which is required for verification, and `proxy_ssl_verify_depth`. The name checked is `proxy_ssl_name` and defaults to the `proxy_pass` host. SNI is sent only with `proxy_ssl_server_name on`. A failed upstream handshake moves to the next group member like a failed connect.
- `unix:` listeners remove a stale socket file before binding and delete it when they stop. Unix domain sockets need Windows 10 1803 or later, Linux, or macOS.
- `server name:port resolve` needs a `resolver` in the `stream` or `upstream` block. Members are looked up again when the DNS TTL (or `valid=`) expires. An address that stays keeps its failure state. A failed lookup keeps the previous addresses.

Stream listeners are started and stopped with the host. A reload keeps the existing stream host when listener and endpoint definitions are unchanged; otherwise the old listeners are stopped before the new generation starts. Failed configuration or bind validation leaves the previous generation running.

Validate before starting or reloading:

```text
nginxsharp -t -p <prefix> -c conf/nginx.conf
```

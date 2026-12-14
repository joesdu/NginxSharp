# Stream proxy

NginxSharp supports a bounded `stream {}` block for fixed-endpoint TCP and UDP forwarding. It is intentionally smaller than nginx's stream module: each stream server has one or more `listen` sockets and one fixed `proxy_pass` host and port. Variables, URI schemes, Unix sockets, TLS, and dynamic upstream selection are not supported.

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

`listen` accepts `[address:]port`; `udp` selects datagrams and the default is TCP. `proxy_pass` must be a fixed `host:port` endpoint. TCP sessions are bidirectionally copied with a bounded 512-session limit. UDP forwards one datagram and waits for one upstream response, also subject to that limit. Excess TCP connections are closed and excess UDP datagrams are dropped.

Stream listeners are started and stopped with the host. A reload keeps the existing stream host when listener and endpoint definitions are unchanged; otherwise the old listeners are stopped before the new generation starts. Failed configuration or bind validation leaves the previous generation running.

Validate before starting or reloading:

```text
nginxsharp -t -p <prefix> -c conf/nginx.conf
```

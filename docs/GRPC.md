# gRPC

NginxSharp supports HTTP/2 gRPC forwarding with `grpc_pass` and `grpc_set_header`.

```nginx
events {}
http {
    server {
        listen 127.0.0.1:8080;
        http2 on;
        location /helloworld.Greeter/ {
            grpc_set_header x-request-id $request_id;
            grpc_pass grpc://127.0.0.1:50051;
        }
    }
}
```

`grpc_pass` accepts `grpc://` and `grpcs://` targets. The upstream request is always HTTP/2, uses `POST`, and defaults to `TE: trailers` and `Content-Type: application/grpc`. Request headers are forwarded, while hop-by-hop headers are removed. Response headers, body bytes, and HTTP/2 trailers (including the usual `grpc-status` and `grpc-message`) are forwarded to the client.

The directive is valid in `location` and `if` blocks. A URI in the target follows the same location-prefix replacement rule as `proxy_pass`; URI targets are rejected in regex, named, and `if` locations. `grpc_pass` and `proxy_pass` cannot be used together in one location.

aalidate configuration before starting or reloading:

```text
nginxsharp -t -p <prefix>
```

# Response body filters

NginxSharp implements a bounded subset of nginx response-body filtering. Filters run before gzip and only buffer responses whose content type matches the configured filter types.

## `sub_filter`

```nginx
http {
    sub_filter "http://old.example/" "https://new.example/";
    sub_filter_once on;
    sub_filter_types text/html text/css;

    server {
        listen 8080;
        root html;
        location / { }
    }
}
```

`sub_filter` accepts two values and may be repeated. Matching is case-insensitive. Both values support NginxSharp variables. `sub_filter_once on` (the default) replaces the first match for each rule; `off` replaces all matches. `sub_filter_types` defaults to `text/html`; `*` matches any response content type. A child scope inherits the parent rules only when it has no `sub_filter` directive of its own.

The filter uses UTF-8 text. Responses with an existing `Content-Encoding`, unsupported encoding, a non-matching MIME type, or a status other than 200, 403, and 404 pass through unchanged. A transformed response has no `Content-Length`, `Accept-Ranges`, `ETag`, or `Last-Modified` header.

## Safe SSI echo

```nginx
location / {
    ssi on;
}
```

With `ssi on`, NginxSharp evaluates only the SSI `echo` command:

```html
<!--# echo var="arg_name" encoding="entity" default="(anonymous)" -->
```

The supported encodings are `entity` (the default), `url`, and `none`. Echo can read built-in request/response variables and the safe `http_`, `sent_http_`, `upstream_http_`, `cookie_`, and `arg_` variable families. Unknown variables use `default`, or `(none)` when no default is supplied.

SSI `include` and `exec` commands are never evaluated and remain in the response. No file inclusion, command execution, or other SSI commands are supported.

## Bounds and validation

To keep filtering safe for streaming and proxy responses, NginxSharp limits each response to 8 MiB of buffered input, 16 MiB of transformed output, 64 `sub_filter` rules, 64 MIME types, 4,096 characters per rule argument, and 1,024 SSI echo commands. A response exceeding the input bound is passed through without transformation. An output or command-count overflow also passes through the original body. `nginxsharp -t` reports oversized `sub_filter` configuration as a configuration error.

Validate before reload:

```powershell
nginxsharp -p C:\sites\example -t
nginxsharp -p C:\sites\example -s reload
```

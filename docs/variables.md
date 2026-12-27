# Variables

Values that differ for each request. They work where a directive accepts them, such as `log_format`, `return`, `proxy_set_header`, `map` and `if`. Names and meanings are those of nginx unless noted. The variables of a `stream` block are in [TCP proxy](tcp-proxy.md#variables).

```nginx
add_header X-Request-ID $request_id always;
return 301 https://$host$request_uri;
```

- An unknown name is an error when the configuration is read.
- `${name}` separates a name from the text after it: `${host}_backup`.
- **Whatever a client sends is not to be trusted:** `$host`, `$args`, `$http_*`, `$cookie_*` and `$arg_*` can hold anything. Never use one as an address in `proxy_pass` without a `map` that allows only known values.

## The client

| Variable | Meaning |
|---|---|
| `$remote_addr`, `$remote_port` | Address of the client. With `set_real_ip_from`, the one that the load balancer names |
| `$binary_remote_addr` | The same in few bytes, for limits. For IPv6 the network (/64), because one user has that many addresses (nginx: the whole address) |
| `$realip_remote_addr`, `$realip_remote_port` | Who is connected, also behind a load balancer |
| `$proxy_protocol_addr`, `$proxy_protocol_port`, `$proxy_protocol_server_addr`, `$proxy_protocol_server_port` | From the PROXY protocol |
| `$remote_user` | Who has signed in. Empty until a check has succeeded (nginx: what the client claims) |
| `$connection`, `$connection_requests` | Number of the connection, and of requests on it |

## The request

| Variable | Meaning |
|---|---|
| `$request` | The first line |
| `$request_method`, `$request_uri` | Method, and the address as it was sent |
| `$uri`, `$document_uri` | The path, decoded and normalised. Changes with `rewrite` |
| `$args`, `$query_string`, `$is_args` | What follows the `?`, and `?` if there is something |
| `$arg_NAME` | One value from it |
| `$http_NAME` | A header of the request: `$http_user_agent` |
| `$cookie_NAME` | A cookie |
| `$host` | The name that the client asked for |
| `$scheme`, `$https` | `http` or `https`; `on` with TLS |
| `$server_protocol`, `$http2`, `$http3` | The version of HTTP |
| `$content_type`, `$content_length` | Of the body |
| `$request_length` | Bytes of the request |
| `$request_id` | A random number for this request |
| `$request_time` | Seconds since its first byte |
| `$request_completion` | `OK` if the response was sent completely |
| `$pipe` | `p` if it came before the answer to the one before it |

## The response

| Variable | Meaning |
|---|---|
| `$status` | |
| `$body_bytes_sent`, `$bytes_sent` | Without and with the head |
| `$sent_http_NAME` | A header of the response |
| `$limit_req_status`, `$limit_conn_status` | What the limits decided |
| `$quota_limit`, `$quota_remaining`, `$quota_reset` | See [quotas](api-gateway.md#how-much-they-may-do) (extension) |

## The server

| Variable | Meaning |
|---|---|
| `$server_name` | First name of the `server` block |
| `$server_addr`, `$server_port` | Where the request arrived |
| `$hostname`, `$pid`, `$nginx_version` | Machine, process and version of the program |
| `$time_local`, `$time_iso8601`, `$msec` | Now |
| `$document_root`, `$request_filename` | The folder, and the file for this request |

## TLS

| Variable | Meaning |
|---|---|
| `$ssl_protocol`, `$ssl_cipher` | What was agreed |
| `$ssl_server_name` | The name that the client asked for in the handshake |
| `$ssl_client_verify` | `SUCCESS`, `NONE` or `FAILED:reason` |
| `$ssl_client_s_dn`, `$ssl_client_i_dn` | Subject and issuer of the client certificate |
| `$ssl_client_serial`, `$ssl_client_fingerprint` | |
| `$ssl_client_escaped_cert` | The certificate itself |

## Who is calling

| Variable | Meaning |
|---|---|
| `$api_key_name` | Name of the API key (extension) |
| `$jwt_claim_NAME`, `$jwt_header_NAME`, `$jwt_payload` | From a token that was checked |

## Servers behind the proxy

| Variable | Meaning |
|---|---|
| `$proxy_host`, `$proxy_port` | From `proxy_pass` |
| `$proxy_add_x_forwarded_for` | The header of the client with `$remote_addr` added. Seldom needed: `X-Forwarded-For` is sent by itself |
| `$upstream_addr`, `$upstream_status` | Which server, and its status. Several, with commas, if more than one was tried |
| `$upstream_connect_time`, `$upstream_header_time`, `$upstream_response_time` | Seconds |
| `$upstream_response_length`, `$upstream_bytes_received`, `$upstream_bytes_sent` | |
| `$upstream_http_NAME`, `$upstream_trailer_NAME` | Headers and trailers of its response |
| `$upstream_cache_status` | See [watching a cache](caching.md#watching-it) |
| `$upstream_sticky_status` | See [the same server for the same visitor](load-balancing.md#the-same-server-for-the-same-visitor) |
| `$fastcgi_script_name`, `$fastcgi_path_info` | |

## Your own

| Directive | A variable that |
|---|---|
| `set $name value;` | has this value from here on |
| `map $source $name { }` | depends on another value |
| `geo $name { }` | depends on the address of the client |
| `split_clients $source $name { }` | divides clients by percentage |
| `auth_request_set`, `auth_jwt_claim_set`, `auth_jwt_header_set` | comes from a check |

Groups of a regular expression are `$1`, `$2` and so on, or have names: `(?<user>[a-z]+)` gives `$user`.

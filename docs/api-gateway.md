# API gateway

Finds out who is calling, decides what they may do and how much, and sends the request to the right servers.

```nginx
http {
    map $api_key_name $daily {
        big-customer unlimited;
        default      10000;
    }
    quota_zone $api_key_name zone=daily:1m period=day;

    upstream orders { server 10.0.0.11:8080; }

    server {
        listen 443 ssl;
        ssl_certificate     api.pem;
        ssl_certificate_key api.key;

        location /orders/ {
            auth_api_key      "orders";
            auth_api_key_file api-keys.txt;
            quota             zone=daily limit=$daily;
            proxy_set_header  X-Customer $api_key_name;
            proxy_pass        http://orders;
        }
    }
}
```

## Who is calling

| Way | For | Directive |
|---|---|---|
| Name and password | People, simple tools | `auth_basic` |
| API key | Programs of customers | `auth_api_key` |
| Signed token (JWT) | Users of a login service | `auth_jwt` |
| Another server decides | Anything else | `auth_request` |

- Each way is off until its directive names an area, and `off` turns it off again in an inner block.
- Several in one block must all agree. With `satisfy any;` one is enough. `allow` and `deny` take part as well.
- **`$remote_user` is empty until a check has succeeded.** nginx fills it with whatever the client claims. It holds the name of the user, the name of the API key, or the claim `sub` of the token.
- **`return` and `rewrite` run before the checks**, as in nginx. `return 200 "secret";` in a protected location is not protected.
- The header with the key or token is passed on to the servers behind the proxy. If they do not need it, remove it: `proxy_set_header X-API-Key "";`.
- Refused attempts are in the error log with the address of the client, as `E3003`. Passwords, keys and tokens are never logged.

### Names and passwords

```nginx
auth_basic           "Members";
auth_basic_user_file users.txt;
```

`netwebserver --hash-password ada` asks for a password and prints a line for the file. Lines made with `openssl passwd -6` work too.

- Weak forms (`{PLAIN}`, `{SHA}`, `$apr1$`, DES) are refused when the configuration is read. bcrypt (`$2y$`) is not supported.
- The file is read at the start and at a reload, and not for every request as in nginx.
- Checking a password is slow on purpose. Only half as many as there are processors are checked at the same time, and up to 100 requests wait. More get status 503. A password that was right is remembered in memory for five minutes.
- Use it only with TLS.

### API keys

```nginx
auth_api_key      "orders";                 # from the header X-API-Key
auth_api_key      "orders" key=$arg_key;    # or from any variable
auth_api_key_file api-keys.txt;
```

`netwebserver --new-api-key big-customer` prints a new key once, and the line for the file. The file holds only a hash, so reading it does not give anybody a key. To withdraw a key, delete its line and reload.

A key in the address (`$arg_key`) ends up in access logs and browser histories. Prefer the header.

### Tokens

```nginx
location /api/ {
    auth_jwt             "api";
    auth_jwt_key_request /keys;
    auth_jwt_issuer      https://login.example.com/;
    auth_jwt_audience    orders;
    proxy_pass           http://orders;
}
location = /keys {
    internal;
    proxy_pass https://login.example.com/.well-known/jwks.json;
}
```

| Directive | Default | Meaning |
|---|---|---|
| `auth_jwt area [token=$variable]` | off | Needs a token, from `Authorization: Bearer` or from a variable such as `$cookie_session` |
| `auth_jwt_key_file file` | | A key set (JWKS) in a file. May be repeated |
| `auth_jwt_key_request /path` | | A location that answers with the key set. The server asks without any header of the client |
| `auth_jwt_key_cache time` | 10m | How long fetched keys are used |
| `auth_jwt_issuer name ...` | any | The token must be from one of these (`iss`) |
| `auth_jwt_audience name ...` | any | The token must be for one of these (`aud`) |
| `auth_jwt_algorithms name ...` | all with a public key | `RS`, `PS`, `ES` or `HS` with `256`, `384` or `512` |
| `auth_jwt_leeway time` | 0s | How far the clocks may differ |
| `auth_jwt_require_expiry on\|off` | on | Refuses tokens that never end |
| `auth_jwt_require $variable ... [error=401\|403]` | | Refuses the token if a value is empty or `0` |
| `auth_jwt_claim_set $variable name ...` | | A variable for a claim, also inside another one. In `http` |
| `auth_jwt_header_set $variable name ...` | | The same for the header of the token |

Variables: `$jwt_payload`, `$jwt_claim_NAME`, `$jwt_header_NAME`.

**Always set issuer and audience.** Without them, a token that the same login service made for another program works here too.

What is always refused:

- `alg: none`, and an algorithm that does not belong to the type of the key. A public key can therefore never be used as a secret.
- Algorithms with a shared secret (`HS256` and so on), unless `auth_jwt_algorithms` names them. They cannot be allowed together with public keys.
- RSA keys below 2048 bits, secrets shorter than the hash, and key sets that contain private keys.
- Encrypted tokens, unknown critical extensions, a name that is there twice, and anything that could be read in two ways.

If a token names a key that is not known, the key set is fetched again, but at most every 10 seconds. If that fails, the old keys are used for one more hour. Without any keys the answer is status 500: nobody gets in.

Only administrators may do something:

```nginx
map $jwt_claim_role $is_admin { admin 1; default 0; }
...
auth_jwt_require $is_admin error=403;
```

### Another server decides

```nginx
location /private/ {
    auth_request     /check;
    auth_request_set $who $upstream_http_x_user;
    proxy_set_header X-User $who;
    proxy_pass       http://app;
}
location = /check {
    internal;
    proxy_pass       http://login;
    proxy_set_header X-Original-URI    $request_uri;
    proxy_set_header X-Original-Method $request_method;
}
```

As in nginx: 2xx allows the request, 401 and 403 refuse it, and everything else, or no complete answer, is status 500. The question is a `GET` with the headers of the client and without its body.

## How much they may do

`limit_req` and `limit_conn` work as in nginx and smooth out short peaks. A quota is a total for a longer time:

```nginx
quota_zone $api_key_name zone=monthly:1m period=month;   # minute, hour, day or month
...
quota zone=monthly limit=100000;                         # or a variable, or "unlimited"
```

| Directive | Default | Meaning |
|---|---|---|
| `quota_status N;` | 429 | Status when the quota is used up |
| `quota_headers on\|off;` | on | `RateLimit-Limit`, `RateLimit-Remaining`, `RateLimit-Reset` in every answer, and `Retry-After` when it is used up |

- Periods begin at the same moment for everybody, in UTC.
- **Counters are kept in memory.** They survive a reload but not a restart, and each server counts on its own. Do not base invoices on them; use the access log for that.
- A zone of 1 MB holds about 18,700 keys. If it is full, the key that was used longest ago is forgotten and starts again.
- A request whose key is empty is not counted. In a location with authentication that does not happen.
- If the limit comes from a variable and is not a number, the request gets status 500. A mistake must not lift a limit.
- Variables: `$quota_limit`, `$quota_remaining`, `$quota_reset`.

**Limits for users wait until the user is known.** `limit_req`, `limit_conn` and `quota` with a key such as `$remote_user`, `$api_key_name` or `$jwt_claim_sub`, also through `map`, run after authentication. In nginx they run before it and see an empty key or an unchecked one. All other limits run first, so they also protect the authentication. Use both:

```nginx
limit_req_zone $binary_remote_addr zone=address:10m rate=50r/s;   # before authentication
limit_req_zone $remote_user        zone=user:10m    rate=20r/s;   # after it
```

## Web pages from other sites (CORS)

```nginx
cors_allow_origin      https://app.example.com https://*.partner.example;
cors_allow_methods     GET POST PUT DELETE;
cors_allow_headers     Authorization Content-Type;
cors_allow_credentials on;
```

| Directive | Default |
|---|---|
| `cors_allow_origin origin ... \| * \| off` | off |
| `cors_allow_methods` | GET HEAD POST |
| `cors_allow_headers`, `cors_expose_headers` | none |
| `cors_allow_credentials on\|off` | off |
| `cors_max_age time` | 10m |

- The question that browsers send first (`OPTIONS`) is answered here, before authentication, because browsers send it without credentials. It does not reach the servers behind the proxy.
- `Access-Control-*` headers from those servers are replaced, so there is one place with the rules.
- `*` together with credentials is refused: every site could act for a user who is logged in.
- CORS protects users of browsers. It does not keep any other program out.

## Copies of requests

```nginx
location / {
    mirror     /copy;
    proxy_pass http://app;
}
location = /copy {
    internal;
    proxy_pass http://new-version$request_uri;
}
```

`app` and `new-version` are `upstream` groups. The client gets the answer of `app` and never waits for the copy. The answer to the copy is dropped.

| Directive | Default | Meaning |
|---|---|---|
| `mirror_request_body on\|off` | on | Whether the body is copied |
| `mirror_max_body_size size` | 64k | Requests with a larger body are not copied. At most 16m, because it is kept in memory |
| `mirror_max_requests N` | 100 | Copies in progress at the same time. More are left out |

- The error log says when a copy was left out (`E3005`). A copy with a body is sent once the body has been read completely; if the request ends earlier, there is none.
- Copies do not count against limits and are not in the access log. Variables about the TLS connection of the client (`$ssl_*`) are empty in them.
- A copy does everything again. Do not send copies of orders to a server that ships them.

## Choosing servers

A new version for some of the clients, always the same ones:

```nginx
split_clients $remote_addr $by_chance {
    5% new;
    *  old;
}
map $http_x_version $version {       # testers can choose
    new     new;
    default $by_chance;
}
upstream old { server 10.0.0.11:8080; }
upstream new { server 10.0.0.12:8080; }
...
proxy_pass http://$version;
```

By method, or by anything else that is a variable:

```nginx
map $request_method $group {
    GET     readers;
    HEAD    readers;
    default writers;
}
```

Only names in the `map` can be reached this way. Never put a value from the client into `proxy_pass` directly.

## Checking a configuration

`netwebserver -t` reads the files with users and keys as well, and reports their mistakes with the line. After a change of these files, use `netwebserver -s reload`.

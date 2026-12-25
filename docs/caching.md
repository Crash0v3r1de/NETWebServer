# Caching

A cache keeps responses of the servers behind the proxy and gives them to other clients. It works for `proxy_pass`, `fastcgi_pass`, `uwsgi_pass` and `scgi_pass`. The names below begin with `proxy_`; the others have the same directives, such as `fastcgi_cache`.

```nginx
http {
    proxy_cache_path /var/cache/netwebserver levels=1:2 keys_zone=pages:10m max_size=5g inactive=1h;

    server {
        listen 80;
        server_name example.com;

        location / {
            proxy_pass http://127.0.0.1:8080;
            proxy_cache pages;
            proxy_cache_valid 200 301 10m;
            proxy_cache_use_stale error timeout updating http_502 http_503;
            add_header X-Cache $upstream_cache_status always;
        }
    }
}
```

## Where it is kept

`proxy_cache_path FOLDER keys_zone=NAME:SIZE ...;` stands in `http`.

| Parameter | Default | Meaning |
|---|---|---|
| `keys_zone=NAME:SIZE` | required | The name, and the memory for the list of stored responses. When it is full, the responses that were not used for the longest time are deleted |
| `max_size=SIZE` | no limit | Bytes on the disk. Without it the check of the configuration warns, because the cache can fill the disk |
| `min_free=SIZE` | 0 | Free space that must stay on the disk |
| `inactive=T` | 10m | A response that nobody asks for in this time is deleted |
| `memory=SIZE` | 32m | Small responses that are used often are kept in memory too, up to this size. `0` turns that off (extension) |
| `levels=1:2` | none | Folders inside the folder |

Give the folder to nothing else, and let only the server's account use it. Whoever can write there can change what visitors get. Two caches cannot share a folder, and neither can two servers.

After a restart the stored responses are used again. After a crash too: a file gets its name only when it is complete, and is checked before it is used.

## What is stored

Answers to GET and HEAD, if their headers allow it. The first line that applies decides:

1. Never: `Set-Cookie`, `Vary: *`, status 206 and 304, and requests with a body.
2. `X-Accel-Expires: SECONDS` or `@TIME`. `0` means not at all.
3. `Cache-Control: no-store`, `no-cache` or `private`: not at all.
4. `Cache-Control: s-maxage=`, then `max-age=`.
5. `Expires`.
6. `proxy_cache_valid`, for responses that say nothing.

`Vary` is followed: each variant is stored separately.

**Requests with a password.** The answer to a request with `Authorization` is stored only if it has `public` or `s-maxage`. nginx stores it always.

**Cookies are different.** A server that answers by the visitor's cookie must say so with `Cache-Control: private` or `Vary: Cookie`. If it does not, all visitors get the same page. For pages after a login, add this:

```nginx
proxy_cache_bypass $cookie_session;
proxy_no_cache     $cookie_session;
```

## Directives

| Directive | Default | Meaning |
|---|---|---|
| `proxy_cache NAME` | off | The cache to use |
| `proxy_cache_key TEXT` | see below | Requests with the same text get the same response |
| `proxy_cache_valid [STATUS...] T` | | Time for responses that say nothing. Without a status: 200, 301 and 302. `any` stands for all |
| `proxy_cache_min_uses N` | 1 | Stores only what was asked for N times |
| `proxy_cache_lock on` | **on** | Of several requests for the same missing response, only one goes to the server. The others wait and get the bytes as they arrive |
| `proxy_cache_lock_timeout T` | 5s | How long they wait before they go to the server themselves |
| `proxy_cache_lock_age T` | 5s | After this time another request may try too |
| `proxy_cache_revalidate on` | **on** | Asks the server whether an old response is still valid, instead of fetching it again |
| `proxy_cache_use_stale ...` | off | When an old response may be sent: `error`, `timeout`, `invalid_header`, `updating`, `http_500` and so on |
| `proxy_cache_background_update on` | off | Sends the old response at once and then fetches a new one. Needs `updating` |
| `proxy_cache_bypass VALUE...` | | Asks the server if a value is neither empty nor `0` |
| `proxy_no_cache VALUE...` | | Does not store, in the same case |
| `proxy_cache_convert_head on` | on | Fetches the whole response for a HEAD request, so that it can be stored |
| `proxy_ignore_headers ...` | | Does not follow `X-Accel-Expires`, `Expires`, `Cache-Control`, `Set-Cookie` or `Vary` |

`stale-while-revalidate` and `stale-if-error` in `Cache-Control` work without any directive. `must-revalidate` and `proxy-revalidate` forbid old responses in every case.

A successful POST, PUT, DELETE or PATCH deletes the stored response for the same address.

## The key

Without `proxy_cache_key` the key has two parts: the address as the client asked for it, with its host name, and the address that the server behind gets.

```
http://example.com/a?b=1 http://127.0.0.1:8080/a?b=1
```

nginx uses only the second part. But a server behind the proxy often puts the host name it was asked for into its pages, for example in links. If the key does not contain that name, one client can fill the cache with links to another site. So your own key should contain `$host`, and the check of the configuration warns if it does not.

The same is true for every other header that changes the answer: put it into the key, or let the server name it in `Vary`. Some headers of clients that make certain servers answer for another path or method (`X-Original-URL`, `X-Rewrite-URL`, `X-HTTP-Method-Override` and similar) are not passed on when the response may be stored.

## Deleting stored responses

```
netwebserver -s purge pages all
netwebserver -s purge pages key "http://example.com/a"
netwebserver -s purge pages prefix "http://example.com/news/"
netwebserver -s purge pages tag product-17
```

With the default key, the first part of it is enough for `key`. A tag is a name in the `Cache-Tag` header of the response. `prefix` and `tag` look at every stored response, which can take a while in a large cache. The command works only on the same computer, for administrators and the server's account, and is recorded in the audit log. There is no way to do it over HTTP.

## Watching it

- `$upstream_cache_status` is `HIT`, `MISS`, `EXPIRED`, `REVALIDATED`, `STALE`, `UPDATING` or `BYPASS`. Put it into the log format to see how well the cache works.
- `metrics` has `cache_requests_total` (by status), `cache_entries`, `cache_bytes`, `cache_memory_bytes` and `cache_evicted_total` for each cache, all with `netwebserver_` in front.
- The error log says when a stored file was damaged (`E4020`), when something could not be stored or refreshed (`E4021`), what was found at the start (`E4022`), and what was purged (`E4023`).

## Differences from nginx

- `proxy_cache_lock` and `proxy_cache_revalidate` are on by default.
- The default key contains the host name that the client used.
- Answers to requests with `Authorization` are stored only if they are marked as shared.
- `Set-Cookie` is never stored, even with `proxy_ignore_headers Set-Cookie`. Only the client whose request fetched the response gets the cookie.
- Requests that change something delete the stored response.
- `Range` always works for stored responses.
- An error, or any status that is not usually kept, is stored only with `proxy_cache_valid`, even if the response has `max-age`. Otherwise one odd request that makes the server fail could take a page away from everybody.
- When the server answers that an old response is still valid, headers that it sends with this answer replace the stored ones.
- Stored responses keep the `Date` of the server, and get an `Age`.
- `CDN-Cache-Control` has no effect.
- `proxy_cache_methods` accepts only GET and HEAD, and the name in `proxy_cache` cannot contain variables.
- `proxy_cache_path` ignores `use_temp_path` and the parameters `loader_*` and `manager_*`. `purger` does not exist; use `netwebserver -s purge`.
- Files in the folder have their own format. Files of nginx cannot be used.

# Monitoring

The server shows its numbers in the text format of Prometheus. Nothing is sent anywhere by itself.

## Turning it on

```nginx
http {
    server {
        listen 127.0.0.1:9100;
        access_log off;
        location = /metrics { metrics; }
    }
}
```

```bash
curl http://127.0.0.1:9100/metrics
```

Only programs on the same machine get an answer. For a Prometheus server elsewhere, add `remote` and allow only its address:

```nginx
server {
    listen 192.0.2.10:9100;
    location = /metrics {
        metrics remote;
        allow 192.0.2.50;
        deny  all;
    }
}
```

- **Without `remote` a proxy on the same machine opens the page to everybody,** because then every client is local. Use an address of its own, as above.
- The page has no addresses or paths of clients. It does have the names of `upstream` groups and the servers in them.

In the configuration of Prometheus:

```yaml
scrape_configs:
  - job_name: netwebserver
    static_configs:
      - targets: ["192.0.2.10:9100"]
```

## What there is

All names begin with `netwebserver_`. Names that end in `_total` count from the start of the server.

| Name | Labels | Meaning |
|---|---|---|
| `requests_total` | `status`: `2xx`, `5xx`, ... | Finished requests |
| `request_duration_seconds` | `le` | Histogram, from the first byte of a request until its response was handed to the network |
| `received_bytes_total`, `sent_bytes_total` | | Without TLS |
| `connections` | | Open client connections |
| `accepted_connections_total` | | |
| `refused_connections_total` | `reason`: `connections_per_client`, `worker_connections`, `memory_budget` | |
| `tls_handshakes_total` | `result`: `ok`, `failed` | |
| `limited_requests_total` | `limit`, `result`: `delayed`, `refused` | |
| `limit_zone_entries`, `limit_zone_capacity` | `zone`, `kind` | How full a zone is |
| `memory_budget_bytes` | | |
| `memory_budget_used_bytes` | `use` | What the budget is used for |
| `process_memory_bytes`, `managed_heap_bytes` | | Memory of the process, and of its .NET objects |
| `process_cpu_seconds_total` | | |
| `garbage_collections_total` | `generation` | |
| `garbage_collection_pause_seconds_total` | | |
| `log_entries_dropped_total` | | Lost log entries |
| `reloads_total` | `result`: `ok`, `failed` | |
| `last_reload_failed` | | 1 if the files on disk could not be used |
| `certificate_expires_seconds` | `subject` | When a certificate ends, in seconds since 1970 |
| `start_time_seconds`, `build_info` | `version` | |
| `upstream_requests_total`, `upstream_failures_total` | `upstream`, `server` | |
| `upstream_active_requests`, `upstream_idle_connections` | `upstream`, `server` | |
| `upstream_available`, `upstream_healthy`, `upstream_circuit_open` | `upstream`, `server` | 1 or 0 |
| `upstream_retries_total`, `upstream_retries_refused_total` | `upstream` | |
| `cache_requests_total` | `cache`, `status`: `hit`, `miss`, `stale`, ... | |
| `cache_entries`, `cache_bytes`, `cache_memory_bytes`, `cache_evicted_total` | `cache` | |
| `php_pool_up`, `php_workers`, `php_workers_running` | `pool` | |
| `php_workers_started_total`, `php_worker_crashes_total`, `php_memory_bytes` | `pool` | |

With a `stream` block there are also `stream_active_sessions`, `stream_sessions_total` and numbers of its servers. The page itself describes each number in its `# HELP` line.

## Useful questions

| Question | PromQL |
|---|---|
| Requests per second | `sum(rate(netwebserver_requests_total[5m]))` |
| Share of errors | `sum(rate(netwebserver_requests_total{status="5xx"}[5m])) / sum(rate(netwebserver_requests_total[5m]))` |
| 99 % of requests are faster than | `histogram_quantile(0.99, sum by (le) (rate(netwebserver_request_duration_seconds_bucket[5m])))` |
| Share of requests answered from a cache | `sum by (cache) (rate(netwebserver_cache_requests_total{status="hit"}[5m])) / sum by (cache) (rate(netwebserver_cache_requests_total[5m]))` |

## Alerts to begin with

```yaml
groups:
  - name: netwebserver
    rules:
      - alert: ServerDown
        expr: up{job="netwebserver"} == 0
        for: 1m
      - alert: ManyErrors
        expr: sum(rate(netwebserver_requests_total{status="5xx"}[5m])) / sum(rate(netwebserver_requests_total[5m])) > 0.05
        for: 5m
      - alert: CertificateEndsSoon
        expr: netwebserver_certificate_expires_seconds - time() < 14 * 86400
      - alert: BackendUnavailable
        expr: netwebserver_upstream_available == 0
        for: 2m
      - alert: ConfigurationBroken
        expr: netwebserver_last_reload_failed == 1
      - alert: LogEntriesLost
        expr: increase(netwebserver_log_entries_dropped_total[10m]) > 0
      - alert: MemoryBudgetNearlyUsed
        expr: sum by (instance) (netwebserver_memory_budget_used_bytes) / on (instance) netwebserver_memory_budget_bytes > 0.9
        for: 10m
```

`ConfigurationBroken` is worth having: the server goes on with the old configuration, but would not start again.

## A page for a load balancer in front

```nginx
location = /healthz { access_log off; return 200 "ok\n"; }
```

## Logs for a log system

Entries in JSON, one for each line, that carry the number of the request to the servers behind the proxy:

```nginx
http {
    log_format json escape=json '{"time":"$time_iso8601","id":"$request_id","client":"$remote_addr","method":"$request_method","uri":"$request_uri",'
                                '"status":$status,"bytes":$body_bytes_sent,"seconds":$request_time,"server":"$upstream_addr","server_seconds":"$upstream_response_time"}';
    access_log logs/access.json json;

    server {
        listen 80;
        location / {
            proxy_set_header X-Request-ID $request_id;
            proxy_pass http://127.0.0.1:8080;
        }
    }
}
```

The numbers of the error log are in [messages](messages.md).

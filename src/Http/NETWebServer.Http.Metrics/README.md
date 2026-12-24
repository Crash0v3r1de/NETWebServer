# NETWebServer.Http.Metrics

The directive `metrics`, which shows the server's numbers in the text format of Prometheus. The numbers are counted in `NETWebServer.Http/ServerMetrics.cs`; other parts of the server add theirs with `ServerMetrics.AddSource`.

```nginx
server {
    listen 127.0.0.1:9100;
    location = /metrics { metrics; }
}
```

- **Input trusted:** none.
- **Limits enforced:** only clients on the same computer get an answer. `metrics remote;` allows others, and then `allow` and `deny` decide. If a proxy runs on this computer, all of its clients count as local.
- **Memory:** fixed. Labels come only from the server and its configuration, never from requests.
- **Must not:** contain names, addresses or paths of clients.

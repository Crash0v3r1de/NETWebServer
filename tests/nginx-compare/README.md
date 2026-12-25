# Comparison with nginx

`compare.py` starts nginx and NETWebServer with the same configuration, sends both the same requests as raw bytes, and compares what a server behind them receives and what the client gets.

```
python3 compare.py --nginx /usr/sbin/nginx --server <path to netwebserver>
```

`compare_apps.py` does the same for FastCGI, uwsgi, SCGI and memcached, with the parameter files that come with nginx:

```
python3 compare_apps.py --nginx /usr/sbin/nginx --files /etc/nginx --server <path to netwebserver>
```

`compare_balancing.py` compares which server each request goes to, for 18 groups of servers with different methods, weights and failures. With `--record ../NETWebServer.Proxy.Tests/nginx-balancing.json` it saves what nginx does for the unit tests:

```
python3 compare_balancing.py --nginx /usr/sbin/nginx --server <path to netwebserver>
```

`compare_cache.py` compares what is stored and what is answered from the cache, for 55 sequences of requests. It takes about a minute, because some wait until a response is too old:

```
python3 compare_cache.py --nginx /usr/sbin/nginx --server <path to netwebserver>
```

They need Linux, Python 3 and any nginx from 1.24. Nothing has to be installed as root: the ports are above 1024.

Every difference is printed. Those that are intended are listed in `EXPECTED` with the reason. The script fails if there is any other difference, or if an intended one has gone.

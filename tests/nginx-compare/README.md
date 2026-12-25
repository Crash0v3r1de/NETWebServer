# Comparison with nginx

`compare.py` starts nginx and NETWebServer with the same configuration, sends both the same requests as raw bytes, and compares what a server behind them receives and what the client gets.

```
python3 compare.py --nginx /usr/sbin/nginx --server <path to netwebserver>
```

It needs Linux, Python 3 and any nginx from 1.24. Nothing has to be installed as root: the ports are above 1024.

Every difference is printed. Those that are intended are listed in `EXPECTED` with the reason. The script fails if there is any other difference, or if an intended one has gone.

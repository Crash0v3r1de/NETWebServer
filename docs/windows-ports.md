# Ports and waiting times on Windows

After a connection ends, the side that closed it first remembers its two addresses and ports for a while, so that late packets cannot get into a new connection. Windows does that for two minutes, Linux for one. On busy servers this has two effects. Both come from the system and look the same with every program.

## New connections without an answer

A client gets no answer for 20 seconds or longer, although the server works and answers everybody else. There is nothing in our logs, because the connection never reaches the program.

It takes three things at once:

1. The server closed the connection first, for example after `keepalive_timeout` or for a reload.
2. The client uses the same port again within two minutes.
3. The new connection starts with a number that looks older than the last one. With Linux clients that is the case when the first connection began more than about 137 seconds before.

Windows then ignores the client's packets until the two minutes are over. In our long test this met about one in 5,000 connections, all from one address with many connections. Browsers hardly ever meet it. It matters **when most connections come from few addresses,** such as a load balancer or another proxy in front of this server.

Measured on Windows Server 2019, with a connection that the server ended after 60 seconds and a new one from the same port 160 seconds after the first began. Three attempts each:

| Setting | NETWebServer | A plain server in Python |
|---|---|---|
| Windows as installed | no answer | no answer |
| TCP timestamps on | no answer | no answer |
| Waiting time of 30 seconds | opened in 2 to 4 ms | opened in 1 to 5 ms |

## No free ports for connections to other servers

As a proxy, this server is the client. Windows has 16,384 ports for that, and a port waits two minutes after its connection was closed on this side. With a small `keepalive` and many requests at the same time they run out. The error log says `this machine has no free port for another connection to it`, and clients get 503. See [load balancing](load-balancing.md#when-a-server-fails).

**First raise `keepalive` in the upstream** to about the number of requests that are answered at the same time. Connections that stay open need no new ports.

## Settings

As administrator. The first one needs a restart of Windows; the second works at once.

```powershell
# Wait 30 seconds instead of two minutes
Set-ItemProperty HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters TcpTimedWaitDelay 30 -Type DWord

# More ports for outgoing connections: 10,000 to 65,535
netsh int ipv4 set dynamicport tcp start=10000 num=55536
netsh int ipv6 set dynamicport tcp start=10000 num=55536
```

Before the second one, check that no other program on the machine listens on a port from 10,000 to 49,151. Both settings are for the whole machine, so the installer does not change them.

# Permissions

The setup scripts in `tools/` do all of this. This page says what they do, how to do it by hand, and how to check it.

## Who may do what

R = read, W = change, – = no access. Everything belongs to administrators or root, except folders that PHP writes to.

| | Web server | The pool of the site | Other pools and users |
|---|---|---|---|
| Programs, PHP | R | R | R |
| `netwebserver.conf`, private keys | R | – | – |
| `php/NAME.conf` | R | R | – |
| Logs of the web server | W | – | – |
| Its cache, temporary files and control socket | W | – | – |
| Files of the site | R | R | – |
| Folders named with `-Writable` | R | W | – |
| Sessions of PHP | – | W | – |
| Temporary files of PHP | see below | W | – |
| Log of the pool | R | W | – |
| Pipe or socket of the pool | connects | owns it | – |

| | Windows | Linux |
|---|---|---|
| Web server | `NT SERVICE\NETWebServer` | `netwebserver` |
| Pool | `NT SERVICE\NETWebServerPhp-NAME` | `netwebserver-php-NAME`, with a group of the same name |
| Service of the pool | `NETWebServerPhp-NAME` | `netwebserver-php@NAME` |
| Data of the pool | `C:\ProgramData\NETWebServer\php\NAME` | `/var/lib/netwebserver-php/NAME` |

None of these accounts has a password or can sign in. On Linux the web server is a member of each pool's group. A pool is never in the group of the web server.

## What is checked, and when

- **Before the web server uses a managed pool** it checks that the service exists, runs as the right account and has no privileges, and that the account cannot read any private key. Otherwise `netwebserver -t` and the start fail, with the command that repairs it.
- **When a pool starts** it tries to read the configuration, logs and other data of the web server. If that works, it does not start.
- **At each connection on Windows** the web server checks which account made the pipe, and does not let the other side act as itself.
- **Whenever you want:** `tools\windows\Test-NETWebServerPermissions.ps1` or `sudo tools/linux/test-permissions.sh`. Use it after every change by hand.

## Two details

- **Windows: moved files keep their permissions.** PHP receives an upload in its temporary folder and moves it into the site, where it would still have the permissions of the temporary folder. So the web server may read files there, but not list them. Programs that move files by themselves into the site from anywhere else have the same problem; copying does not.
- **Windows: `sidtype restricted`.** The service of a pool may write only where the service itself is named. Places that are open to every user, such as `C:\Windows\Temp`, are closed to it. With an account of your own (`-Account`) this is not possible.

## By hand on Windows

As administrator, for the pool `blog` with the site `D:\sites\blog`. The web server must be installed.

```powershell
$data = 'C:\ProgramData\NETWebServer'
$pool = 'NT SERVICE\NETWebServerPhp-blog'
$web  = 'NT SERVICE\NETWebServer'

# conf\php\blog.conf must exist; see docs/php.md. It needs "data" with the folder below.
Copy-Item netwebserver-php-host.exe 'C:\Program Files\NETWebServer'
sc.exe create NETWebServerPhp-blog start= auto obj= $pool binPath= "\`"C:\Program Files\NETWebServer\netwebserver-php-host.exe\`" --service --pool blog -c \`"$data\conf\php\blog.conf\`" -p \`"$data\`""
sc.exe privs NETWebServerPhp-blog SeChangeNotifyPrivilege
sc.exe sidtype NETWebServerPhp-blog restricted
sc.exe failure NETWebServerPhp-blog reset= 86400 actions= restart/1000/restart/5000/restart/60000

New-Item -ItemType Directory "$data\php\blog\temp", "$data\php\blog\sessions", "$data\php\blog\log"
icacls "$data\php" /inheritance:r /grant "SYSTEM:(OI)(CI)F" "Administrators:(OI)(CI)F"
icacls "$data\php\blog" /inheritance:r /grant "SYSTEM:(OI)(CI)F" "Administrators:(OI)(CI)F" "${pool}:(OI)(CI)M"
icacls "$data\php\blog\log" /grant "${web}:(OI)(CI)RX"
icacls "$data\php\blog\temp" /grant "${web}:(OI)(IO)R"
icacls "$data\conf\php\blog.conf" /inheritance:r /grant "SYSTEM:F" "Administrators:F" "${web}:R" "${pool}:R"

icacls D:\sites\blog /inheritance:d
icacls D:\sites\blog /remove:g Users Everyone "Authenticated Users"
icacls D:\sites\blog /grant "${web}:(OI)(CI)RX" "${pool}:(OI)(CI)RX"
icacls D:\sites\blog\uploads /grant "${pool}:(OI)(CI)M"
Start-Service NETWebServerPhp-blog
```

The names of groups depend on the language of Windows. The scripts use their numbers instead.

## By hand on Linux

```bash
useradd --system --user-group --no-create-home --home-dir /nonexistent --shell /usr/sbin/nologin netwebserver-php-blog
usermod -aG netwebserver-php-blog netwebserver        # then restart the web server

install -m 0755 netwebserver-php-host /usr/local/lib/netwebserver/
install -m 0644 tools/linux/netwebserver-php@.service /etc/systemd/system/
install -d -o root -g netwebserver -m 0751 /etc/netwebserver/php
chown root:netwebserver-php-blog /etc/netwebserver/php/blog.conf   # see docs/php.md; needs "data /var/lib/netwebserver-php/blog;"
chmod 0640 /etc/netwebserver/php/blog.conf

mkdir -p /etc/systemd/system/netwebserver-php@blog.service.d
printf '[Service]\nMemoryMax=2304M\nReadWritePaths="/srv/blog/uploads"\n' > /etc/systemd/system/netwebserver-php@blog.service.d/pool.conf

chgrp -hR netwebserver-php-blog /srv/blog
chmod -R g+rX,g-w,o-rwx /srv/blog
chown -hR netwebserver-php-blog /srv/blog/uploads
systemctl daemon-reload
systemctl enable --now netwebserver-php@blog
```

The service sees a system that is read-only except for its own folders, without the folder `/etc/netwebserver` apart from `php`, without the data of the web server and without the processes of others. It has no privileges and cannot get any. `systemd-analyze security` gives it 1.5 on a scale where 0 is best.

- **`mail()`** works only with a program that sends directly to a server, such as `msmtp`. The classic `sendmail` changes its account, which the service forbids.
- **Sites in `/home`** need `ProtectHome=read-only` in `pool.conf`, which the script adds. The folders above the site must let others pass (`chmod o+x`).
- **SELinux** has not been tested.
- **More rules of your own** belong into another file next to `pool.conf`, for example `IPAddressDeny=any` with `IPAddressAllow=` for a site that needs only its database.

## What this does not do

- PHP can use everything that its site can, such as the password of the database.
- Whoever can change PHP itself, or an extension, can run code in every pool. The scripts refuse a PHP that others than administrators can change.
- Scripts can connect to other computers and to services on this one.

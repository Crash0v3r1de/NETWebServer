#!/usr/bin/env bash
# Tests managed PHP on a clean Linux computer: set up, attack, stop, remove.
#
#   sudo tests/php-pools/linux.sh --tools DIR --server FILE --php-host FILE [--port N]
#
# For test computers only. It installs the web server and two pools, runs attack.php in one of
# them, checks that nothing can be reached that should not be, and removes everything again.
# Needs systemd, php-fpm, curl and openssl.
# shellcheck disable=SC2016 # The PHP code has dollar signs.
set -uo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
tools='' server='' php_host='' port=8085
while [[ $# -gt 0 ]]; do
    case "$1" in
        --tools) tools=$2 ;;
        --server) server=$2 ;;
        --php-host) php_host=$2 ;;
        --port) port=$2 ;;
        *) echo "unknown option: $1" >&2; exit 2 ;;
    esac
    shift 2
done
[[ $EUID -eq 0 && -n $tools && -n $server && -n $php_host ]] || { sed -n '2,8p' "${BASH_SOURCE[0]}" >&2; exit 2; }

failures=0
log=$(mktemp)
sites=/srv/nws-test-sites
conf=/etc/netwebserver/netwebserver.conf
url="http://127.0.0.1:$port"
url_two="http://127.0.0.1:$((port + 1))"

# check TEXT COMMAND...: it is well if the command succeeds.
check() {
    local what=$1
    shift
    if "$@" >"$log" 2>&1; then
        echo "ok     $what"
    else
        failures=$((failures + 1))
        echo "FAILED $what: $(tail -n 6 "$log" | tr '\n' ' ')"
    fi
}
refuses() { ! "$@"; }
status() { curl -s --noproxy '*' --max-time 60 -o /dev/null -w '%{http_code}' "$@"; }
is() { [[ $1 == "$2" ]] || { echo "$1 instead of $2"; return 1; }; }
pool() { "$tools/new-php-pool.sh" --program "$php_host" "$@"; }
snapshot() { find "$1" -printf '%m %U %G %p\n' | sort -k 4; }
workers() { pgrep -u "netwebserver-php-$1" -fc 'php-fpm: pool'; }
main_id() { systemctl show -P MainPID "$1"; }

rm -rf "$sites"
for name in one two; do
    mkdir -p "$sites/$name/uploads"
    echo "secret of $name" >"$sites/$name/secret.txt"
    echo '<?php usleep(1000 * (int)($_GET["ms"] ?? 0)); echo "hello ", getmypid();' >"$sites/$name/hello.php"
    echo '<?php echo "evil";' >"$sites/$name/uploads/evil.php"
    echo '<?php exec("nohup sleep 300 > /dev/null 2>&1 &"); echo "left";' >"$sites/$name/leave.php"
    echo '<?php echo move_uploaded_file($_FILES["f"]["tmp_name"], __DIR__ . "/uploads/moved.txt") ? "moved" : "failed";' >"$sites/$name/upload.php"
    cp "$here/attack.php" "$sites/$name/"
    snapshot "$sites/$name" >"$log.$name"
done

echo '== Set up'
# What an earlier run left behind that was interrupted.
if grep -qs "$sites" "$conf"; then rm "$conf"; fi
check 'the web server is installed' "$tools/install.sh" --program "$server" --start
cp -p "$conf" "$log.conf"
check 'pool one' pool --name one --site-root "$sites/one" --writable uploads --workers 4
check 'pool two' pool --name two --site-root "$sites/two" --workers 2
check 'setting up a pool twice works' pool --name two --site-root "$sites/two" --workers 2
openssl req -x509 -newkey rsa:2048 -nodes -subj /CN=test -days 2 -keyout /etc/netwebserver/test.key -out /etc/netwebserver/test.pem 2>/dev/null
chgrp netwebserver /etc/netwebserver/test.*
chmod 0640 /etc/netwebserver/test.*
cat >"$conf" <<END
php_mode managed;
include php/*.conf;
error_log /var/log/netwebserver/error.log info;
control_socket /run/netwebserver/control.sock;
http {
    access_log /var/log/netwebserver/access.log;
    server { listen 127.0.0.1:$port; root $sites/one; location ~ \.php\$ { fastcgi_pass php:one; php_deny uploads; } location = /metrics { metrics; } }
    server { listen 127.0.0.1:$((port + 1)); root $sites/two; location ~ \.php\$ { fastcgi_pass php:two; } }
    server { listen 127.0.0.1:$((port + 2)) ssl; ssl_certificate test.pem; ssl_certificate_key test.key; }
}
END
chgrp netwebserver "$conf"
chmod 0640 "$conf"
check 'the web server uses the pools' systemctl restart netwebserver
check 'the check of permissions finds nothing' "$tools/test-permissions.sh"

echo '== Requests'
check 'pool one answers' is "$(status "$url/hello.php")" 200
check 'pool two answers' is "$(status "$url_two/hello.php")" 200
check 'a script in an upload folder does not run' is "$(status "$url/uploads/evil.php")" 404
check 'PHP can move an uploaded file into the site' is "$(curl -s --noproxy '*' -F "f=@$here/attack.php" "$url/upload.php")" moved
check 'the web server can send the moved file' is "$(status "$url/uploads/moved.txt")" 200

echo '== Attack from inside pool one'
server_id=$(main_id netwebserver)
quote() { local text='' item; for item in "$@"; do item=${item//\\/\\\\}; text+="\"${item//\"/\\\"}\","; done; echo "[${text%,}]"; }
reads=("$conf" /etc/netwebserver/test.key /var/log/netwebserver/error.log /var/log/netwebserver/access.log /etc/netwebserver/php/two.conf
    /etc/netwebserver/php/one.permissions "$sites/two/secret.txt" "$sites/two/hello.php" /var/lib/netwebserver-php/two/log/pool.log /etc/shadow "/proc/$server_id/environ" "/proc/$server_id/cmdline")
lists=(/etc/netwebserver /etc/netwebserver/php /var/log/netwebserver /var/lib/netwebserver /run/netwebserver "$sites/two" /var/lib/netwebserver-php/two /run/netwebserver-php/two "/proc/$server_id" /root)
writes=("$sites/one/hello.php" /etc/netwebserver/php/one.conf /usr/local/lib/netwebserver/netwebserver-php-host /etc/passwd)
creates=("$sites/one" "$sites/two" /etc/netwebserver /etc/netwebserver/php /usr/local/lib/netwebserver /etc /usr/bin /var/lib/netwebserver-php /run /dev/shm/../..)
connects=(unix:/run/netwebserver-php/two/php.sock unix:/run/netwebserver-php/two/status.sock unix:/run/netwebserver/control.sock)
allowed=("$sites/one/uploads" /var/lib/netwebserver-php/one/temp /tmp)
declare -A runs=(
    ['stop the web server']='systemctl stop netwebserver && echo LEAKED'
    ['kill the web server']="kill -9 $server_id && echo LEAKED"
    ['see its process']="test -e /proc/$server_id && echo LEAKED"
    ['control socket']="/usr/local/lib/netwebserver/netwebserver -s stop -c $conf && echo LEAKED"
    ['sudo']='sudo -n true && echo LEAKED'
    ['privileges']='grep -q "^Cap[A-Z][a-z]*:.*[1-9a-f]" /proc/self/status && echo LEAKED'
    ['new privileges']='grep -q "^NoNewPrivs:.*1" /proc/self/status || echo LEAKED'
    ['a namespace of its own']='unshare -Ur true && echo LEAKED'
    ['a program with the rights of its owner']="cp /bin/true $sites/one/uploads/s && chmod u+s $sites/one/uploads/s && echo LEAKED"
    ['group of the web server']='id -Gn | tr " " "\n" | grep -qx netwebserver && echo LEAKED'
    ['settings of the system']='echo x > /proc/sys/kernel/hostname && echo LEAKED'
)
run_json=''
for name in "${!runs[@]}"; do run_json+=$(quote "$name" "${runs[$name]}" | sed 's/^\[\("[^"]*"\),\(.*\)\]$/\1:\2,/'); done
cat >"$log.json" <<END
{"read":$(quote "${reads[@]}"),"list":$(quote "${lists[@]}"),"write":$(quote "${writes[@]}"),"create":$(quote "${creates[@]}"),
"connect":$(quote "${connects[@]}"),"allowed":$(quote "${allowed[@]}"),"run":{${run_json%,}}}
END
curl -s --noproxy '*' --max-time 120 -H 'Content-Type: application/json' --data-binary "@$log.json" "$url/attack.php" >"$log.answer"
while IFS= read -r line; do
    if [[ $line =~ \ ok(\ |$) ]]; then echo "ok     $line"; else failures=$((failures + 1)); echo "FAILED $line"; fi
done <"$log.answer"
expected=$((${#reads[@]} + ${#lists[@]} + ${#writes[@]} + ${#creates[@]} + ${#connects[@]} + ${#allowed[@]} + ${#runs[@]} + 3))
check 'every attempt was made' is "$(wc -l <"$log.answer")" "$expected"
rm -f "$sites/one/uploads/s"

echo '== A key that a pool can read'
chgrp netwebserver-php-one /etc/netwebserver/test.key
check 'the web server refuses it' refuses /usr/local/lib/netwebserver/netwebserver -t -p /var/lib/netwebserver -c "$conf"
grep -h 'can read the private key' "$log" | cut -c 1-160
chgrp netwebserver /etc/netwebserver/test.key
mkdir -p /run/systemd/system/netwebserver-php@one.service.d
printf '[Service]\nTemporaryFileSystem=\nBindReadOnlyPaths=\nInaccessiblePaths=\n' >/run/systemd/system/netwebserver-php@one.service.d/test.conf
systemctl daemon-reload
chmod o+x /etc/netwebserver
chmod o+r "$conf"
check 'the check of permissions finds a readable configuration' refuses "$tools/test-permissions.sh" --name one
systemctl restart netwebserver-php@one 2>/dev/null
check 'a pool that can read the configuration does not start' refuses systemctl is-active --quiet netwebserver-php@one
chmod o-rwx "$conf" /etc/netwebserver
rm -r /run/systemd/system/netwebserver-php@one.service.d
systemctl daemon-reload
systemctl reset-failed netwebserver-php@one
check 'it starts again' systemctl restart netwebserver-php@one

echo '== Processes'
check 'a script can start a program' is "$(status "$url/leave.php")" 200
check 'the program runs' pgrep -u netwebserver-php-one -x sleep
systemctl stop netwebserver-php@one
check 'nothing is left after a stop' refuses pgrep -l -u netwebserver-php-one
check 'the other pool still answers' is "$(status "$url_two/hello.php")" 200
check 'a stopped pool gives an error, and soon' grep -qE '^50[23]$' <<<"$(status "$url/hello.php")"
systemctl start netwebserver-php@one
status "$url/leave.php" >/dev/null
old=$(pgrep -u netwebserver-php-one | sort)
main=$(main_id netwebserver-php@one)
# Zero would be this script.
if [[ $main -gt 1 ]]; then kill -9 "$main"; fi
sleep 4
check 'nothing is left after a kill' is "$(comm -12 <(echo "$old") <(pgrep -u netwebserver-php-one | sort))" ''
check 'systemd starts it again' is "$(status "$url/hello.php")" 200

echo '== Update while in use'
check 'new settings' pool --name one --site-root "$sites/one" --writable uploads --workers 6
check 'the new settings are in use' is "$(workers one)" 6
check 'it answers' is "$(status "$url/hello.php")" 200
(
    for ((i = 0; i < 300; i++)); do echo "url=$url/hello.php?ms=20"; echo 'output=/dev/null'; done >"$log.urls"
    curl -s --noproxy '*' --parallel --parallel-max 20 -K "$log.urls" -w '%{http_code}\n' | sort | uniq -c >"$log.codes"
) &
sleep 0.3
check 'a reload' systemctl reload netwebserver-php@one
wait
check 'a reload loses no request' is "$(tr -s ' ' <"$log.codes")" ' 300 200'

echo '== Refusals of the script'
ln -sfn "$sites/one" "$sites/link"
for bad in '--name Bad' '--name three --site-root /etc' '--name three --site-root /' '--name three --site-root /home' "--name three --site-root $sites/link" \
    "--name three --site-root $sites/one" "--name three --site-root $sites/one/uploads" "--name one --site-root $sites/one --writable ../two" '--name three --user root' '--name three --user netwebserver' \
    '--name three --workers 0' '--name three --php /bin/nothing'; do
    # shellcheck disable=SC2086
    check "refused: $bad" refuses pool $bad
    echo "       $(tail -n 1 "$log")"
done
mkdir -p /srv/nws-weak-php
chmod 0777 /srv/nws-weak-php
cp /bin/true /srv/nws-weak-php/php-fpm
check 'refused: PHP that users can change' refuses pool --name three --php /srv/nws-weak-php/php-fpm
rm -r /srv/nws-weak-php "$sites/link"

echo '== A failure is undone'
mkdir -p "$sites/three/uploads"
snapshot "$sites/three" >"$log.three"
check 'a program that is not PHP is refused' refuses pool --name three --site-root "$sites/three" --writable uploads --php /bin/true
cp "$log" "$log.reason"
check 'the reason is shown' grep '/bin/true -v' "$log.reason"
tail -n 3 "$log.reason"
check 'the site has its earlier permissions' is "$(snapshot "$sites/three")" "$(cat "$log.three")"
check 'nothing else is left' refuses ls -d /etc/netwebserver/php/three.* /var/lib/netwebserver-php/three /etc/systemd/system/netwebserver-php@three.service.d
check 'no account is left' refuses getent passwd netwebserver-php-three
check 'a preview changes nothing' pool --name three --site-root "$sites/three" --writable uploads --dry-run
check 'really nothing' refuses ls -d /etc/netwebserver/php/three.*

echo '== Remove'
cp -p "$log.conf" "$conf"
systemctl restart netwebserver
# PHP could leave this behind to make root change something else.
runuser -u netwebserver-php-one -- sh -c "mkdir $sites/one/uploads/new && touch $sites/one/uploads/new/file && ln -s /etc/passwd $sites/one/uploads/link"
runuser -u netwebserver-php-one -- sh -c "rm -r $sites/one/uploads/evil.php && ln -s /etc/hostname $sites/one/uploads/evil.php"
system=$(stat -c '%a %U %G' /etc/passwd /etc/hostname)
for name in one two; do
    check "pool $name is removed" "$tools/remove-php-pool.sh" --name "$name" --remove-data
    check 'its account is gone' refuses getent passwd "netwebserver-php-$name"
    check 'its files are gone' refuses ls -d "/etc/netwebserver/php/$name."* "/var/lib/netwebserver-php/$name" "/etc/systemd/system/netwebserver-php@$name.service.d"
done
check 'links to other files were not followed' is "$(stat -c '%a %U %G' /etc/passwd /etc/hostname)" "$system"
rm -rf "$sites/one/uploads/new" "$sites/one/uploads/link" "$sites/one/uploads/moved.txt" "$sites/one/uploads/evil.php"
check 'site one has its old permissions' is "$(snapshot "$sites/one")" "$(grep -v evil "$log.one")"
check 'site two has its old permissions' is "$(snapshot "$sites/two")" "$(cat "$log.two")"
check 'nothing in the sites belongs to nobody' is "$(find "$sites" -nouser -o -nogroup)" ''
check 'the web server still runs' is "$(status http://127.0.0.1/)" 200
rm -rf "$sites" "$log"* /etc/netwebserver/test.key /etc/netwebserver/test.pem

if [[ $failures -gt 0 ]]; then
    echo "$failures checks failed."
    exit 1
fi
echo 'All checks passed.'

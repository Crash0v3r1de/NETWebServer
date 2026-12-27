#!/usr/bin/env bash
# Sets up PHP for one site: a systemd service with its own account, its folders and permissions.
#
#   sudo tools/linux/new-php-pool.sh --name NAME [--site-root DIR] [options]
#
#   --name NAME         up to 15 of a-z, 0-9 and "-", starting with a letter
#   --site-root DIR     the folder with the site; other users of the computer can no longer read it
#   --writable DIR      a folder inside the site that PHP may write to; may be repeated
#   --writable-code     let PHP change its own program files, which WordPress needs to update itself,
#                       and which lets every attacker who finds a hole in the site stay there
#   --php FILE          php-fpm or php-cgi (default: the newest php-fpm in /usr/sbin)
#   --ini FILE          a php.ini to use instead of the one of PHP
#   --workers N         requests at the same time (default 8)
#   --max-requests N    replace a worker after this many requests (default 500)
#   --memory-limit MB   for each script (default 256)
#   --memory-max MB     for the whole pool (default: all workers at their limit, and 256 more)
#   --user NAME         an existing account to use instead of a new one
#   --program FILE      the published netwebserver-php-host
#   --no-start          do not start the service; the separation is then not proved
#   --dry-run           only show what would be done; needs no privileges
#
# The service runs as "netwebserver-php-NAME", which has no password, shell or home directory. It
# can read the site, write to the folders named with --writable, and cannot read the configuration,
# keys, logs or cache of the web server. If it finds that it can, it refuses to start, and
# everything this run has changed is undone. Run it again to change settings or to update.
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
root="$(cd "$here/../.." && pwd)"
arch="$([[ "$(uname -m)" == aarch64 ]] && echo arm64 || echo x64)"

name='' site='' php='' ini='' user='' memory_max=''
workers=8 max_requests=500 memory_limit=256
writable=()
code=no start=yes dry=no
program="$root/artifacts/linux/publish/NETWebServer.PhpHost/release_linux-$arch/netwebserver-php-host"
# The archive that tools/build/package.sh makes has the programs next to this script.
[[ ! -x "$here/bin/netwebserver-php-host" ]] || program="$here/bin/netwebserver-php-host"

while [[ $# -gt 0 ]]; do
    case "$1" in
        --writable-code) code=yes; shift; continue ;;
        --no-start) start=no; shift; continue ;;
        --dry-run) dry=yes; shift; continue ;;
        -h | --help) sed -n '2,27p' "${BASH_SOURCE[0]}"; exit 0 ;;
    esac
    [[ $# -ge 2 && -n $2 ]] || { echo "unknown option, or no value: $1" >&2; exit 2; }
    case "$1" in
        --name) name=$2 ;;
        --site-root) site=$2 ;;
        --writable) writable+=("$2") ;;
        --php) php=$2 ;;
        --ini) ini=$2 ;;
        --workers) workers=$2 ;;
        --max-requests) max_requests=$2 ;;
        --memory-limit) memory_limit=$2 ;;
        --memory-max) memory_max=$2 ;;
        --user) user=$2 ;;
        --program) program=$2 ;;
        *) echo "unknown option: $1" >&2; exit 2 ;;
    esac
    shift 2
done

# shellcheck source=tools/linux/php-pool.common.sh
. "$here/php-pool.common.sh"
# shellcheck source=tools/linux/selinux.common.sh
. "$here/selinux.common.sh"
[[ $packaged == no ]] || program="$program_dir/netwebserver-php-host"

# --- Checks. Nothing is changed before all of them have passed. ---

check_name "$name"
check_root
check_number() {
    if [[ ! $2 =~ ^[1-9][0-9]{0,6}$ ]] || (( $2 < $3 || $2 > $4 )); then fail "$1 must be a number from $3 to $4, not \"$2\"."; fi
}
check_number --workers "$workers" 1 200
check_number --max-requests "$max_requests" 1 1000000
check_number --memory-limit "$memory_limit" 8 65536
[[ -n $memory_max ]] || memory_max=$((workers * memory_limit + 256))
check_number --memory-max "$memory_max" 64 9999999
check_text() {
    # These go into the configuration and the unit in quotation marks.
    # shellcheck disable=SC1001
    [[ $1 != *[\"\$\{\}\;\%\\]* && $1 != *[[:cntrl:]]* ]] || fail "The path $1 has a character that cannot be used in the configuration."
}

[[ -d /run/systemd/system || $dry == yes ]] || fail "This needs systemd. Without it, run PHP-FPM yourself and use \"php_mode standalone\"."
if ! getent passwd "$web_user" >/dev/null && [[ $dry == no ]]; then
    fail "The web server is not installed. Run tools/linux/install.sh first."
fi
[[ -x $program ]] || fail "The program was not found at $program. Run tools/build/publish.sh first, or use --program."

if [[ -z $php ]]; then
    php=$(find /usr/sbin/ -maxdepth 1 -name 'php-fpm*' 2>/dev/null | sort -V | tail -n 1)
    [[ -n $php ]] || fail "There is no php-fpm in /usr/sbin. Install the package php-fpm, or name the program with --php."
fi
for file in "$php" ${ini:+"$ini"}; do
    [[ -f $file ]] || fail "There is no $file."
    [[ $file == /* ]] || fail "$file must be an absolute path."
    check_text "$file"
    for path in "$file" "$(realpath -e -- "$file")"; do
        # Whoever can change PHP can run any code in every pool.
        unsafe=$(find_unsafe "$path")
        [[ -z $unsafe ]] || fail "$unsafe can be changed by others than root, who could then run any code as a PHP pool."
    done
done

own_user="netwebserver-php-$name"
if [[ -n $user && $user != "$own_user" ]]; then
    getent passwd -- "$user" >/dev/null || fail "There is no account $user."
    [[ $user =~ ^[a-zA-Z0-9_][a-zA-Z0-9_.-]*$ && $(id -u -- "$user") -ne 0 && $user != "$web_user" ]] ||
        fail "$user cannot run PHP: it is root or the account of the web server."
    for member in $(id -Gn -- "$user"); do
        case "$member" in
            root | sudo | wheel | admin | docker | lxd | incus | libvirt | disk | shadow | "$web_user")
                fail "$user cannot run PHP: the group $member gives it rights that reach further." ;;
        esac
    done
    group=$(id -gn -- "$user")
else
    user=$own_user group=$own_user
fi

writable_paths=()
if [[ -n $site ]]; then
    given=$(realpath -sm -- "$site")
    [[ -d $given ]] || fail "There is no folder $site."
    site=$(realpath -e -- "$given")
    [[ $site == "$given" ]] || fail "$given goes through a link. Permissions must not be changed through links; name the real folder, $site."
    check_text "$site"
    case "$site" in
        / | /home | /srv | /opt | /var | /var/www | /var/lib | /mnt | /media) fail "$site cannot be a site: it holds more than one." ;;
        /etc | /etc/* | /usr | /usr/* | /bin | /bin/* | /sbin | /sbin/* | /lib | /lib/* | /lib64 | /lib64/* | /boot | /boot/* | /dev | /dev/* | /proc | /proc/* | /sys | /sys/* | \
            /run | /run/* | /root | /root/* | /tmp | /tmp/* | /var/tmp | /var/tmp/* | /var/log | /var/log/* | /var/lib/netwebserver* | /var/lib/systemd* | /var/lib/dpkg* | /var/lib/rpm*)
            fail "$site cannot be a site: it belongs to the system." ;;
    esac
    [[ $(getent passwd | cut -d: -f6 | grep -cxF -- "$site") -eq 0 ]] || fail "$site cannot be a site: it is the home directory of a user."
    for other in "$pool_config_dir"/*.permissions; do
        other=$(basename -- "$other" .permissions)
        [[ $other == '*' || $other == "$name" ]] && continue
        other_site=$(site_of "$other")
        [[ -z $other_site || ("$site/" != "$other_site/"* && "$other_site/" != "$site/"*) ]] ||
            fail "$site belongs to the pool $other already, which has $other_site. Every site needs a folder of its own."
    done
    old_site=$(site_of "$name")
    [[ -z $old_site || $old_site == "$site" ]] || fail "The pool $name has the site $old_site. Remove the pool first, or choose another name."
    for folder in ${writable[@]+"${writable[@]}"}; do
        if [[ $folder == /* ]]; then path=$(realpath -sm -- "$folder"); else path=$(realpath -sm -- "$site/$folder"); fi
        [[ $path == "$site/"* ]] || fail "--writable $folder is not inside $site."
        [[ $(realpath -m -- "$path") == "$path" ]] || fail "--writable $folder goes through a link."
        [[ ! -e $path || -d $path ]] || fail "--writable $folder is not a folder."
        check_text "$path"
        writable_paths+=("$path")
    done
elif [[ ${#writable[@]} -gt 0 || $code == yes ]]; then
    fail "--writable and --writable-code need --site-root."
fi

# --- Changes. Each one adds how to undo it. ---

service="netwebserver-php@$name.service"
conf="$pool_config_dir/$name.conf"
drop_in="$unit_dir/$service.d"
data="$data_parent/$name"
list=$(permissions_file "$name")
backup=''
undo=()
finish() {
    local result=$?
    trap - EXIT
    set +e
    if [[ $result -ne 0 && $dry == no && ${#undo[@]} -gt 0 ]]; then
        echo "== Undoing the changes" >&2
        for ((i = ${#undo[@]} - 1; i >= 0; i--)); do
            ${undo[i]}
        done
        systemctl daemon-reload
        [[ -z $was_active ]] || systemctl restart "$service"
    fi
    [[ -z $backup ]] || rm -rf "$backup"
    exit "$result"
}
trap finish EXIT
backup=$(mktemp -d)
was_active=''
if [[ $dry == no ]] && systemctl is-active --quiet "$service"; then was_active=yes; fi

put_back_files() {
    if [[ -e $backup/conf ]]; then cp -p "$backup/conf" "$conf"; else rm -f "$conf"; fi
    rm -rf "$drop_in"
    if [[ -d $backup/drop_in ]]; then cp -pr "$backup/drop_in" "$drop_in"; fi
}
remove_account() { userdel "$own_user"; }
leave_group() { gpasswd -d "$web_user" "$group" >/dev/null; }
remove_data() { rm -rf "$data"; }
stop_service() { systemctl disable --now "$service" 2>/dev/null; systemctl reset-failed "$service" 2>/dev/null; }
put_back_site() { restore_site "$backup/site" "$user" "$group"; }
forget_site() { rm -f "$list"; }

echo "== Account $user"
if ! getent passwd -- "$user" >/dev/null; then
    run useradd --system --user-group --no-create-home --home-dir /nonexistent --shell /usr/sbin/nologin "$user"
    undo+=(remove_account)
fi
joined=no
if [[ " $(id -Gn "$web_user" 2>/dev/null || true) " != *" $group "* ]]; then
    # The socket and the site are open to the group. The pool is never in the group of the web server.
    run usermod -aG "$group" "$web_user"
    undo+=(leave_group)
    joined=yes
fi

echo "== Program in $program_dir"
if ! cmp -s "$program" "$program_dir/netwebserver-php-host"; then
    # Pools that run keep the old file until they are restarted.
    run install -o root -g root -m 0755 "$program" "$program_dir/netwebserver-php-host.new"
    run mv -f "$program_dir/netwebserver-php-host.new" "$program_dir/netwebserver-php-host"
    selinux_label_programs "$program_dir"
fi

echo "== Configuration in $conf"
run install -d -o root -g "$web_user" -m 0751 "$pool_config_dir"
[[ ! -e $conf || $dry == yes ]] || cp -p "$conf" "$backup/conf"
[[ ! -d $drop_in || $dry == yes ]] || cp -pr "$drop_in" "$backup/drop_in"
undo+=(put_back_files)
{
    echo '# Made by tools/linux/new-php-pool.sh. The account of the pool can read this file, so keep passwords out of it.'
    echo "php_pool $name {"
    echo "    binary        \"$php\";"
    [[ -z $ini ]] || echo "    ini           \"$ini\";"
    echo "    workers       $workers;"
    echo "    max_requests  $max_requests;"
    echo "    memory_limit  ${memory_limit}m;"
    echo "    data          \"$data\";"
    [[ $user == "$own_user" ]] || echo "    account       $user;"
    echo '}'
} | write_file "$conf" 0640 "$group"

echo "== Service $service"
if [[ $packaged == no ]]; then
    write_file "$unit_dir/netwebserver-php@.service" 0644 root <"$here/netwebserver-php@.service"
fi
run install -d -o root -g root -m 0755 "$drop_in"
{
    echo '# Made by tools/linux/new-php-pool.sh, which overwrites it. Put your own changes into another file.'
    echo '[Service]'
    echo "MemoryMax=${memory_max}M"
    [[ $user == "$own_user" ]] || printf 'User=%s\nGroup=%s\n' "$user" "$group"
    [[ $site != /home/* ]] || echo 'ProtectHome=read-only'
    if [[ $code == yes ]]; then
        echo "ReadWritePaths=\"$site\""
    else
        for path in ${writable_paths[@]+"${writable_paths[@]}"}; do echo "ReadWritePaths=\"$path\""; done
    fi
} | write_file "$drop_in/pool.conf" 0644 root
run systemctl daemon-reload
[[ -e $data ]] || undo+=(remove_data)

if [[ -n $site ]]; then
    echo "== Permissions of $site"
    # Nothing may move files around while their permissions change.
    [[ -z $was_active ]] || run systemctl stop "$service"
    if [[ $dry == no ]]; then
        find "$site" -xdev -printf '%m %U %G %p\0' >"$backup/site"
        undo+=(put_back_site)
        if [[ ! -e $list ]]; then
            undo+=(forget_site)
            write_file "$list" 0600 root <"$backup/site"
        fi
    fi
    skip=()
    for path in ${writable_paths[@]+"${writable_paths[@]}"}; do
        run mkdir -p -- "$path"
        skip+=(-path "$path" -prune -o)
    done
    run chgrp -hR -- "$group" "$site"
    if [[ $code == yes ]]; then
        run chown -hR -- "$user" "$site"
        run chmod -R u+rwX,g+rX,g-w,o-rwx -- "$site"
    else
        # What PHP wrote itself, while it could change the code, goes back to root.
        run find "$site" -xdev ${skip[@]+"${skip[@]}"} -user "$user" -exec chown -h root -- '{}' +
        run find "$site" -xdev ${skip[@]+"${skip[@]}"} ! -type l -exec chmod g+rX,g-w,o-rwx -- '{}' +
        for path in ${writable_paths[@]+"${writable_paths[@]}"}; do
            run chown -hR -- "$user" "$path"
            run chmod -R u+rwX,g+rX,g-w,o-rwx -- "$path"
        done
    fi
    if [[ $dry == no ]]; then
        for account in "$user" "$web_user"; do
            can_read "$account" "$site" ||
                fail "$account cannot reach $site. Every folder above it must allow others to pass (chmod o+x)."
        done
    fi
fi

if [[ $start == yes ]]; then
    echo "== Start, which also proves the separation"
    [[ -n $was_active ]] || undo+=(stop_service)
    since=$(date '+%Y-%m-%d %H:%M:%S')
    run systemctl reset-failed "$service" 2>/dev/null || true
    run systemctl enable --quiet "$service"
    if ! run systemctl restart "$service"; then
        systemctl stop "$service" || true
        echo "The service did not start:" >&2
        journalctl -u "$service" --since "$since" --no-pager -o cat | grep -F 'netwebserver-php-host:' | sort -u >&2 || true
        exit 1
    fi
fi

[[ $dry == no ]] || exit 0
[[ $code == no ]] || echo "Warning: PHP can change its own program files. A hole in the site is then a way to stay in it."
echo
echo "The pool \"$name\" is ready. It runs as $user."
echo 'To use it, netwebserver.conf needs these lines outside of "http", once for all pools:'
echo
echo '    php_mode managed;'
echo '    include  php/*.conf;'
echo
echo 'and the site needs a location for PHP:'
echo
echo "    root ${site:-/path/of/the/site};"
echo '    location ~ \.php$ {'
echo "        fastcgi_pass php:$name;"
if [[ ${#writable[@]} -gt 0 ]]; then
    printf '        php_deny    '
    for path in "${writable_paths[@]}"; do printf ' "%s"' "${path#"$site/"}"; done
    echo ';'
fi
echo '    }'
echo
if [[ $joined == yes ]]; then
    echo "Then: systemctl restart netwebserver"
    echo "A reload is not enough this time, because the web server has joined the group $group."
else
    echo "Then: systemctl reload netwebserver"
fi
echo "Log of PHP: $data/log/pool.log"

#!/usr/bin/env bash
# Checks the permissions of the web server and its PHP pools. Changes nothing.
#
#   sudo tools/linux/test-permissions.sh [--name NAME]
#
#   --name NAME  check only this pool
#
# Shows one line for each check, and ends with code 1 if something is open that should not be. Run
# it again after changing permissions by hand.
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
only=''
while [[ $# -gt 0 ]]; do
    case "$1" in
        --name) only="${2:?--name needs a value}"; shift 2 ;;
        -h | --help) sed -n '2,9p' "${BASH_SOURCE[0]}"; exit 0 ;;
        *) echo "unknown option: $1" >&2; exit 2 ;;
    esac
done
# shellcheck source=tools/linux/php-pool.common.sh
. "$here/php-pool.common.sh"
check_root
[[ -z $only ]] || check_name "$only"

failures=0
# check TEXT DETAIL: it is well if there is no detail.
check() {
    if [[ -z $2 ]]; then
        echo "ok     $1"
    else
        echo "FAILED $1: $(head -n 5 <<<"$2" | paste -sd ' ')"
        failures=$((failures + 1))
    fi
}
# What an account can use below a folder. Asks the system as that account, so groups, access lists
# and folders above all count.
usable() {
    local account=$1
    shift
    runuser -u "$account" -- find "$@" 2>/dev/null | head -n 5 || true
}

echo '== Web server'
getent passwd "$web_user" >/dev/null || fail 'The web server is not installed.'
check 'it does not run as root' "$([[ $(id -u "$web_user") -ne 0 ]] || echo 'user 0')"
for file in "$program_dir"/netwebserver*; do
    check "only root can change $file" "$(find_unsafe "$file")"
done
check "it cannot change its configuration" "$(usable "$web_user" "$config_dir" -writable)"
check "other users have no access to $config_dir" "$(usable nobody "$config_dir" -mindepth 1 -readable; usable nobody "$config_dir" -maxdepth 0 -readable)"
for folder in /var/log/netwebserver /var/lib/netwebserver /run/netwebserver; do
    [[ ! -e $folder ]] || check "other users have no access to $folder" "$(usable nobody "$folder" -maxdepth 0 -readable)"
done

for conf in "$pool_config_dir"/*.conf; do
    [[ -e $conf ]] || continue
    name=$(basename -- "$conf" .conf)
    [[ -z $only || $only == "$name" ]] || continue
    service="netwebserver-php@$name.service"
    user=$(systemctl show -P User "$service")
    group=$(systemctl show -P Group "$service")
    echo "== Pool $name, which runs as $user"
    if ! getent passwd -- "$user" >/dev/null; then
        check 'its account exists' "$user"
        continue
    fi
    check 'its account is neither root nor the web server' "$([[ $(id -u -- "$user") -ne 0 && $user != "$web_user" ]] || echo "$user")"
    check 'it is in no other group' "$(id -Gn -- "$user" | tr ' ' '\n' | grep -vxF -- "$group" || true)"
    check 'only the web server is in its group' "$(getent group -- "$group" | cut -d: -f4 | tr ',' '\n' | grep -vxF -e "$web_user" -e "$user" -e '' || true)"
    check 'the web server is in its group' "$(id -Gn "$web_user" | tr ' ' '\n' | grep -qxF -- "$group" || echo "$web_user is not in $group")"
    check 'the service can get no privileges' "$([[ $(systemctl show -P NoNewPrivileges "$service") == yes && -z $(systemctl show -P CapabilityBoundingSet "$service") ]] || echo "see systemctl cat $service")"
    # Outside of the service, which hides even more.
    check "it cannot read the configuration and keys" "$(usable "$user" "$config_dir" -type f -readable ! -path "$conf"; ! can_read "$user" "$config_dir/netwebserver.conf" || echo "$config_dir/netwebserver.conf")"
    check 'it cannot change its settings' "$(usable "$user" "$conf" -writable)"
    for folder in /var/log/netwebserver /var/lib/netwebserver /run/netwebserver; do
        [[ ! -e $folder ]] || check "it has no access to $folder" "$(usable "$user" "$folder" -maxdepth 0 \( -readable -o -executable \))"
    done
    php=$(sed -n 's/^ *binary *"\(.*\)";$/\1/p' "$conf")
    [[ -z $php ]] || check "only root can change $php" "$(find_unsafe "$(realpath -e -- "$php")")"

    site=$(site_of "$name")
    for other_conf in "$pool_config_dir"/*.conf; do
        other=$(basename -- "$other_conf" .conf)
        [[ $other != "$name" ]] || continue
        check "it has no access to the pool $other" "$(usable "$user" "$other_conf" -readable
            for folder in "$data_parent/$other" "/run/netwebserver-php/$other" "$(site_of "$other")"; do
                [[ -z $folder || ! -e $folder ]] || usable "$user" "$folder" -maxdepth 0 \( -readable -o -executable \)
            done)"
    done
    [[ -n $site && -d $site ]] || continue
    check "other users have no access to $site" "$(usable nobody "$site" -maxdepth 0 \( -readable -o -executable \))"
    if [[ -n $(usable "$user" "$site" -maxdepth 0 -writable) ]]; then
        echo "note   PHP can change its own program files in $site"
    else
        while IFS= read -r folder; do
            [[ -z $folder ]] || echo "note   PHP can write to $folder; \"php_deny\" must name it"
        done < <(usable "$user" "$site" -writable -prune)
    fi
done

if [[ $failures -gt 0 ]]; then
    echo "$failures checks failed."
    exit 1
fi
echo 'Everything is as it should be.'

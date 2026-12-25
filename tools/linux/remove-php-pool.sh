#!/usr/bin/env bash
# Removes a PHP pool that new-php-pool.sh made: the service, its settings and its account.
#
#   sudo tools/linux/remove-php-pool.sh --name NAME [--remove-data] [--dry-run]
#
#   --remove-data  also delete the sessions, temporary files and log of the pool
#   --dry-run      only show what would be done
#
# The site stays, and gets back the permissions that it had before. Without --remove-data the
# account stays too, because it owns the data. Take the pool out of netwebserver.conf first.
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
name='' data_too=no dry=no
while [[ $# -gt 0 ]]; do
    case "$1" in
        --name) name="${2:?--name needs a value}"; shift 2 ;;
        --remove-data) data_too=yes; shift ;;
        --dry-run) dry=yes; shift ;;
        -h | --help) sed -n '2,10p' "${BASH_SOURCE[0]}"; exit 0 ;;
        *) echo "unknown option: $1" >&2; exit 2 ;;
    esac
done
# shellcheck source=tools/linux/php-pool.common.sh
. "$here/php-pool.common.sh"
check_name "$name"
check_root

service="netwebserver-php@$name.service"
conf="$pool_config_dir/$name.conf"
own_user="netwebserver-php-$name"
list=$(permissions_file "$name")
[[ $dry == yes || -e $conf || -d $unit_dir/$service.d ]] || fail "There is no pool $name."
user=$own_user group=$own_user
if [[ -r $unit_dir/$service.d/pool.conf ]]; then
    # An account that existed before the pool.
    user=$(sed -n 's/^User=//p' "$unit_dir/$service.d/pool.conf") group=$(sed -n 's/^Group=//p' "$unit_dir/$service.d/pool.conf")
    user=${user:-$own_user} group=${group:-$own_user}
fi

echo "== Service $service"
run systemctl disable --quiet --now "$service"
run systemctl reset-failed "$service" 2>/dev/null || true
run rm -rf "$unit_dir/$service.d"

echo "== Permissions of the site"
if [[ $dry == yes ]]; then
    echo "would restore: $(site_of "$name")"
else
    restore_site "$list" "$user" "$group"
fi
run rm -f "$list" "$conf"

if [[ $data_too == yes ]]; then
    echo "== Data in $data_parent/$name"
    run rm -rf "${data_parent:?}/$name"
fi

echo "== Account"
if id -nG "$web_user" 2>/dev/null | grep -qwF -- "$group"; then
    run gpasswd -d "$web_user" "$group" >/dev/null
fi
if [[ $data_too == yes && $user == "$own_user" ]] && getent passwd "$own_user" >/dev/null; then
    run userdel "$own_user"
elif [[ $user == "$own_user" ]]; then
    echo "Kept: $data_parent/$name and the account $own_user, which owns it. --remove-data deletes them."
fi

if [[ $packaged == no && -z $(find "$pool_config_dir" -name '*.conf' -print -quit 2>/dev/null) ]]; then
    run rm -f "$unit_dir/netwebserver-php@.service" "$program_dir/netwebserver-php-host"
fi
run systemctl daemon-reload

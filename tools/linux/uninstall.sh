#!/usr/bin/env bash
# Removes the NETWebServer service and program.
#
#   sudo tools/linux/uninstall.sh [--remove-data] [--dry-run]
#
#   --remove-data  also delete the configuration with its keys, the logs and the account
#   --dry-run      only show what would be done
#
# Web pages in /var/www are never deleted.
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=tools/linux/selinux.common.sh
. "$here/selinux.common.sh"

data=no
dry=no
while [[ $# -gt 0 ]]; do
    case "$1" in
        --remove-data) data=yes; shift ;;
        --dry-run) dry=yes; shift ;;
        -h | --help) sed -n '2,9p' "${BASH_SOURCE[0]}"; exit 0 ;;
        *) echo "unknown option: $1" >&2; exit 2 ;;
    esac
done

run() {
    if [[ $dry == yes ]]; then
        printf 'would run:'; printf ' %q' "$@"; echo
    else
        "$@"
    fi
}

if [[ $dry == no && $EUID -ne 0 ]]; then
    echo "This needs root. Use sudo, or --dry-run to see what it does." >&2
    exit 1
fi

# Only the script for pools can give sites their old permissions back.
pools=''
[[ ! -d /etc/netwebserver/php ]] || pools=$(find /etc/netwebserver/php -name '*.conf' -exec basename {} .conf \; | sort | paste -sd ' ')
if [[ -n $pools ]]; then
    echo "Remove the PHP pools first, with tools/linux/remove-php-pool.sh --name NAME: $pools" >&2
    exit 1
fi

if [[ -e /etc/systemd/system/netwebserver.service ]]; then
    run systemctl disable --now netwebserver
    run rm -f /etc/systemd/system/netwebserver.service
    run systemctl daemon-reload
fi

run rm -rf /usr/local/lib/netwebserver
selinux_forget_programs /usr/local/lib/netwebserver
if [[ $data == yes ]]; then
    run rm -rf /etc/netwebserver /var/log/netwebserver /var/lib/netwebserver
    if getent passwd netwebserver >/dev/null; then
        run userdel netwebserver
    fi
else
    echo "Kept: /etc/netwebserver, /var/log/netwebserver, /var/lib/netwebserver and the account. --remove-data deletes them."
fi

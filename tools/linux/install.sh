#!/usr/bin/env bash
# Installs or updates NETWebServer as a systemd service with its own account.
#
#   sudo tools/linux/install.sh [--program FILE] [--start] [--dry-run]
#
#   --program FILE  the published program (default: the one that tools/build/publish.sh made)
#   --start         start the service now, and at every boot
#   --dry-run       only show what would be done; needs no privileges
#
# An existing configuration is never changed. Running it again updates the program and the unit.
set -euo pipefail

account=netwebserver
program_dir=/usr/local/lib/netwebserver
config_dir=/etc/netwebserver
site_dir=/var/www/netwebserver
unit=/etc/systemd/system/netwebserver.service

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
root="$(cd "$here/../.." && pwd)"
arch="$([[ "$(uname -m)" == aarch64 ]] && echo arm64 || echo x64)"
program="$root/artifacts/linux/publish/NETWebServer.Server/release_linux-$arch/netwebserver"
# The archive that tools/build/package.sh makes has the programs next to this script.
[[ ! -x "$here/bin/netwebserver" ]] || program="$here/bin/netwebserver"
start=no
dry=no

while [[ $# -gt 0 ]]; do
    case "$1" in
        --program) program="${2:?--program needs a file}"; shift 2 ;;
        --start) start=yes; shift ;;
        --dry-run) dry=yes; shift ;;
        -h | --help) sed -n '2,11p' "${BASH_SOURCE[0]}"; exit 0 ;;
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

# shellcheck source=tools/linux/selinux.common.sh
. "$here/selinux.common.sh"

if [[ $dry == no && $EUID -ne 0 ]]; then
    echo "This needs root. Use sudo, or --dry-run to see what it does." >&2
    exit 1
fi

if [[ ! -x "$program" ]]; then
    echo "The program was not found at $program. Run tools/build/publish.sh first, or use --program." >&2
    exit 1
fi

echo "== Account $account, without a password, a shell or a home directory"
if ! getent passwd "$account" >/dev/null; then
    run useradd --system --user-group --no-create-home --home-dir /nonexistent --shell /usr/sbin/nologin "$account"
fi

echo "== Program in $program_dir"
run install -d -o root -g root -m 0755 "$program_dir"
# A new file under a temporary name and then a rename: the running program is not disturbed.
run install -o root -g root -m 0755 "$program" "$program_dir/netwebserver.new"
run mv -f "$program_dir/netwebserver.new" "$program_dir/netwebserver"
selinux_label_programs "$program_dir"

echo "== Configuration in $config_dir, readable by root and the server only"
run install -d -o root -g "$account" -m 0750 "$config_dir"
if [[ -e "$config_dir/netwebserver.conf" ]]; then
    echo "   netwebserver.conf exists and is not changed"
else
    run install -o root -g "$account" -m 0640 "$here/netwebserver.conf" "$config_dir/netwebserver.conf"
fi

if [[ ! -e "$site_dir" ]]; then
    echo "== Example page in $site_dir"
    run install -d -o root -g root -m 0755 "$site_dir"
    page="$(mktemp)"
    trap 'rm -f "$page"' EXIT
    echo '<!DOCTYPE html><html lang="en"><title>NETWebServer</title><h1>It works</h1></html>' >"$page"
    run install -o root -g root -m 0644 "$page" "$site_dir/index.html"
fi

echo "== Service"
run install -o root -g root -m 0644 "$here/netwebserver.service" "$unit"
run systemctl daemon-reload

if [[ $start == yes ]]; then
    run systemctl enable netwebserver
    run systemctl restart netwebserver
    run systemctl --no-pager --lines=5 status netwebserver
else
    echo "Start it with: systemctl enable --now netwebserver"
fi

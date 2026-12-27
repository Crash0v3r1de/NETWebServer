#!/usr/bin/env bash
# Installs a package in a new container, starts the server and asks for the example page.
# It changes the system, so never run it on a real machine.
# Usage: docker run --rm -v FOLDER:/packages:ro -v tools/build:/build:ro IMAGE bash /build/try-package.sh /packages
set -euo pipefail
[[ -e /.dockerenv || -e /run/.containerenv ]] || { echo "This is only for containers." >&2; exit 1; }
packages="$1"

if command -v apt-get >/dev/null; then
    export DEBIAN_FRONTEND=noninteractive
    apt-get -qq update
    apt-get -qq -y install curl "$packages"/*.deb >/dev/null
else
    dnf -q -y install "$packages"/*.rpm >/dev/null
fi

options=(-p /var/lib/netwebserver -c /etc/netwebserver/netwebserver.conf)
netwebserver -v
# There is no systemd here, which would make these folders and start the server with its account.
for folder in /var/lib/netwebserver /var/log/netwebserver /run/netwebserver; do
    install -d -o netwebserver -g netwebserver -m 0750 "$folder"
done
server() { setpriv --reuid netwebserver --regid netwebserver --clear-groups netwebserver "${options[@]}" "$@"; }
sed -i 's/listen 80 /listen 8080 /' /etc/netwebserver/netwebserver.conf
server -t
server &
page="$(curl --silent --show-error --fail --retry 10 --retry-connrefused --retry-delay 1 http://127.0.0.1:8080/)"
[[ $page == *"It works"* ]] || { echo "Unexpected page: $page" >&2; exit 1; }
server -s quit
wait
echo "The package works."

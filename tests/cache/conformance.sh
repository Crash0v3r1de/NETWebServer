#!/usr/bin/env bash
# Runs the public tests for HTTP caches against the server. See README.md.
# Usage: conformance.sh <path to netwebserver> <folder of http-tests/cache-tests>
set -euo pipefail
[[ $# == 2 ]] || { echo "usage: conformance.sh <path to netwebserver> <folder of http-tests/cache-tests>" >&2; exit 2; }
server="$(realpath "$1")"
suite="$(realpath "$2")"
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
work="$(mktemp -d)"
pids=()
trap 'kill "${pids[@]}" 2>/dev/null || true; wait 2>/dev/null || true; rm -rf "$work"' EXIT

mkdir "$work/logs"
cat > "$work/test.conf" <<C
error_log logs/error.log info;
http {
    access_log off;
    connections_per_client 0;
    proxy_cache_path cache levels=1:2 keys_zone=main:8m max_size=1g inactive=10h;
    server {
        listen 127.0.0.1:8002;
        location / { proxy_pass http://127.0.0.1:8000; proxy_cache main; }
    }
}
C
cd "$suite"
npm_config_protocol=http npm_config_port=8000 npm_config_pidfile="$work/pid" npm_package_config_base='' node test-engine/server/server.mjs > "$work/origin.log" 2>&1 &
pids+=($!)
"$server" -p "$work" -c "$work/test.conf" > "$work/server.log" 2>&1 &
pids+=($!)
sleep 2
for pid in "${pids[@]}"; do
    kill -0 "$pid" || { cat "$work/origin.log" "$work/server.log" >&2; exit 1; }
done
npm_config_base=http://127.0.0.1:8002 npm_config_id='' npm_package_config_id='' timeout 600 node --no-warnings test-engine/cli.mjs > "$work/result.json"
node "$here/conformance.mjs" "$suite" "$work/result.json"

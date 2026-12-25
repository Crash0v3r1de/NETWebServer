#!/usr/bin/env bash
# Opens an address in a new headless browser without earlier data: open.sh chrome|firefox URL [SECONDS]
set -u
browser=$1 url=$2 seconds=${3:-300}
name=${url#https://}; name=${name%%[:/]*}
profile=$(mktemp -d); trap 'rm -rf "$profile"' EXIT
if [ "$browser" = chrome ]; then
    # Chrome uses HTTP/3 only with authorities it ships, except for names in this list. The port 1 is not used,
    # so it changes nothing else: the browser still finds HTTP/3 by itself.
    timeout "$seconds" google-chrome --headless=new --user-data-dir="$profile" --no-first-run --disable-gpu --disable-component-update \
        --origin-to-force-quic-on="$name:1" "$url" >"${LOG:-/dev/null}" 2>&1
else
    cp "$(dirname "$0")/firefox.js" "$profile/user.js"
    timeout "$seconds" firefox --headless --no-remote --profile "$profile" "$url" >"${LOG:-/dev/null}" 2>&1
fi
echo "$browser ended with $?"

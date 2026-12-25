#!/usr/bin/env bash
# Builds the server from the last commit with shared-listener.patch, for Linux.
# Usage: build.sh <output folder>
set -euo pipefail
[[ $# == 1 ]] || { echo "usage: build.sh <output folder>" >&2; exit 2; }
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
mkdir -p "$1"
output="$(cd "$1" && pwd)"
copy="$(mktemp -d)"
trap 'rm -rf "$copy"' EXIT
git -C "$root" archive HEAD | tar x -C "$copy"
git -C "$copy" init -q
git -C "$copy" apply "$root/bench/process-model/shared-listener.patch"
dotnet publish "$copy/src/Hosts/NETWebServer.Server" -c Release -r linux-x64 -v quiet --nologo -o "$output"
rm -f "$output"/*.pdb "$output"/*.dbg

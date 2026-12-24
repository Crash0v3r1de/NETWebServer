#!/usr/bin/env bash
# Compares the HTTP engines. See docs/benchmarks/README.md.
#
# In the repository it first builds a self-contained test package in artifacts/linux/bench-package.
# Copy that folder to the test machines; this script is in it and then needs nothing else.
#
# Usage: compare-engines.sh [--role local|server|load] [options]
#   --role local          everything on this machine, for development only (default)
#   --role server         machine A: --listen ADDRESS [--client ADDRESS]
#   --role load           machine B: --server ADDRESS --code CODE
#   --check, --estimate, --security, --quick, --subjects a,b, --nginx PROGRAM, --ignore-noise
#   --package             only build the package
#   --no-build            use the package that was built before
#   --server-gc           build every subject with the server garbage collector
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
role=local package_only=false build=true server_gc=false
arguments=()
while [[ $# -gt 0 ]]; do
    case "$1" in
        --role) role="${2:?--role needs a value}"; shift ;;
        --package) package_only=true ;;
        --no-build) build=false ;;
        --server-gc) server_gc=true ;;
        -h|--help) sed -n '2,/^set /{/^set /d;s/^# \{0,1\}//;p}' "${BASH_SOURCE[0]}"; exit 0 ;;
        *) arguments+=("$1") ;;
    esac
    shift
done

if [[ -x "$root/bin/nws-bench" ]]; then
    package="$root" build=false
else
    package="$root/artifacts/linux/bench-package"
    arguments+=(--results "$root/bench/results")
fi

install_load_tools() {
    local folder="$1"
    mkdir -p "$folder"
    if [[ ! -x "$folder/oha" ]] && command -v cargo >/dev/null; then
        echo "== Build the load tool oha (takes some minutes, once)"
        CARGO_TARGET_DIR="$root/artifacts/linux/oha-build" \
            cargo install oha --version 1.17.0 --locked --no-track --root "$folder/oha-install"
        mv "$folder/oha-install/bin/oha" "$folder/oha"
        rm -rf "${root:?}/artifacts/linux/oha-build"
    fi
    if [[ ! -x "$folder/bombardier" ]] && command -v go >/dev/null; then
        echo "== Build the load tool bombardier"
        GOBIN="$folder" go install github.com/codesenberg/bombardier@v1.2.6
    fi
    for tool in oha bombardier; do
        [[ -x "$folder/$tool" ]] || echo "Note: $tool is missing and cannot be built here. Put the program in $folder, or use a Windows load machine."
    done
}

make_package() {
    local arch commit tools project output
    arch="$([[ "$(uname -m)" == aarch64 ]] && echo arm64 || echo x64)"
    commit="$(git -C "$root" rev-parse --short=12 HEAD 2>/dev/null || echo unknown)"
    if [[ -n "$(git -C "$root" status --porcelain 2>/dev/null)" ]]; then commit+="-modified"; fi

    tools="$root/artifacts/linux/bench-tools"
    install_load_tools "$tools"
    rm -rf "${root:?}/artifacts/linux/bench-package/bin" "${root:?}/artifacts/linux/bench-package/tools" "${root:?}/artifacts/linux/bench-package/bench"
    mkdir -p "$package/bin" "$package/tools/build" "$package/bench"

    # Every engine that exists, and the runner. All get the same settings. Their own build folder
    # keeps them apart from a normal build that may be running.
    for name in Runner Kestrel Own Hybrid; do
        project="$root/bench/NETWebServer.Bench.$name"
        if [[ ! -d "$project" ]]; then echo "== $name does not exist yet; left out"; continue; fi
        output="$root/artifacts/linux/bench-publish/$name"
        echo "== Publish $name"
        dotnet publish "$project" -c Release -r "linux-$arch" -o "$output" -v quiet --nologo \
            "-p:ArtifactsPath=$root/artifacts/linux/bench-build" "-p:SourceRevisionId=$commit" "-p:BenchServerGC=$server_gc"
        find "$output" -maxdepth 1 -name 'nws-bench*' ! -name '*.dbg' -exec cp {} "$package/bin/" \;
    done

    for tool in oha bombardier; do
        if [[ -x "$tools/$tool" ]]; then cp "$tools/$tool" "$package/tools/"; fi
    done
    cp "$root"/bench/*.conf "$package/bench/"
    cp -r "$root/bench/requests" "$package/bench/requests"
    cp "$root"/tools/build/compare-engines.* "$package/tools/build/"
    cp "$root/docs/benchmarks/README.md" "$package/README.md"
    echo "Test package: $package"
}

if $build; then make_package; fi
if $package_only; then exit 0; fi

# Thousands of idle connections need more open files than most systems allow by default. This raises
# the limit for this run only, as far as the system permits.
ulimit -Sn "$(ulimit -Hn)" || true
exec "$package/bin/nws-bench" "$role" ${arguments[@]+"${arguments[@]}"}

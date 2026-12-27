#!/usr/bin/env bash
# Makes a .deb, an .rpm and a .zip from the published programs.
#
#   tools/build/package.sh [--version 1.2.3] [deb] [rpm] [zip]
#
# Without a name it makes what this system has the tool for: dpkg-deb or rpmbuild.
# Run tools/build/publish.sh with the same version first; the default is the one in
# Directory.Build.props. The packages go to artifacts/packages. The .zip has install.sh, for systems
# without either package format.
#
# The programs need at least the C library of the system that they were built on, so build on the
# oldest one that you support.
set -euo pipefail
umask 022
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
linux="$root/tools/linux"
arch="$([[ "$(uname -m)" == aarch64 ]] && echo arm64 || echo x64)"
version="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$root/Directory.Build.props")"
if [[ "${1:-}" == --version ]]; then version="${2:?--version needs a number}"; shift 2; fi
# 1.2.3-rc.1 comes before 1.2.3 only if it is written like this.
tilde='~'
package_version="${version/-/$tilde}"
out="$root/artifacts/packages"
libexec=/usr/libexec/netwebserver

formats=("$@")
if [[ ${#formats[@]} -eq 0 ]]; then
    ! command -v dpkg-deb >/dev/null || formats+=(deb)
    ! command -v rpmbuild >/dev/null || formats+=(rpm)
    [[ ${#formats[@]} -gt 0 ]] || { echo "Neither dpkg-deb nor rpmbuild was found." >&2; exit 1; }
fi

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
stage="$work/stage"
mkdir -p "$out" "$work/scripts"

# --- The files, which are the same in both ---

put() { install -D -m "$1" "$2" "$stage$3"; }

# What install.sh puts into /usr/local belongs somewhere else in a package.
adapt() {
    install -d "$stage$(dirname "$3")"
    sed -e "s:/usr/local/lib/netwebserver:$libexec:g" -e "s:tools/linux/:$libexec/tools/:g" \
        -e 's/^    packaged=no$/    packaged=yes/' "$2" >"$stage$3"
    chmod "$1" "$stage$3"
}

for program in Server:netwebserver PhpHost:netwebserver-php-host; do
    file="$root/artifacts/linux/publish/NETWebServer.${program%%:*}/release_linux-$arch/${program#*:}"
    [[ -f $file ]] || { echo "There is no $file. Run tools/build/publish.sh first." >&2; exit 1; }
    put 0755 "$file" "$libexec/${program#*:}"
done
install -d "$stage/usr/bin"
ln -s "../libexec/netwebserver/netwebserver" "$stage/usr/bin/netwebserver"

for script in new-php-pool.sh remove-php-pool.sh test-permissions.sh; do adapt 0755 "$linux/$script" "$libexec/tools/$script"; done
for script in php-pool.common.sh selinux.common.sh; do adapt 0644 "$linux/$script" "$libexec/tools/$script"; done
for unit in netwebserver.service netwebserver-php@.service; do adapt 0644 "$linux/$unit" "/usr/lib/systemd/system/$unit"; done
put 0640 "$linux/netwebserver.conf" /etc/netwebserver/netwebserver.conf
chmod 0750 "$stage/etc/netwebserver"

# The .NET runtime is part of the programs, and its licence asks for these.
runtime="$(dirname "$(readlink -f "$(command -v dotnet)")")"
doc=/usr/share/doc/netwebserver
for notice in LICENSE.txt ThirdPartyNotices.txt; do
    [[ -f $runtime/$notice ]] || { echo "There is no $runtime/$notice." >&2; exit 1; }
    put 0644 "$runtime/$notice" "$doc/dotnet/$notice"
done
for notice in LICENSE NOTICE THIRD-PARTY-NOTICES.txt; do put 0644 "$root/$notice" "$doc/$notice"; done
for page in "$root"/docs/*.md; do put 0644 "$page" "$doc/$(basename "$page")"; done

script() { { [[ $3 == rpm ]] || printf '#!/bin/sh\nset -e\n'; cat "$linux/package/common.sh"; echo "$2"; } >"$1"; }

# Files with the time of the commit, so that the same source gives the same package.
SOURCE_DATE_EPOCH="${SOURCE_DATE_EPOCH:-$(git -C "$root" log -1 --format=%ct 2>/dev/null || date +%s)}"
export SOURCE_DATE_EPOCH

make_deb() {
    local tree="$work/deb" name
    name="netwebserver_${version}_$([[ $arch == x64 ]] && echo amd64 || echo arm64).deb"
    cp -a "$stage" "$tree"
    install -d "$tree/DEBIAN"
    # Debian looks for the licence under this name.
    { cat "$root/NOTICE"; echo; echo "License: Apache-2.0. The text is in LICENSE in this folder."; echo; cat "$root/THIRD-PARTY-NOTICES.txt"; } >"$tree$doc/copyright"
    chmod 0644 "$tree$doc/copyright"
    echo /etc/netwebserver/netwebserver.conf >"$tree/DEBIAN/conffiles"
    local libc
    libc="$(LC_ALL=C grep -aoh 'GLIBC_2\.[0-9]*' "$stage$libexec"/netwebserver* | sort -uV | tail -n 1)"
    cat >"$tree/DEBIAN/control" <<END
Package: netwebserver
Version: $package_version
Architecture: $([[ $arch == x64 ]] && echo amd64 || echo arm64)
Maintainer: The NETWebServer project
Section: httpd
Priority: optional
Installed-Size: $(du -sk "$stage" | cut -f1)
Depends: libc6 (>= ${libc#GLIBC_}), libssl3t64 | libssl3, passwd, util-linux, systemd
Recommends: libmsquic
Description: Web server, load balancer, reverse proxy, API gateway and content cache
 It is configured in the syntax of nginx. HTTP/3 needs the library libmsquic.
END
    script "$tree/DEBIAN/preinst" 'refuse_other_installation' deb
    script "$tree/DEBIAN/postinst" '
if [ "$1" = configure ]; then
    add_account
    # Not after an update, when the administrator may have chosen something else.
    if [ -z "$2" ]; then chgrp netwebserver /etc/netwebserver "$config"; fi
    add_example_page
    reload_units
    if [ -n "$2" ]; then restart_after_update; else echo "Start it with: systemctl enable --now netwebserver"; fi
fi' deb
    script "$tree/DEBIAN/prerm" 'if [ "$1" = remove ]; then refuse_with_pools; stop_service; fi' deb
    script "$tree/DEBIAN/postrm" '
reload_units
if [ "$1" = purge ]; then
    rm -rf /etc/netwebserver /var/log/netwebserver /var/lib/netwebserver
    ! getent passwd netwebserver >/dev/null || userdel netwebserver
fi' deb
    chmod 0755 "$tree"/DEBIAN/{preinst,postinst,prerm,postrm}
    find "$tree" -exec touch -h -d "@$SOURCE_DATE_EPOCH" {} +
    dpkg-deb --root-owner-group --build "$tree" "$out/$name" >/dev/null
    echo "$out/$name"
}

make_rpm() {
    local tree="$work/rpm"
    cp -a "$stage" "$tree"
    install -d "$tree/usr/lib/sysusers.d"
    echo 'u! netwebserver - "NETWebServer" /nonexistent /usr/sbin/nologin' >"$tree/usr/lib/sysusers.d/netwebserver.conf"
    script "$work/scripts/pre" 'refuse_other_installation; add_account' rpm
    script "$work/scripts/post" '
add_example_page
reload_units
if [ "$1" -gt 1 ]; then restart_after_update; else echo "Start it with: systemctl enable --now netwebserver"; fi' rpm
    script "$work/scripts/preun" 'if [ "$1" -eq 0 ]; then refuse_with_pools; stop_service; fi' rpm
    script "$work/scripts/postun" 'reload_units' rpm
    rpmbuild -bb --quiet --define "_topdir $work/rpmbuild" --define "_rpmdir $out" --define "_rpmfilename %%{NAME}-$version-%%{RELEASE}.%%{ARCH}.rpm" \
        --define "nws_version $package_version" --define "nws_stage $tree" --define "nws_scripts $work/scripts" \
        --define "use_source_date_epoch_as_buildtime 1" --define "clamp_mtime_to_source_date_epoch 1" "$linux/package/netwebserver.spec"
    echo "$out/netwebserver-$version-1.$(uname -m).rpm"
}

make_zip() {
    local name="netwebserver-$version-linux-$arch" tree
    tree="$work/zip/$name"
    install -d "$tree/bin" "$tree/docs"
    cp "$stage$libexec"/netwebserver* "$tree/bin"
    find "$linux" -maxdepth 1 -type f -exec cp {} "$tree" \;
    cp -r "$stage$doc"/. "$tree/docs"
    mv "$tree"/docs/{LICENSE,NOTICE,THIRD-PARTY-NOTICES.txt} "$tree"
    chmod 0755 "$tree"/bin/* "$tree"/*.sh
    find "$tree" -exec touch -d "@$SOURCE_DATE_EPOCH" {} +
    rm -f "$out/$name.zip"
    (cd "$work/zip" && find "$name" | LC_ALL=C sort | zip -X -q "$out/$name.zip" -@)
    echo "$out/$name.zip"
}

for format in "${formats[@]}"; do
    case "$format" in
        deb) make_deb ;;
        rpm) make_rpm ;;
        zip) make_zip ;;
        *) echo "unknown format: $format" >&2; exit 2 ;;
    esac
done

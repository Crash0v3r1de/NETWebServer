# shellcheck shell=bash
# Functions that the scripts for PHP pools share. Not meant to be run by itself.

# "su" without "-" leaves these out on Debian.
PATH=$PATH:/usr/sbin:/sbin

# shellcheck disable=SC2034 # The scripts that read this file use them.
{
    config_dir=/etc/netwebserver
    pool_config_dir=$config_dir/php
    program_dir=/usr/local/lib/netwebserver
    unit_dir=/etc/systemd/system
    # In a .deb or .rpm this says yes: the package brings the program and the unit, and updates them.
    packaged=no
    data_parent=/var/lib/netwebserver-php
    web_user=netwebserver
    dry=${dry:-no
}
}

fail() {
    echo "$*" >&2
    exit 1
}

run() {
    if [[ $dry == yes ]]; then
        printf 'would run:'
        printf ' %q' "$@"
        echo
    else
        "$@"
    fi
}

# Writes the standard input to a file: a new file and then a rename, so nobody sees half of it.
write_file() {
    local path=$1 mode=$2 group=$3
    if [[ $dry == yes ]]; then
        echo "would write $path (root:$group, $mode):"
        sed 's/^/    /'
        return
    fi
    install -o root -g root -m 0600 /dev/null "$path.new"
    cat >"$path.new"
    chown "root:$group" "$path.new"
    chmod "$mode" "$path.new"
    mv -f "$path.new" "$path"
}

# Whether an account can read a file, or look into a folder. The program "test" of some systems
# ignores all groups but the first, so the shell has to ask.
can_read() {
    # shellcheck disable=SC2016
    runuser -u "$1" -- bash -c '[[ -r $1 && ( ! -d $1 || -x $1 ) ]]' can_read "$2"
}

check_name() {
    [[ $1 =~ ^[a-z][a-z0-9-]{0,14}$ ]] ||
        fail "Invalid name \"$1\". Use up to 15 of a-z, 0-9 and \"-\", and start with a letter."
}

check_root() {
    [[ $dry == yes || $EUID -eq 0 ]] || fail "This needs root. Use sudo, or --dry-run to see what it does."
}

# Prints the first part of a path that somebody other than root can change.
find_unsafe() {
    local path=$1
    while :; do
        # The mode of a link means nothing. Its owner and the folder it is in do.
        if [[ $(stat -c %u -- "$path") -ne 0 ]] || { [[ ! -L $path ]] && (( 0$(stat -c %a -- "$path") & 0022 )); }; then
            echo "$path"
            return
        fi
        [[ $path == / ]] && return
        path=$(dirname -- "$path")
    done
}

# The file with the permissions that a site had before. The first entry is the site itself.
permissions_file() {
    echo "$pool_config_dir/$1.permissions"
}

site_of() {
    local file
    file=$(permissions_file "$1")
    if [[ -r $file ]]; then
        local first=
        IFS= read -r -d '' first <"$file" || true
        # Mode, user, group, path.
        first=${first#* } first=${first#* }
        echo "${first#* }"
    fi
}

# Gives a site back the permissions of the list. It looks at what is there now, and never follows a
# path of the list: PHP may have replaced a folder with a link to somewhere else. The pool must be
# stopped.
restore_site() {
    local list=$1 pool_user=$2 pool_group=$3 site='' entry mode user group path
    local uid gid root_user='' root_group=''
    declare -A saved=()
    [[ -r $list ]] || return 0
    while IFS= read -r -d '' entry; do
        mode=${entry%% *} entry=${entry#* }
        user=${entry%% *} entry=${entry#* }
        group=${entry%% *} path=${entry#* }
        if [[ -z $site ]]; then
            site=$path root_user=$user root_group=$group
        fi
        saved[$path]="$mode $user $group"
    done <"$list"
    [[ -d $site && ! -L $site ]] || return 0
    uid=$(id -u -- "$pool_user" 2>/dev/null || echo none)
    gid=$(getent group -- "$pool_group" | cut -d: -f3)
    while IFS= read -r -d '' entry; do
        mode=${entry%% *} entry=${entry#* }
        user=${entry%% *} entry=${entry#* }
        group=${entry%% *} path=${entry#* }
        if [[ -n ${saved[$path]:-} ]]; then
            read -r mode user group <<<"${saved[$path]}"
        else
            # A new file. The account of the pool goes away, and the next one could get its number.
            [[ $user == "$uid" ]] && user=$root_user
            [[ $group == "${gid:-none}" ]] && group=$root_group
        fi
        chown -h -- "$user:$group" "$path"
        [[ -L $path ]] || chmod -- "$mode" "$path"
    done < <(find "$site" -xdev -printf '%m %U %G %p\0')
}

# Used by the other scripts in this folder, not run by itself. They define "run".

# "su" without "-" leaves these out on Debian.
PATH=$PATH:/usr/sbin:/sbin

# Files under /usr/local/lib count as libraries for SELinux. systemd would then keep the program in
# its own domain, which may not read web pages. With the label of a program it gets the usual one.
selinux_label_programs() {
    command -v selinuxenabled >/dev/null && selinuxenabled || return 0
    echo "== SELinux label of $1"
    if command -v semanage >/dev/null; then
        # Kept in the policy, so that it survives a relabelling of the disk.
        semanage fcontext --list --locallist | grep -qF "$1(/.*)?" ||
            run semanage fcontext --add --type bin_t "$1(/.*)?"
        run restorecon -R "$1"
    else
        run chcon -R -t bin_t "$1"
        echo "   The program semanage is missing, so the label is lost when the disk is relabelled."
    fi
}

selinux_forget_programs() {
    command -v semanage >/dev/null && selinuxenabled || return 0
    run semanage fcontext --delete "$1(/.*)?" 2>/dev/null || true
}

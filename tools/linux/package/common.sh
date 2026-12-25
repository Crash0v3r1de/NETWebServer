# The steps that a .deb and an .rpm share. tools/build/package.sh puts them in front of each script of
# the package. They do what tools/linux/install.sh and uninstall.sh do.
program=/usr/libexec/netwebserver/netwebserver
config=/etc/netwebserver/netwebserver.conf

refuse_other_installation() {
    if [ -e /etc/systemd/system/netwebserver.service ]; then
        echo "NETWebServer was installed with tools/linux/install.sh. Remove that first with tools/linux/uninstall.sh, which keeps the configuration." >&2
        exit 1
    fi
}

add_account() {
    getent passwd netwebserver >/dev/null ||
        useradd --system --user-group --no-create-home --home-dir /nonexistent --shell /usr/sbin/nologin netwebserver
}

add_example_page() {
    [ ! -e /var/www/netwebserver ] || return 0
    install -d -o root -g root -m 0755 /var/www /var/www/netwebserver
    echo '<!DOCTYPE html><html lang="en"><title>NETWebServer</title><h1>It works</h1></html>' >/var/www/netwebserver/index.html
    chmod 0644 /var/www/netwebserver/index.html
    ! command -v restorecon >/dev/null || restorecon -R /var/www/netwebserver || true
}

is_booted() { [ -d /run/systemd/system ]; }

reload_units() { ! is_booted || systemctl daemon-reload || true; }

# Only what runs is started again. A server whose configuration the new version refuses keeps running.
restart_after_update() {
    is_booted || return 0
    if systemctl is-active --quiet netwebserver; then
        if runuser -u netwebserver -- "$program" -t -p /var/lib/netwebserver -c "$config"; then
            systemctl restart netwebserver || true
        else
            echo "The new version does not accept the configuration. The old one runs until the service is restarted." >&2
        fi
    fi
    systemctl try-restart 'netwebserver-php@*.service' || true
}

# Only the script for pools can give sites their old permissions back.
refuse_with_pools() {
    for pool in /etc/netwebserver/php/*.conf; do
        [ -e "$pool" ] || continue
        echo "Remove the PHP pools first: /usr/libexec/netwebserver/tools/remove-php-pool.sh --name $(basename "$pool" .conf)" >&2
        exit 1
    done
}

stop_service() { ! is_booted || systemctl disable --now netwebserver || true; }

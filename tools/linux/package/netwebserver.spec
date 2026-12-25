# Used by tools/build/package.sh, which prepares the files and passes version, stage and scripts.
Name:           netwebserver
Version:        %{nws_version}
Release:        1
Summary:        Web server, load balancer, reverse proxy, API gateway and content cache
License:        LicenseRef-Not-Decided
Requires:       openssl-libs, shadow-utils, util-linux, systemd
Recommends:     libmsquic
# The program is finished native code, and its symbols are kept apart by the build.
%global debug_package %{nil}
%global __strip /bin/true
%global _build_id_links none

%description
A web server for Linux and Windows that is configured in the syntax of nginx.
HTTP/3 needs the library libmsquic.

%install
cp -a %{nws_stage}/. %{buildroot}/

%pre -f %{nws_scripts}/pre
%post -f %{nws_scripts}/post
%preun -f %{nws_scripts}/preun
%postun -f %{nws_scripts}/postun

%files
%defattr(-,root,root,-)
/usr/bin/netwebserver
/usr/libexec/netwebserver
/usr/lib/systemd/system/netwebserver.service
/usr/lib/systemd/system/netwebserver-php@.service
/usr/lib/sysusers.d/netwebserver.conf
/usr/share/doc/netwebserver
%dir %attr(0750,root,netwebserver) /etc/netwebserver
%config(noreplace) %attr(0640,root,netwebserver) /etc/netwebserver/netwebserver.conf

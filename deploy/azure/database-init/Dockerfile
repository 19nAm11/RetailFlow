# Build only the allowlisted context from scripts/prepare-database-init.ps1.
FROM docker.io/library/postgres:18.7-alpine3.25@sha256:8b91ad9fee480dd9c050dd82285299bd6922db2a7cf19afb00fdb936ec561ce5
# Apply the repository's reviewed Alpine patches and discard the unused server privilege helper.
# libpq links to MIT Kerberos through GSSAPI. Update the shared libraries for CVE-2026-155441.
RUN apk add --no-cache busybox=1.38.0-r13 busybox-binsh=1.38.0-r13 ssl_client=1.38.0-r13 krb5-libs=1.22.5-r0 \
    && rm -f /usr/local/bin/gosu
WORKDIR /database-init
COPY entrypoint.sh preflight.sql database-roles.sql ./
USER 70:70
ENTRYPOINT ["/bin/sh", "/database-init/entrypoint.sh"]
CMD []

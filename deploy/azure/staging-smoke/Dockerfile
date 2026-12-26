# The staging smoke job uses a separate non-root image and its own restricted credentials.
FROM postgres:19.0-alpine3.25@sha256:6b82e2d3451fb17269ec8993e3aaad8e02f8d729c8c207a0a3cb83a3e938b6b8
RUN apk add --no-cache busybox=1.38.0-r13 busybox-binsh=1.38.0-r13 ssl_client=1.38.0-r13 curl=8.24.0-r0 jq=1.8.2-r0 \
    && rm -f /usr/local/bin/gosu
COPY smoke.sh /usr/local/bin/retailflow-staging-smoke
COPY receipts.sql /usr/local/share/retailflow-smoke/receipts.sql
USER 70:70
ENTRYPOINT ["/bin/sh", "/usr/local/bin/retailflow-staging-smoke"]

#!/bin/sh
set -eu

case "${RELAY_HOST:-}" in
    ''|*[!a-z0-9.-]*) echo "Invalid RELAY_HOST" >&2; exit 1 ;;
esac
case "${RELAY_ORIGIN:-}" in
    "https://$RELAY_HOST"|"https://$RELAY_HOST":*) ;;
    *) echo "RELAY_ORIGIN must use HTTPS and match RELAY_HOST" >&2; exit 1 ;;
esac

case "${RELAY_TLS_MODE:-internal}" in
    internal) ;;
    proxy)
        # Only a reverse proxy on the same host may reach the plaintext listener.
        if [ "${RELAY_BIND:-}" != 127.0.0.1 ]; then
            echo "RELAY_TLS_MODE=proxy requires RELAY_BIND=127.0.0.1" >&2
            exit 1
        fi
        ;;
    *) echo "Use RELAY_TLS_MODE=internal or proxy" >&2; exit 1 ;;
esac

exec caddy run --config /etc/caddy/Caddyfile --adapter caddyfile

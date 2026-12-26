#!/bin/sh
set -eu
umask 077

fail() { printf '%s\n' "$1" >&2; exit 1; }
uuid() { printf '%s\n' "$1" | grep -Eq '^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$' && [ "$1" != 00000000-0000-0000-0000-000000000000 ]; }

[ "${SMOKE_ENVIRONMENT:-}" = staging ] && [ "${CONTAINER_APP_JOB_NAME:-}" = rf-demo-staging-smoke ] || fail 'Run write smoke only in the private staging job.'
printf '%s\n' "${SMOKE_API_HOST:?}" | grep -Eq '^[A-Za-z0-9][A-Za-z0-9.-]+\.[A-Za-z]{2,}$' || fail 'Invalid private staging hostname.'
printf '%s\n' "${SMOKE_API_IP:?}" | grep -Eq '^(10\.[0-9]{1,3}|172\.(1[6-9]|2[0-9]|3[01])|192\.168)(\.[0-9]{1,3}){2}$' || fail 'Expected a private staging IPv4 address.'
printf '%s\n' "${SMOKE_AUTH_ISSUER:?}" | grep -Eq '^https://[A-Za-z0-9][A-Za-z0-9.-]+/$' || fail 'Invalid staging Auth0 issuer.'
uuid "${SMOKE_STORE_ID:?}" && uuid "${SMOKE_OTHER_STORE_ID:?}" && uuid "${SMOKE_PRODUCT_ID:?}" || fail 'Invalid staging fixture IDs.'
[ "$SMOKE_STORE_ID" != "$SMOKE_OTHER_STORE_ID" ] || fail 'Use two distinct staging stores.'
: "${SMOKE_AUTH_AUDIENCE:?}" "${SMOKE_CLIENT_ID:?}" "${SMOKE_CLIENT_SECRET:?}" "${PGPASSWORD:?}"
[ "${PGSSLMODE:-}" = verify-full ] && [ "${PGUSER:-}" = retailflow_smoke ] && [ "${PGDATABASE:-}" = retailflow ] || fail 'Expected the TLS-verified staging observer login.'

if [ "${1:-}" != '--under-lock' ]; then
    # Keep one read-only PostgreSQL session and its fixture lock alive for the entire exercise.
    exec psql -X -qw -v ON_ERROR_STOP=1 -v "store=$SMOKE_STORE_ID" <<'SQL'
SET default_transaction_read_only = on;
SELECT pg_try_advisory_lock(hashtext('retailflow-p187-smoke'), hashtext(:'store')) AS locked \gset
\if :locked
  \! /bin/sh /usr/local/bin/retailflow-staging-smoke --under-lock
  \if :SHELL_ERROR
    DO $$ BEGIN RAISE EXCEPTION 'Staging smoke failed. Reconcile the printed fixture identifiers before retrying.'; END $$;
  \endif
\else
  DO $$ BEGIN RAISE EXCEPTION 'Another staging smoke run holds the fixture lock.'; END $$;
\endif
SQL
fi

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
trap 'exit 1' HUP INT TERM
base="https://${SMOKE_API_HOST}:8443"
fixture_code=RF-SMOKE
fixture_sku=RF-SMOKE-STOCK
if [ -n "${SMOKE_API_CA_PEM:-}" ]; then printf '%s\n' "$SMOKE_API_CA_PEM" > "$work/api-ca.pem"; fi

api() {
    path=$1
    expected=$2
    shift 2
    if [ -f "$work/api-ca.pem" ]; then set -- --cacert "$work/api-ca.pem" "$@"; fi
    status=$(curl --disable --silent --show-error --proto '=https' --noproxy '*' --max-time 15 \
        --resolve "${SMOKE_API_HOST}:8443:${SMOKE_API_IP}" --output "$work/response.json" \
        --write-out '%{http_code}' "$@" "$base$path") || fail 'Staging API transport failed. No write was automatically retried.'
    case " $expected " in *" $status "*) ;; *) fail "$path returned HTTP $status, expected $expected." ;; esac
}

assert_json() { jq -e "$@" "$work/response.json" >/dev/null || fail "Unexpected response from $path."; }
authenticated() {
    target=$1
    expected_status=$2
    shift 2
    api "$target" "$expected_status" --header "@$work/auth" "$@"
}

stock() {
    expected_on_hand=$1
    expected_reserved=$2
    authenticated "/api/v1/stores/$SMOKE_STORE_ID/inventory/$SMOKE_PRODUCT_ID" 200
    jq -e --arg sku "$fixture_sku" --argjson onHand "$expected_on_hand" --argjson reserved "$expected_reserved" \
        '.storeId == env.SMOKE_STORE_ID and .productId == env.SMOKE_PRODUCT_ID and .sku == $sku
        and .onHand == $onHand and .reserved == $reserved and .available == ($onHand - $reserved)' \
        "$work/response.json" >/dev/null || fail "Fixture stock differs from $expected_on_hand on hand and $expected_reserved reserved. Reconcile before retrying."
}

terminal_order() {
    action=$1
    terminal=$2
    printf 'Creating %s order with Idempotency-Key p187-%s-%s\n' "$action" "$run" "$action"
    authenticated /api/v1/orders 201 --header 'Content-Type: application/json' \
        --header "Idempotency-Key: p187-$run-$action" --data-binary "@$work/order.json"
    assert_json '.status == "reserved" and .storeId == env.SMOKE_STORE_ID and (.items | length) == 1
        and .items[0].productId == env.SMOKE_PRODUCT_ID and .items[0].quantity == 1'
    order=$(jq -er '.id' "$work/response.json")
    uuid "$order" || fail 'Unexpected staging order ID.'
    printf 'Order %s is reserved. Next action is %s.\n' "$order" "$action"
    stock 2 1
    authenticated "/api/v1/orders/$order/$action" 200 --request POST
    assert_json --arg order "$order" --arg terminal "$terminal" '.id == $order and .storeId == env.SMOKE_STORE_ID and .status == $terminal'
    authenticated "/api/v1/orders/$order/events" 200
    assert_json --arg order "$order" --arg terminal "order.$terminal" '.orderId == $order and [.events[].eventType] == ["order.reserved", $terminal]'
}

api /health/live 200
assert_json '.status == "ok"'
api /health/ready '200 403'
if [ "$status" = 200 ]; then
    assert_json '.status == "ok"'
else
    printf '%s\n' 'Readiness is restricted to probe peers. Check the healthy platform revision for HTTPS readiness on port 8081.'
fi
api /api/v1/users/me 401

run=$(cat /proc/sys/kernel/random/uuid)
uuid "$run" || fail 'Could not generate an isolated smoke run ID.'
jq -n '{storeId: env.SMOKE_STORE_ID, items: [{productId: env.SMOKE_PRODUCT_ID, quantity: 1}]}' > "$work/order.json"
# Authorization runs before domain validation. Zero quantity keeps this probe non-mutating even if authorization regresses.
jq '.items[0].quantity = 0' "$work/order.json" > "$work/denied.json"
api /api/v1/orders 401 --header 'Content-Type: application/json' --header "Idempotency-Key: p187-$run-denied" --data-binary "@$work/denied.json"

jq -n '{grant_type: "client_credentials", audience: env.SMOKE_AUTH_AUDIENCE, client_id: env.SMOKE_CLIENT_ID, client_secret: env.SMOKE_CLIENT_SECRET}' > "$work/grant.json"
unset SMOKE_CLIENT_SECRET
curl --disable --silent --show-error --fail --proto '=https' --max-time 15 --header 'Content-Type: application/json' \
    --data-binary "@$work/grant.json" --output "$work/token.json" "${SMOKE_AUTH_ISSUER}oauth/token" || fail 'Staging Auth0 token request failed.'
jq -er '.access_token | strings | select(test("^[A-Za-z0-9_-]+\\.[A-Za-z0-9_-]+\\.[A-Za-z0-9_-]+$")) | "Authorization: Bearer " + .' \
    "$work/token.json" > "$work/auth" || fail 'Auth0 did not return a staged JWT.'
rm -f "$work/grant.json" "$work/token.json"

authenticated /api/v1/users/me 200
assert_json '.isAdmin == false and .globalStorePermissions == [] and (.memberships | length) == 1
    and .memberships[0].storeId == env.SMOKE_STORE_ID and .memberships[0].role == "manager"'
authenticated "/api/v1/stores/$SMOKE_STORE_ID" 200
assert_json --arg code "$fixture_code" '.id == env.SMOKE_STORE_ID and .code == $code and .isActive == true'
authenticated "/api/v1/stores/$SMOKE_OTHER_STORE_ID/products?sku=$fixture_sku&limit=2" 403
authenticated "/api/v1/stores/$SMOKE_STORE_ID/products?sku=$fixture_sku&limit=2" 200
assert_json --arg sku "$fixture_sku" '(.items | length) == 1 and .items[0].id == env.SMOKE_PRODUCT_ID
    and .items[0].sku == $sku and .items[0].isActive == true'
stock 2 0

terminal_order cancel cancelled
cancelled=$order
stock 2 0
terminal_order confirm confirmed
confirmed=$order
[ "$cancelled" != "$confirmed" ] || fail 'Expected two distinct orders.'
stock 1 0

# This write has no idempotency key. The run UUID is a lookup key for manual reconciliation.
jq -n --arg run "$run" '{storeId: env.SMOKE_STORE_ID, productId: env.SMOKE_PRODUCT_ID,
    kind: "receipt", quantityDelta: 1, reason: ("P187 smoke " + $run)}' > "$work/receipt.json"
printf 'Restocking one unit with receipt reason P187 smoke %s. Do not retry a receipt with an uncertain outcome.\n' "$run"
authenticated /api/v1/inventory/adjustments 201 --header 'Content-Type: application/json' \
    --data-binary "@$work/receipt.json"
movement=$(jq -er '.id' "$work/response.json")
correlation=$(jq -er '.correlationId' "$work/response.json")
uuid "$movement" && uuid "$correlation" || fail 'Unexpected receipt movement or server correlation ID.'
printf 'Recorded receipt movement %s with server correlation ID %s.\n' "$movement" "$correlation"
authenticated "/api/v1/stores/$SMOKE_STORE_ID/inventory-movements/$movement" 200
assert_json --arg movement "$movement" --arg run "$run" --arg correlation "$correlation" '.id == $movement and .storeId == env.SMOKE_STORE_ID
    and .productId == env.SMOKE_PRODUCT_ID and .kind == "receipt" and .correlationId == $correlation and .reason == ("P187 smoke " + $run)
    and .onHandDelta == 1 and .reservedDelta == 0
    and .before.onHand == 1 and .before.reserved == 0 and .after.onHand == 2 and .after.reserved == 0'
stock 2 0
rm -f "$work/auth"

deadline=$(( $(date +%s) + 120 ))
while :; do
    receipts=$(psql -X -qAtw -v ON_ERROR_STOP=1 -v "store=$SMOKE_STORE_ID" -v "cancelled=$cancelled" \
        -v "confirmed=$confirmed" -v "movement=$movement" -f /usr/local/share/retailflow-smoke/receipts.sql) || fail 'Staging consumer receipt query failed.'
    [ "$receipts" = t ] && break
    [ "$(date +%s)" -lt "$deadline" ] || fail 'Timed out waiting for all order and inventory consumer receipts.'
    sleep 4
done
printf 'Staging smoke %s passed. Cancelled order %s, confirmed order %s, receipt %s. Stock restored to 2 on hand and 0 reserved.\n' "$run" "$cancelled" "$confirmed" "$movement"

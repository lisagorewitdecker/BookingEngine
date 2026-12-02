#!/usr/bin/env bash
set -euo pipefail

NAMESPACE="booking-engine"
BASE_URL=""
TENANT_ID=""
TENANT_NAME="BookingEngine tenant"
TENANT_SLUG="booking-$(date -u +%Y%m%d%H%M%S)-$$"
TENANT_TIMEZONE="UTC"
RESOURCE_NAME="Primary resource"
RESOURCE_TYPE="Room"
USER_ID=""
MEMBER_ROLE="Admin"
LIFETIME_MINUTES=60
PORT_FORWARD_PID=""
HEADER_FILE=""

usage() {
    cat <<'EOF'
Usage: bootstrap-tenant.sh [options]

Options:
  --namespace NAME       Kubernetes namespace (default: booking-engine)
  --base-url URL         Use an existing API URL instead of kubectl port-forward
  --tenant-id GUID       Add a resource/member to an existing tenant
  --tenant-name NAME     New tenant name (default: BookingEngine tenant)
  --slug SLUG            New tenant slug (defaults to a timestamped slug)
  --timezone IANA        New tenant timezone (default: UTC)
  --resource-name NAME   Resource name (default: Primary resource)
  --resource-type TYPE   Room, Equipment, or Specialist (default: Room)
  --user-id GUID         Existing user GUID to create/update as a tenant member
  --help                 Show this help

ADMIN_API_KEY may be provided in the environment. Otherwise it is read from
booking-engine-secrets/admin-api-key in the selected Kubernetes namespace.
EOF
}

fail() {
    printf 'Error: %s\n' "$1" >&2
    exit 1
}

while [[ $# -gt 0 ]]; do
    case "$1" in
        --namespace)
            [[ $# -ge 2 ]] || fail "--namespace requires a value"
            NAMESPACE="$2"
            shift 2
            ;;
        --base-url)
            [[ $# -ge 2 ]] || fail "--base-url requires a value"
            BASE_URL="$2"
            shift 2
            ;;
        --tenant-id)
            [[ $# -ge 2 ]] || fail "--tenant-id requires a value"
            TENANT_ID="$2"
            shift 2
            ;;
        --tenant-name)
            [[ $# -ge 2 ]] || fail "--tenant-name requires a value"
            TENANT_NAME="$2"
            shift 2
            ;;
        --slug)
            [[ $# -ge 2 ]] || fail "--slug requires a value"
            TENANT_SLUG="$2"
            shift 2
            ;;
        --timezone)
            [[ $# -ge 2 ]] || fail "--timezone requires a value"
            TENANT_TIMEZONE="$2"
            shift 2
            ;;
        --resource-name)
            [[ $# -ge 2 ]] || fail "--resource-name requires a value"
            RESOURCE_NAME="$2"
            shift 2
            ;;
        --resource-type)
            [[ $# -ge 2 ]] || fail "--resource-type requires a value"
            RESOURCE_TYPE="$2"
            shift 2
            ;;
        --user-id)
            [[ $# -ge 2 ]] || fail "--user-id requires a value"
            USER_ID="$2"
            shift 2
            ;;
        --help|-h)
            usage
            exit 0
            ;;
        *)
            usage >&2
            fail "unknown option: $1"
            ;;
    esac
done

command -v curl >/dev/null 2>&1 || fail "curl is required"
command -v jq >/dev/null 2>&1 || fail "jq is required"

if [[ -z "${ADMIN_API_KEY:-}" ]]; then
    command -v kubectl >/dev/null 2>&1 || fail "kubectl is required to read admin-api-key from the Secret"
    encoded_key="$(kubectl get secret booking-engine-secrets -n "$NAMESPACE" \
        -o jsonpath='{.data.admin-api-key}')" || fail "could not read booking-engine-secrets/admin-api-key"
    [[ -n "$encoded_key" ]] || fail "booking-engine-secrets/admin-api-key is not set"

    if ADMIN_API_KEY="$(printf '%s' "$encoded_key" | base64 --decode 2>/dev/null)"; then
        :
    else
        ADMIN_API_KEY="$(printf '%s' "$encoded_key" | base64 -D 2>/dev/null)" \
            || fail "could not decode the admin API key from the Secret"
    fi
    unset encoded_key
fi

key_bytes="$(printf '%s' "$ADMIN_API_KEY" | wc -c | tr -d '[:space:]')"
(( key_bytes >= 32 )) || fail "ADMIN_API_KEY must contain at least 32 bytes"

umask 077
HEADER_FILE="$(mktemp)"
printf 'X-Admin-Key: %s\n' "$ADMIN_API_KEY" >"$HEADER_FILE"
unset ADMIN_API_KEY

cleanup() {
    if [[ -n "$PORT_FORWARD_PID" ]]; then
        kill "$PORT_FORWARD_PID" >/dev/null 2>&1 || true
        wait "$PORT_FORWARD_PID" >/dev/null 2>&1 || true
    fi
    if [[ -n "$HEADER_FILE" ]]; then
        rm -f "$HEADER_FILE"
    fi
}
trap cleanup EXIT

if [[ -z "$BASE_URL" ]]; then
    command -v kubectl >/dev/null 2>&1 || fail "kubectl is required unless --base-url is supplied"
    kubectl port-forward --address 127.0.0.1 -n "$NAMESPACE" \
        service/booking-engine-service 18080:80 >/dev/null 2>&1 &
    PORT_FORWARD_PID=$!
    BASE_URL="http://127.0.0.1:18080"
fi
BASE_URL="${BASE_URL%/}"

api_ready=false
for _ in {1..30}; do
    if curl --silent --fail --max-time 2 "$BASE_URL/health" >/dev/null 2>&1; then
        api_ready=true
        break
    fi
    sleep 1
done
[[ "$api_ready" == true ]] || fail "API did not become available at ${BASE_URL}"

admin_request() {
    local method="$1"
    local path="$2"
    local payload="${3:-}"
    local -a arguments=(--silent --show-error --fail --request "$method" --header "@${HEADER_FILE}")

    if [[ -n "$payload" ]]; then
        arguments+=(--header "Content-Type: application/json" --data "$payload")
    fi

    curl "${arguments[@]}" "${BASE_URL}${path}"
}

if [[ -z "$TENANT_ID" ]]; then
    tenant_payload="$(jq -n \
        --arg name "$TENANT_NAME" \
        --arg slug "$TENANT_SLUG" \
        --arg ianaTimezone "$TENANT_TIMEZONE" \
        '{name: $name, slug: $slug, ianaTimezone: $ianaTimezone}')"
    tenant_response="$(admin_request POST /admin/tenants "$tenant_payload")"
    TENANT_ID="$(jq -er '.tenantId' <<<"$tenant_response")"
fi

resource_payload="$(jq -n \
    --arg name "$RESOURCE_NAME" \
    --arg resourceType "$RESOURCE_TYPE" \
    '{name: $name, resourceType: $resourceType, capacity: 1, bufferMinutesAfter: 0}')"
resource_response="$(admin_request POST "/admin/tenants/${TENANT_ID}/resources" "$resource_payload")"
RESOURCE_ID="$(jq -er '.resourceId' <<<"$resource_response")"

availability_payload='{"windows":[{"dayOfWeek":"Monday","startLocalTime":"09:00:00","endLocalTime":"17:00:00"},{"dayOfWeek":"Tuesday","startLocalTime":"09:00:00","endLocalTime":"17:00:00"},{"dayOfWeek":"Wednesday","startLocalTime":"09:00:00","endLocalTime":"17:00:00"},{"dayOfWeek":"Thursday","startLocalTime":"09:00:00","endLocalTime":"17:00:00"},{"dayOfWeek":"Friday","startLocalTime":"09:00:00","endLocalTime":"17:00:00"},{"dayOfWeek":"Saturday","startLocalTime":"09:00:00","endLocalTime":"17:00:00"},{"dayOfWeek":"Sunday","startLocalTime":"09:00:00","endLocalTime":"17:00:00"}]}'
admin_request PUT "/admin/tenants/${TENANT_ID}/resources/${RESOURCE_ID}/availability" "$availability_payload" >/dev/null

member_payload="$(jq -n \
    --arg userId "$USER_ID" \
    --arg role "$MEMBER_ROLE" \
    '{role: $role, isActive: true} + (if $userId == "" then {} else {userId: $userId} end)')"
member_response="$(admin_request POST "/admin/tenants/${TENANT_ID}/members" "$member_payload")"
USER_ID="$(jq -er '.userId' <<<"$member_response")"

token_payload="$(jq -n --arg userId "$USER_ID" --argjson lifetimeMinutes "$LIFETIME_MINUTES" \
    '{userId: $userId, lifetimeMinutes: $lifetimeMinutes}')"
token_response="$(admin_request POST "/admin/tenants/${TENANT_ID}/tokens" "$token_payload")"
ACCESS_TOKEN="$(jq -er '.accessToken' <<<"$token_response")"

printf 'Tenant ID: %s\n' "$TENANT_ID"
printf 'Resource ID: %s\n' "$RESOURCE_ID"
printf 'User ID: %s\n' "$USER_ID"
printf 'Access token: %s\n' "$ACCESS_TOKEN"
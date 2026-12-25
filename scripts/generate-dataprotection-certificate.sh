#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
MODE="${1:-aspire}"

if [[ "$MODE" != "aspire" && "$MODE" != "print" ]]; then
    echo "Usage: $(basename "$0") [aspire|print]" >&2
    echo "  aspire: store the generated certificate in AppHost user secrets (default)" >&2
    echo "  print:  print the base64 PFX for provisioning a Kubernetes Secret" >&2
    exit 2
fi

TEMP_DIR="$(mktemp -d "${REPO_ROOT}/.dataprotection-certificate.XXXXXX")"
trap 'rm -rf "$TEMP_DIR"' EXIT

openssl req -x509 -newkey rsa:2048 -sha256 -days 3650 -nodes \
    -subj "/CN=BookingEngine Data Protection" \
    -keyout "${TEMP_DIR}/private-key.pem" \
    -out "${TEMP_DIR}/certificate.pem"
openssl pkcs12 -export \
    -inkey "${TEMP_DIR}/private-key.pem" \
    -in "${TEMP_DIR}/certificate.pem" \
    -out "${TEMP_DIR}/certificate.pfx" \
    -passout pass: \
    -keypbe AES-256-CBC \
    -certpbe AES-256-CBC \
    -macalg sha256

CERTIFICATE_BASE64="$(base64 < "${TEMP_DIR}/certificate.pfx" | tr -d '\r\n')"

if [[ "$MODE" == "aspire" ]]; then
    dotnet user-secrets set "Parameters:dataprotection-certificate" "$CERTIFICATE_BASE64" \
        --project "${REPO_ROOT}/src/BookingEngine.AppHost"
    echo "Stored the Data Protection certificate in AppHost user secrets." >&2
    echo "Keep this certificate stable; replacing it makes previously encrypted keys unreadable." >&2
else
    printf '%s\n' "$CERTIFICATE_BASE64"
fi
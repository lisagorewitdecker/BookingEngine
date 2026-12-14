#!/bin/bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$SCRIPT_DIR"
export KUBECONFIG="${KUBECONFIG:-$HOME/.kube/config}"

usage() {
    echo "Usage: $(basename "$0") [--purge-secrets] [--purge-namespace]"
    echo ""
    echo "Removes the BookingEngine workloads from the booking-engine namespace."
    echo "The Namespace, both Secrets, and the PostgreSQL, Redis, and backup PVCs are kept by default."
    echo ""
    echo "  --purge-secrets     Also delete booking-engine-secrets and booking-engine-db-secret."
    echo "  --purge-namespace   Also delete the booking-engine namespace and everything left in it, including Secrets and PVCs."
}

PURGE_SECRETS=false
PURGE_NAMESPACE=false
for ARG in "$@"; do
    case "$ARG" in
        --purge-secrets)
            PURGE_SECRETS=true
            ;;
        --purge-namespace)
            PURGE_NAMESPACE=true
            ;;
        -h|--help)
            usage
            exit 0
            ;;
        *)
            echo "❌ Unknown argument: ${ARG}" >&2
            usage >&2
            exit 2
            ;;
    esac
done

echo "🧹 Cleaning up BookingEngine Kubernetes deployment..."

echo "🗑️  Deleting ingress and autoscaling resources..."
kubectl delete -f k8s-ingress-hpa.yaml --namespace booking-engine --ignore-not-found

echo "🗑️  Deleting deployment resources while preserving the Namespace, Secrets, and PVCs..."
DEPLOYMENT_RESOURCES="$(awk '
function flush_document() {
    if (document != "" && !is_preserved) {
        printf "%s", document
    }
    document = ""
    is_preserved = 0
}
/^---[[:space:]]*$/ {
    flush_document()
    document = $0 ORS
    next
}
{
    if ($0 ~ /^[[:space:]]*kind:[[:space:]]*/) {
        kind = $0
        sub(/^[[:space:]]*kind:[[:space:]]*/, "", kind)
        sub(/[[:space:]]+#.*$/, "", kind)
        gsub(/["\047[:space:]]/, "", kind)
        if (kind == "Namespace" || kind == "Secret" || kind == "PersistentVolumeClaim") {
            is_preserved = 1
        }
    }
    document = document $0 ORS
}
END {
    flush_document()
}' k8s-deployment.yaml)"

if [[ -z "$DEPLOYMENT_RESOURCES" ]]; then
    echo "❌ No deployment resources remain after filtering k8s-deployment.yaml." >&2
    exit 1
fi

if printf '%s\n' "$DEPLOYMENT_RESOURCES" | awk '
/^[[:space:]]*kind:[[:space:]]*/ {
    kind = $0
    sub(/^[[:space:]]*kind:[[:space:]]*/, "", kind)
    sub(/[[:space:]]+#.*$/, "", kind)
    gsub(/["\047[:space:]]/, "", kind)
    if (kind == "Namespace" || kind == "Secret" || kind == "PersistentVolumeClaim") {
        found_preserved = 1
    }
}
END {
    exit found_preserved ? 0 : 1
}'; then
    echo "❌ Refusing to delete k8s-deployment.yaml because the filtered input still contains a preserved resource." >&2
    exit 1
fi

printf '%s\n' "$DEPLOYMENT_RESOURCES" | kubectl delete -f - --namespace booking-engine --ignore-not-found

if [[ "$PURGE_SECRETS" == true ]]; then
    echo "🗑️  Deleting Secrets (--purge-secrets)..."
    kubectl delete secret booking-engine-secrets booking-engine-db-secret --namespace booking-engine --ignore-not-found
fi

if [[ "$PURGE_NAMESPACE" == true ]]; then
    echo "🗑️  Deleting the booking-engine namespace (--purge-namespace)..."
    kubectl delete namespace booking-engine --ignore-not-found
fi

echo "✅ Cleanup complete!"
echo ""
if [[ "$PURGE_NAMESPACE" == true ]]; then
    echo "The booking-engine namespace was deleted, including both Secrets and the PostgreSQL, Redis, and backup PVCs."
    echo "The database data is deleted when the PVC is removed (the local StorageClass reclaim policy is Delete)."
    echo "Provision both Secrets again before the next deploy."
elif [[ "$PURGE_SECRETS" == true ]]; then
    echo "The namespace and PVCs postgres-data-postgres-0, redis-data-booking-engine-redis-0, and postgres-backups were kept; booking-engine-secrets and booking-engine-db-secret were deleted."
    echo "Provision both Secrets again before the next deploy; the database password must match the one already stored in PostgreSQL."
else
    echo "The booking-engine namespace, both Secrets, and PVCs postgres-data-postgres-0, redis-data-booking-engine-redis-0, and postgres-backups were kept."
    echo "To reset the database, delete its PVC explicitly: kubectl delete pvc postgres-data-postgres-0 -n booking-engine"
    echo "To reset Redis data and the Data Protection key ring, delete its PVC explicitly: kubectl delete pvc redis-data-booking-engine-redis-0 -n booking-engine"
    echo "To delete the retained backup volume and all dumps, run: kubectl delete pvc postgres-backups -n booking-engine"
    echo "To also remove Secrets, run: $(basename "$0") --purge-secrets; to remove the PVC too, use --purge-namespace."
fi

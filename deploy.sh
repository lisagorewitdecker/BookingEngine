#!/bin/bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$SCRIPT_DIR"

REGISTRY="${DOCKER_REGISTRY:-localhost:5000}"
API_IMAGE_NAME="${REGISTRY}/booking-engine-api"
WORKER_IMAGE_NAME="${REGISTRY}/booking-engine-worker"
if [[ $# -ne 1 || -z "$1" ]]; then
    echo "Usage: $(basename "$0") <image-tag>" >&2
    echo "  Example: $(basename "$0") prod-20261130-1" >&2
    echo "  Use a new versioned tag for each rollout; pods are not restarted when the tag is unchanged." >&2
    exit 2
fi
IMAGE_TAG="$1"
export KUBECONFIG="${KUBECONFIG:-$HOME/.kube/config}"

RENDERED_MANIFEST="$(sed -E \
    -e "s|^([[:space:]]*image:[[:space:]]*)[^[:space:]]*/booking-engine-api:[^[:space:]]+|\\1${API_IMAGE_NAME}:${IMAGE_TAG}|" \
    -e "s|^([[:space:]]*image:[[:space:]]*)[^[:space:]]*/booking-engine-worker:[^[:space:]]+|\\1${WORKER_IMAGE_NAME}:${IMAGE_TAG}|" \
    k8s-deployment.yaml)"
API_IMAGE_LINE="        image: ${API_IMAGE_NAME}:${IMAGE_TAG}"
WORKER_IMAGE_LINE="        image: ${WORKER_IMAGE_NAME}:${IMAGE_TAG}"
if [[ "$(grep -Fxc "$API_IMAGE_LINE" <<<"$RENDERED_MANIFEST" || true)" != "1" ]]; then
    echo "❌ Could not render exactly one API image line in k8s-deployment.yaml: ${API_IMAGE_LINE}" >&2
    exit 1
fi
if [[ "$(grep -Fxc "$WORKER_IMAGE_LINE" <<<"$RENDERED_MANIFEST" || true)" != "1" ]]; then
    echo "❌ Could not render exactly one worker image line in k8s-deployment.yaml: ${WORKER_IMAGE_LINE}" >&2
    exit 1
fi

echo "🔐 Checking Kubernetes namespace and broadcast secret..."
kubectl create namespace booking-engine --dry-run=client -o yaml | kubectl apply -f -
if ! BROADCAST_SECRET_KEY_PRESENT="$(kubectl get secret booking-engine-secrets -n booking-engine \
    -o go-template='{{if index .data "internal-broadcast-api-key"}}present{{end}}' 2>/dev/null)" ||
    [[ "${BROADCAST_SECRET_KEY_PRESENT:-}" != "present" ]]; then
    echo "❌ Required Secret booking-engine-secrets/internal-broadcast-api-key is missing in namespace booking-engine."
    echo "   Provision it out of band with key internal-broadcast-api-key before deploying."
    exit 1
fi

for JWT_SECRET_KEY in jwt-signing-key jwt-issuer jwt-audience; do
    if ! JWT_SECRET_KEY_PRESENT="$(kubectl get secret booking-engine-secrets -n booking-engine \
        -o go-template="{{if index .data \"${JWT_SECRET_KEY}\"}}present{{end}}" 2>/dev/null)" ||
        [[ "${JWT_SECRET_KEY_PRESENT:-}" != "present" ]]; then
        echo "❌ Required Secret booking-engine-secrets/${JWT_SECRET_KEY} is missing in namespace booking-engine."
        echo "   The API runs as Production and refuses to start without jwt-signing-key (32+ bytes), jwt-issuer and jwt-audience."
        exit 1
    fi
done

if ! ADMIN_SECRET_KEY_PRESENT="$(kubectl get secret booking-engine-secrets -n booking-engine \
    -o go-template='{{if index .data "admin-api-key"}}present{{end}}' 2>/dev/null)" ||
    [[ "${ADMIN_SECRET_KEY_PRESENT:-}" != "present" ]]; then
    echo "⚠️ Optional Secret key booking-engine-secrets/admin-api-key is not set; /admin will return 401 until it is provisioned." >&2
fi

if ! DATA_PROTECTION_CERTIFICATE_PRESENT="$(kubectl get secret booking-engine-secrets -n booking-engine \
    -o go-template='{{if index .data "dataprotection-certificate"}}present{{end}}' 2>/dev/null)" ||
    [[ "${DATA_PROTECTION_CERTIFICATE_PRESENT:-}" != "present" ]]; then
    echo "⚠️ Optional Secret key booking-engine-secrets/dataprotection-certificate is not set; Data Protection keys will not be encrypted at rest." >&2
fi

echo "🔐 Checking PostgreSQL Secret and storage configuration..."
for DB_SECRET_KEY in connection-string postgres-user postgres-password postgres-db; do
    if ! DB_SECRET_KEY_PRESENT="$(kubectl get secret booking-engine-db-secret -n booking-engine \
        -o go-template="{{if index .data \"${DB_SECRET_KEY}\"}}present{{end}}" 2>/dev/null)" ||
        [[ "${DB_SECRET_KEY_PRESENT:-}" != "present" ]]; then
        echo "❌ Required Secret booking-engine-db-secret/${DB_SECRET_KEY} is missing in namespace booking-engine." >&2
        echo "   Provision booking-engine-db-secret out of band before deploying; see docs/KUBERNETES_DEPLOYMENT.md." >&2
        exit 1
    fi
done

if kubectl get statefulset postgres -n booking-engine >/dev/null 2>&1; then
    POSTGRES_CLAIM_TEMPLATE="$(kubectl get statefulset postgres -n booking-engine \
        -o jsonpath='{.spec.volumeClaimTemplates[0].metadata.name}')"
    if [[ "${POSTGRES_CLAIM_TEMPLATE}" != "postgres-data" ]]; then
        echo "❌ The existing postgres StatefulSet does not use the new postgres-data PVC template." >&2
        echo "   Its storage template is immutable. Recreate it once before deploying the PVC-backed manifest:" >&2
        echo "   kubectl delete statefulset postgres -n booking-engine" >&2
        echo "   This removes the old emptyDir database data. The new PVC will be created on the next deploy." >&2
        exit 1
    fi
fi

echo "🔨 Building BookingEngine API and worker Docker images..."
docker build -f Dockerfile -t "${API_IMAGE_NAME}:${IMAGE_TAG}" -t "${API_IMAGE_NAME}:latest" .
docker build -f Dockerfile.worker -t "${WORKER_IMAGE_NAME}:${IMAGE_TAG}" -t "${WORKER_IMAGE_NAME}:latest" .

echo "📦 Pushing API and worker images to registry..."
docker push "${API_IMAGE_NAME}:${IMAGE_TAG}"
docker push "${API_IMAGE_NAME}:latest"
docker push "${WORKER_IMAGE_NAME}:${IMAGE_TAG}"
docker push "${WORKER_IMAGE_NAME}:latest"

echo "🚀 Deploying to Kubernetes..."

echo "📋 Applying deployment configuration..."
echo "🗑️ Removing the legacy Redis Deployment if present..."
kubectl delete deployment/booking-engine-redis -n booking-engine --ignore-not-found
kubectl apply -f - <<<"$RENDERED_MANIFEST"

echo "🔗 Applying ingress and autoscaling configuration..."
kubectl apply -f k8s-ingress-hpa.yaml

echo "⏳ Waiting for deployment to be ready..."
kubectl rollout status statefulset/postgres -n booking-engine --timeout=5m
kubectl rollout status statefulset/booking-engine-redis -n booking-engine --timeout=5m
kubectl rollout status deployment/booking-engine -n booking-engine --timeout=5m
kubectl rollout status deployment/booking-engine-worker -n booking-engine --timeout=5m

echo "✅ Deployment complete!"
echo ""
echo "📊 Deployment status:"
kubectl get all -n booking-engine
echo ""
echo "🌐 Service endpoints:"
kubectl get service -n booking-engine
echo ""
echo "💾 Database status:"
kubectl get statefulset -n booking-engine
echo ""
echo "✨ BookingEngine is now deployed to Kubernetes!"
echo ""
echo "To access the application:"
echo "  kubectl port-forward -n booking-engine svc/booking-engine-service 8080:80"
echo "  Then visit: http://localhost:8080"
echo ""
echo "To view logs:"
echo "  kubectl logs -n booking-engine deployment/booking-engine -f"
echo "  kubectl logs -n booking-engine deployment/booking-engine-worker -f"
echo ""
echo "To run a backup now:"
echo '  kubectl create job --from=cronjob/postgres-backup "postgres-backup-manual-$(date -u +%Y%m%dT%H%M%SZ)" -n booking-engine'
echo "To verify the newest backup restores correctly:"
echo "  ./scripts/restore-check.sh"
echo ""
echo "To check pod status:"
echo "  kubectl get pods -n booking-engine -w"

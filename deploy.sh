#!/bin/bash
set -euo pipefail

REGISTRY="${DOCKER_REGISTRY:-localhost:5000}"
API_IMAGE_NAME="${REGISTRY}/booking-engine-api"
WORKER_IMAGE_NAME="${REGISTRY}/booking-engine-worker"
IMAGE_TAG="${1:-latest}"
export KUBECONFIG="${KUBECONFIG:-$HOME/.kube/config}"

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
kubectl apply -f k8s-deployment.yaml
kubectl set image deployment/booking-engine booking-engine="${API_IMAGE_NAME}:${IMAGE_TAG}" -n booking-engine
kubectl set image deployment/booking-engine-worker booking-engine-worker="${WORKER_IMAGE_NAME}:${IMAGE_TAG}" -n booking-engine

echo "🔗 Applying ingress and autoscaling configuration..."
kubectl apply -f k8s-ingress-hpa.yaml

echo "⏳ Waiting for deployment to be ready..."
kubectl rollout status deployment/booking-engine-redis -n booking-engine --timeout=5m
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
echo "To check pod status:"
echo "  kubectl get pods -n booking-engine -w"

# Kubernetes Deployment Guide for BookingEngine

## Overview

This guide covers deploying the BookingEngine application to a Kubernetes cluster in a Development environment.

## Prerequisites

- Kubernetes cluster (1.24+) with kubectl configured
- Docker registry (local or remote)
- kubectl CLI installed and configured
- At least 2 worker nodes with 1Gi memory available

## Files Generated

- **Dockerfile**: Multi-stage Docker image for BookingEngine API
- **Dockerfile.worker**: Multi-stage Docker image for the outbox worker
- **k8s-deployment.yaml**: Core Kubernetes resources (Namespace, ConfigMap, database Secret, PostgreSQL StatefulSet, Redis Service/Deployment, and API/worker Deployments)
- **k8s-ingress-hpa.yaml**: Ingress, Pod Disruption Budget, and Horizontal Pod Autoscaler
- **deploy.sh**: Automated deployment script
- **undeploy.sh**: Cleanup script

## Architecture

```
┌─────────────────────────────────────────────────────────┐
│                   Kubernetes Cluster                     │
├─────────────────────────────────────────────────────────┤
│                                                           │
│  ┌────────────────────────────────────────────────────┐  │
│  │  Ingress (booking-engine.local)                   │  │
│  └──────────────────┬─────────────────────────────────┘  │
│                     │                                     │
│  ┌──────────────────▼─────────────────────────────────┐  │
│  │  Service: booking-engine-service (ClusterIP)      │  │
│  └──────────────────┬─────────────────────────────────┘  │
│                     │                                     │
│  ┌──────────────────▼─────────────────────────────────┐  │
│  │  Deployment: booking-engine (2 replicas, HPA)      │  │
│  │  ┌──────────────────────────────────────────────┐  │  │
│  │  │  Pod 1: booking-engine container            │  │  │
│  │  │  - Liveness probe: /health (30s interval)   │  │  │
│  │  │  - Readiness probe: /health (5s interval)   │  │  │
│  │  │  - CPU: 250m requested, 500m limit          │  │  │
│  │  │  - Memory: 512Mi requested, 1Gi limit       │  │  │
│  │  └──────────────────────────────────────────────┘  │  │
│  │  ┌──────────────────────────────────────────────┐  │  │
│  │  │  Pod 2: booking-engine container            │  │  │
│  │  │  (Additional replicas via HPA)              │  │  │
│  │  └──────────────────────────────────────────────┘  │  │
│  └───────────────────────┬────────────────────────────┘  │
│                          │                                │
│  ┌──────────────────────▼──────────────────────────────┐ │
│  │  Service: postgres-service (ClusterIP)             │ │
│  └──────────────────────┬──────────────────────────────┘ │
│                         │                                 │
│  ┌──────────────────────▼──────────────────────────────┐ │
│  │  StatefulSet: postgres (1 replica)                 │ │
│  │  ┌──────────────────────────────────────────────┐  │ │
│  │  │  Pod: postgres-0 (PostgreSQL 16)            │  │ │
│  │  │  - Volume: /var/lib/postgresql/data         │  │ │
│  │  │  - Port: 5432                               │  │ │
│  │  └──────────────────────────────────────────────┘  │ │
│  └──────────────────────────────────────────────────────┘ │
│                                                           │
└─────────────────────────────────────────────────────────┘
```

The `booking-engine-worker` Deployment runs one replica and sends broadcasts to `booking-engine-service` inside the namespace.

## Deployment Steps

### Quick Deploy (Automated)

Provision the shared broadcast key outside the repository before running the deployment script. For example, after creating the namespace:

```bash
kubectl create namespace booking-engine --dry-run=client -o yaml | kubectl apply -f -
kubectl create secret generic booking-engine-secrets \
  --namespace=booking-engine \
  --from-literal=internal-broadcast-api-key='<strong-random-key>'
```

The script checks that `booking-engine-secrets` exists before building or pushing images. Use your cluster's approved secret manager or external-secrets integration in shared and production environments rather than putting the key in this file or a checked-in manifest.

```bash
# Make script executable
chmod +x deploy.sh

# Deploy with default settings (uses localhost:5000 registry)
./deploy.sh

# Deploy with custom registry
DOCKER_REGISTRY=myregistry.azurecr.io ./deploy.sh v1.0.0
```

### Manual Deployment Steps

#### 1. Provision the broadcast key

```bash
kubectl create namespace booking-engine --dry-run=client -o yaml | kubectl apply -f -
kubectl create secret generic booking-engine-secrets \
  --namespace=booking-engine \
  --from-literal=internal-broadcast-api-key='<strong-random-key>'
```

#### 2. Build and push both images

```bash
docker build -f Dockerfile -t myregistry.example/booking-engine-api:latest .
docker build -f Dockerfile.worker -t myregistry.example/booking-engine-worker:latest .
docker push myregistry.example/booking-engine-api:latest
docker push myregistry.example/booking-engine-worker:latest
```

#### 3. Set image references and apply the manifests

Update the two Deployment image references in `k8s-deployment.yaml` to match the pushed images, then apply both manifests:

```bash
kubectl apply -f k8s-deployment.yaml
kubectl apply -f k8s-ingress-hpa.yaml
kubectl rollout status deployment/booking-engine-redis -n booking-engine --timeout=5m
kubectl rollout status deployment/booking-engine -n booking-engine --timeout=5m
kubectl rollout status deployment/booking-engine-worker -n booking-engine --timeout=5m
```

## Configuration

### Environment Variables

**ConfigMap** (`booking-engine-config`):
- `ASPNETCORE_ENVIRONMENT`: Development
- `ASPNETCORE_URLS`: http://+:8080

**Secret** (`booking-engine-db-secret`):
- `connection-string`: PostgreSQL connection string
- `postgres-password`: Database password
- `postgres-user`: Database username
- `postgres-db`: Database name

Both API and worker receive the database connection as `ConnectionStrings__bookingdb`.

### SignalR Redis Backplane

The API reads `ConnectionStrings:redis` and configures the SignalR Redis backplane with the `BookingEngine` channel prefix. The checked-in development manifest runs a single `redis:7-alpine` pod behind `redis-service` and injects `ConnectionStrings__redis=redis-service:6379,abortConnect=false` into every API replica. Aspire similarly creates a `redis` resource and passes its connection string to the API. Without a configured Redis connection, the API keeps the default in-process SignalR manager.

The manifest's Redis instance has no authentication, persistence, or high availability and is only suitable for local development. Use a secured, monitored Redis deployment or managed service in shared and production environments, with network access restricted to the API. Redis Pub/Sub relays broadcasts between currently connected API replicas; it is not a durable event queue, so clients disconnected during a publish can miss that event.

The nginx ingress configures persistent cookie affinity so SignalR negotiation and transport requests stay on one API replica. If using a different ingress or load balancer, configure equivalent session affinity; direct service clients bypass ingress annotations.

To update secrets:

```bash
kubectl create secret generic booking-engine-db-secret \
  --from-literal=connection-string="Server=postgres-service;..." \
  --from-literal=postgres-password="new-password" \
  --namespace=booking-engine \
  --dry-run=client -o yaml | kubectl apply -f -

# Restart pods to pick up new secrets
kubectl rollout restart deployment/booking-engine -n booking-engine
kubectl rollout restart deployment/booking-engine-worker -n booking-engine
```

### Internal Outbox Broadcast Authentication

`POST /internal/outbox/broadcast` requires the `X-Internal-Outbox-Key` header. The API and worker read `InternalBroadcast:ApiKey`; worker startup validation fails if it is missing or blank. Supply the same key to both processes through an approved secret manager or a Kubernetes Secret provisioned out of band. Do not put the real key in this repository or in a checked-in manifest. The worker uses Aspire service discovery at `https+http://api` by default; configure `InternalBroadcast:BaseUrl` only when the API should be reached at a different absolute URI.

The API and worker Deployments in `k8s-deployment.yaml` both reference the same externally provisioned `booking-engine-secrets` Secret and `internal-broadcast-api-key` key. Kubernetes environment-variable name mapping makes `InternalBroadcast__ApiKey` available as `InternalBroadcast:ApiKey` to .NET configuration. The worker also sets `InternalBroadcast__BaseUrl` to the in-cluster API Service, `http://booking-engine-service:80`; update this if the Service name or port changes.

```yaml
env:
- name: InternalBroadcast__ApiKey
  valueFrom:
    secretKeyRef:
      name: booking-engine-secrets
      key: internal-broadcast-api-key
```

For key rotation, scale the worker to zero, update the external Secret, and restart the API so all replicas load the new value. Wait for the API rollout to complete, then scale the worker back to one replica so it loads the same value. Mismatched keys result in 401 responses and retries.

```bash
kubectl scale deployment/booking-engine-worker --replicas=0 -n booking-engine
# Update booking-engine-secrets/internal-broadcast-api-key through your secret manager.
kubectl rollout restart deployment/booking-engine -n booking-engine
kubectl rollout status deployment/booking-engine -n booking-engine --timeout=5m
kubectl scale deployment/booking-engine-worker --replicas=1 -n booking-engine
kubectl rollout status deployment/booking-engine-worker -n booking-engine --timeout=5m
```

### Resource Limits

Current limits (adjustable in `k8s-deployment.yaml`):
- **CPU Request**: 250m (25% of 1 CPU core)
- **CPU Limit**: 500m (50% of 1 CPU core)
- **Memory Request**: 512Mi
- **Memory Limit**: 1Gi

For production, increase these based on load testing.

### Database Configuration

PostgreSQL runs as a StatefulSet with:
- **Image**: postgres:16-alpine
- **Storage**: emptyDir (ephemeral, lost on pod restart)
- **Replicas**: 1 (high availability not configured)

For persistent storage, replace `emptyDir` with PersistentVolumeClaim:

```yaml
volumes:
- name: postgres-data
  persistentVolumeClaim:
    claimName: postgres-pvc
```

### Current Manifest Review

- The API Deployment starts with two replicas and uses a rolling update (`maxSurge: 1`, `maxUnavailable: 0`). Its readiness and liveness probes both call `/health`; there is no startup probe.
- The API requests `250m` CPU and `512Mi` memory, with limits of `500m` CPU and `1Gi` memory. PostgreSQL has separate requests and limits in `k8s-deployment.yaml`.
- The ConfigMap sets `ASPNETCORE_ENVIRONMENT` to `Development`; select an appropriate production environment before a production rollout.
- The checked-in Secret document contains literal PostgreSQL credentials, and PostgreSQL stores its data in `emptyDir`, which is lost when the pod is replaced. Do not use these defaults for production; provision credentials securely and use persistent storage.
- The API and worker images use mutable `latest` tags in the manifest with `imagePullPolicy: Always`; use versioned or immutable image references for reproducible production rollouts.
- `k8s-deployment.yaml` is multi-document and starts with the Namespace. A real apply persists each resource; a server dry-run does not persist the Namespace for later namespaced documents, so it can fail when the namespace is not already present.
- The worker Deployment uses the API Service URL and the same database and broadcast Secret references as the API; deploy the API and worker images together when changing their shared broadcast contract.

## Health Checks

The deployment includes both liveness and readiness probes:

```
Liveness Probe:
- Endpoint: /health
- Initial delay: 30s
- Period: 10s
- Timeout: 5s
- Failure threshold: 3

Readiness Probe:
- Endpoint: /health
- Initial delay: 10s
- Period: 5s
- Timeout: 3s
- Failure threshold: 2
```

If your application doesn't have a `/health` endpoint, update the probes or implement one.

## Accessing the Application

### Via kubectl port-forward

```bash
kubectl port-forward -n booking-engine svc/booking-engine-service 8080:80
```
Then access: `http://localhost:8080`

### Via Ingress

If Ingress Controller is installed:
```bash
# Add to /etc/hosts
127.0.0.1 booking-engine.local

# Access
http://booking-engine.local
```

### Direct Service Access

```bash
kubectl get service -n booking-engine
kubectl describe svc booking-engine-service -n booking-engine
```

## Monitoring & Troubleshooting

### View Deployment Status

```bash
# Overall status
kubectl get all -n booking-engine

# Detailed deployment info
kubectl describe deployment booking-engine -n booking-engine

# Check replica status
kubectl get rs -n booking-engine

# Check pod status
kubectl get pods -n booking-engine -o wide
```

### Quick Pod Triage

Run these checks in order when an application pod is unhealthy or restarting:

```bash
# List the booking-engine pods and choose a pod name
kubectl get pods -n booking-engine -o wide

# Check state, restart counts, exit status, and recent events
kubectl describe pod -n booking-engine <pod-name>

# Read current logs from this specific pod
kubectl logs -n booking-engine <pod-name>

# If the container restarted, inspect its previous logs
kubectl logs -n booking-engine <pod-name> --previous

# Optionally follow this pod's logs in real time
kubectl logs -n booking-engine <pod-name> -f
```

The Deployment is configured for two replicas, and the HPA can scale it to five. Inspect each pod separately when comparing replicas: `kubectl logs -n booking-engine deployment/booking-engine -f` selects one pod per invocation, not all replicas. The `-f` command stays attached until stopped, so run it last when needed.

### Check Database Connectivity

```bash
# Connect to PostgreSQL pod
kubectl exec -it -n booking-engine postgres-0 -- psql -U booking_user -d booking_engine

# Run queries
\dt                  # List tables
SELECT version();    # Check PostgreSQL version
```

### Check Resource Usage

```bash
# CPU and memory usage
kubectl top nodes
kubectl top pods -n booking-engine

# More detailed metrics (if Metrics Server installed)
kubectl get --raw /apis/metrics.k8s.io/v1beta1/namespaces/booking-engine/pods
```

### Validate Deployment YAML

```bash
# Client-side dry run; does not persist resources
kubectl apply -f k8s-deployment.yaml --dry-run=client

# Server-side validation; also does not persist resources
kubectl apply -f k8s-deployment.yaml --dry-run=server
```

`--dry-run=client` avoids changing cluster resources, but `kubectl` may still contact the API server to obtain the OpenAPI schema used for validation. Adding `--validate=false` skips schema validation; it does not guarantee that the command can run offline. `--dry-run=server` validates through the API server without persisting the resources and therefore requires a reachable cluster.

## Scaling

### Manual Scaling

```bash
# Scale to 3 replicas
kubectl scale deployment/booking-engine -n booking-engine --replicas=3

# Check status
kubectl rollout status deployment/booking-engine -n booking-engine
```

### Automatic Scaling (Horizontal Pod Autoscaler)

HPA is configured to:
- **Minimum replicas**: 2
- **Maximum replicas**: 5
- **CPU target**: 70% average utilization
- **Memory target**: 80% average utilization

Monitor HPA status:

```bash
kubectl get hpa -n booking-engine
kubectl describe hpa booking-engine-hpa -n booking-engine
```

## Updating the Application

### Rolling Update

```bash
# Build and push new image
docker build -t booking-engine:v1.1.0 .
docker tag booking-engine:v1.1.0 localhost:5000/booking-engine:v1.1.0
docker push localhost:5000/booking-engine:v1.1.0

# Update deployment
kubectl set image deployment/booking-engine \
  booking-engine=localhost:5000/booking-engine:v1.1.0 \
  -n booking-engine

# Monitor rollout
kubectl rollout status deployment/booking-engine -n booking-engine --timeout=5m

# Rollback if needed
kubectl rollout undo deployment/booking-engine -n booking-engine
```

## Cleanup

### Remove Deployment Only

```bash
./undeploy.sh
```

### Delete Entire Namespace (Including All Data)

```bash
kubectl delete namespace booking-engine
```

## Security Considerations

The deployment includes:
- ✅ Non-root container execution (UID 1000)
- ✅ Read-only root filesystem with /tmp emptyDir
- ✅ Dropped Linux capabilities (CAP_ALL dropped)
- ✅ No privilege escalation allowed
- ✅ RBAC with minimal permissions (ServiceAccount)
- ✅ Secrets for sensitive data
- ✅ Network policies (not configured by default)

For production, additionally consider:
- Network policies to restrict traffic
- Pod Security Policies / Pod Security Standards
- TLS termination at Ingress
- Certificate management (cert-manager)
- Secret encryption at rest
- Regular security scanning of images

## Troubleshooting Common Issues

### Pod stuck in CrashLoopBackOff

```bash
# Check logs
kubectl logs -n booking-engine <pod-name> --previous

# Likely causes:
# - Application failed to start
# - Database connection failed
# - Missing environment variables
```

### Liveness/Readiness Probe Failing

```bash
# Test health endpoint directly
kubectl exec -it -n booking-engine <pod-name> -- curl http://localhost:8080/health

# May need to implement /health endpoint in application
```

### Database Connection Refused

```bash
# Verify postgres pod is running
kubectl get pods -n booking-engine -l app=postgres

# Test connectivity from app pod
kubectl exec -it -n booking-engine <app-pod-name> -- \
  psql -h postgres-service -U booking_user -d booking_engine -c "SELECT 1;"
```

### Insufficient Resources

```bash
# Check node capacity
kubectl describe nodes

# Check if pods are pending due to resource constraints
kubectl describe pod -n booking-engine <pod-name>

# Either add more nodes or reduce resource requests/limits
```

## Next Steps

1. Implement `/health` endpoint in the application if not present
2. Configure persistent storage for PostgreSQL
3. Set up monitoring with Prometheus/Grafana
4. Configure logging aggregation (ELK, Loki, etc.)
5. Set up backup strategy for PostgreSQL
6. Configure SSL/TLS certificates for Ingress
7. Implement network policies for security
8. Set up CI/CD pipeline for automated deployments

## Support

For issues or questions:
1. Follow [Quick Pod Triage](#quick-pod-triage) to inspect pod state and events before reviewing each pod's logs.
2. Use [Validate Deployment YAML](#validate-deployment-yaml) to check manifests without persisting them.
3. Review the [Kubernetes documentation](https://kubernetes.io/docs/).

---

Generated deployment configuration for BookingEngine Kubernetes deployment.

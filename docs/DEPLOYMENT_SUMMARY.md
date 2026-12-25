# BookingEngine Kubernetes Deployment Summary

## ✅ Deployment Package Generated

The checked-in manifest runs BookingEngine in the `Production` environment and supports both local `docker-desktop` iteration and real-cluster preparation. PostgreSQL credentials are provisioned out of band and data uses a PVC. The manifest now includes a nightly same-machine backup and restore check; a real deployment still needs off-cluster backup storage, approved secret management, and the target cluster's ingress, TLS, registry, and metrics requirements.

### Current Local Deployment

Checked against the local `docker-desktop` cluster on 2026-12-01 after the `prod-20261201-3` rollout, namespace `booking-engine`:

| Workload | Ready | Image |
| --- | --- | --- |
| `booking-engine` (API Deployment) | 2/2 | `localhost:5000/booking-engine-api:prod-20261201-3` |
| `booking-engine-worker` (Deployment) | 1/1 | `localhost:5000/booking-engine-worker:prod-20261201-3` |
| `booking-engine-redis` (StatefulSet) | 1/1 | `redis:7-alpine` |
| `postgres` (StatefulSet) | 1/1 | `postgres:16-alpine` |

`k8s-deployment.yaml` still pins the previous API and worker tags (`prod-20261129-5` and `prod-20261129-4`); `deploy.sh` renders the requested tag at deploy time. PostgreSQL uses the bound 5Gi PVC `postgres-data-postgres-0`. Redis now uses append-only persistence on the 1Gi PVC `redis-data-booking-engine-redis-0`. Use a new versioned tag for each rollout and update this table after each deploy.

Open gaps:

- **Storage and backups**: PostgreSQL uses a 5Gi PVC. The manifest dumps the database named by `booking-engine-db-secret/postgres-db` (`booking_engine` in the current cluster) nightly at 02:00 UTC to a 2Gi `postgres-backups` PVC, retaining seven verified dumps. `./scripts/restore-check.sh` restores and compares a fresh dump. Both claims are on the same local storage, so this protects against a PostgreSQL volume failure but not a node or cluster loss; copy dumps off-cluster for production disaster recovery.
- **Redis/Data Protection**: Redis has no password. The API encrypts new Data Protection keys when `booking-engine-secrets/dataprotection-certificate` is provisioned; the Kubernetes reference is optional, so this protection is not active until that key is added and the API rolls out. Existing unencrypted key XML is still readable but is not retroactively encrypted. Deleting the Redis PVC deletes the shared key ring.
- **Secrets**: `booking-engine-db-secret` is provisioned out of band; integrate it with an approved secret manager for real clusters.
- **Ingress and TLS**: the local cluster has no ingress controller or cert-manager, so `booking-engine-ingress` has no address (use `kubectl port-forward`) and no certificate is issued. The API skips HTTPS redirection when it has no HTTPS port or HTTPS listener; configure redirects at a TLS-terminating ingress when one is added.
- **Metrics**: metrics-server `v0.9.1` is installed locally with `--kubelet-insecure-tls` for Docker Desktop's kubelet certificates. The post-rollout HPA check reported `5%/70%` CPU and `17%/80%` memory targets at two replicas; this TLS workaround is local-only, and real clusters should use trusted kubelet certificates.
- **First use**: outside `Development`, provision via the key-protected `/admin` API and `scripts/bootstrap-tenant.sh`; `admin-api-key` is optional at deploy time, and absent means `/admin` returns 401.

### Generated Files

1. **Dockerfile** - Multi-stage Docker build
   - Build stage: Compiles the .NET application
   - Publish stage: Creates optimized release binaries
   - Runtime stage: Lightweight aspnet:11.0 runtime image
   - Includes health checks and curl for diagnostics

   **.dockerignore** excludes `bin/`, `obj/`, local runtime/secrets, IDE/OS files, and docs/tests/scripts from the image build context.

2. **k8s-deployment.yaml** - Core Kubernetes Resources
   - Namespace: `booking-engine`
   - ConfigMap: Application configuration
   - PostgreSQL Secret: `booking-engine-db-secret` is provisioned out of band and is not defined in the manifest
   - PostgreSQL StatefulSet: One replica with a 5Gi `ReadWriteOnce` PVC created from `volumeClaimTemplates`
   - Redis StatefulSet: One replica with AOF enabled and a 1Gi `ReadWriteOnce` PVC mounted at `/data`
   - Deployment: 2 replicas of BookingEngine API with:
     - Resource requests: 250m CPU, 512Mi memory
     - Resource limits: 500m CPU, 1Gi memory
     - Liveness probe: /alive endpoint
     - Readiness probe: /health endpoint
     - Security context: Non-root user (1000)
   - Worker Deployment: non-root user (1000), read-only root filesystem, no capabilities or service-account token, and heartbeat-file liveness probe
   - PostgreSQL backups: 02:00 UTC CronJob writes verified dumps to the retained 2Gi `postgres-backups` PVC and keeps seven
   - Service: ClusterIP for internal access
   - ServiceAccount & RBAC: Minimal permissions

3. **k8s-ingress-hpa.yaml** - Advanced Kubernetes Features
   - Ingress: Route booking traffic to `booking-engine.local`; block `/admin` and `/internal` through a selector-less Service with no endpoints
   - Pod Disruption Budget: Minimum 1 pod always available
   - Horizontal Pod Autoscaler (HPA):
     - Min replicas: 2
     - Max replicas: 5
     - CPU target: 70%
     - Memory target: 80%

4. **deploy.sh** - Automated Deployment Script
   - Builds and pushes `booking-engine-api` and `booking-engine-worker` with a versioned tag plus `latest` aliases
   - Renders the core manifest to the requested registry/tag before applying it, avoiding a rollout to the manifest's older pinned tags
   - Applies Kubernetes manifests
   - Deletes a legacy Redis Deployment if present and waits for the Redis StatefulSet rollout
   - Warns, but does not fail, if the optional `admin-api-key` is absent
   - Shows deployment status
   - Prints the command to run a backup on demand and the restore-check command

5. **undeploy.sh** - Cleanup Script
   - Deletes workload resources while preserving the Namespace, the externally provisioned `booking-engine-secrets`, `booking-engine-db-secret`, and PersistentVolumeClaims including `postgres-backups`
   - `--purge-secrets` also deletes both Secrets; `--purge-namespace` also deletes the namespace
   - Removes the PostgreSQL, Redis, worker, and backup pods but retains the PostgreSQL, Redis, and backup PVCs; deleting the namespace or a PVC removes that claim

6. **KUBERNETES_DEPLOYMENT.md** - Complete Documentation
   - Architecture overview
   - Step-by-step deployment guide
   - Nightly backup schedule, restore-check command, retention policy, and same-machine storage limitation
   - Configuration options
   - Monitoring and troubleshooting
   - Security considerations

7. **FIRST_USE_PROVISIONING.md** - Operator guide for admin-key setup, tenant bootstrap, token claims, and the live rollout sequence

8. **scripts/restore-check.sh** - Creates a fresh backup, restores it into a scratch database, compares table names, migration history, and row counts, then drops the scratch database

### Quick Start

#### Prerequisites
```bash
# Verify Kubernetes cluster access
kubectl cluster-info
kubectl get nodes

# Docker installed and running
docker --version
```

#### Automated Deployment (Recommended)
```bash
cd BookingEngine

# Use a new versioned tag for each rollout; localhost:5000 is the default registry
./deploy.sh prod-20261130-1

# Or with custom registry and version
DOCKER_REGISTRY=myregistry.azurecr.io ./deploy.sh prod-20261130-1
```

Before running the script, provision `booking-engine-secrets` with `internal-broadcast-api-key`, `jwt-signing-key` (at least 32 bytes), `jwt-issuer`, and `jwt-audience`, plus optional `admin-api-key` (at least 32 bytes) for provisioning. Provision `booking-engine-db-secret` with `connection-string`, `postgres-user`, `postgres-password`, and `postgres-db`. Use a secret manager for real clusters; see `KUBERNETES_DEPLOYMENT.md` and `FIRST_USE_PROVISIONING.md` for first-use instructions.

#### Manual Deployment
```bash
# Prefer the script so the manifest is rendered with the same tag that was built and pushed.
./deploy.sh prod-20261130-1

# Verify
kubectl rollout status deployment/booking-engine -n booking-engine --timeout=5m
kubectl rollout status deployment/booking-engine-worker -n booking-engine --timeout=5m
```

### Verification After Deployment

```bash
# Check all resources
kubectl get all -n booking-engine

# Check if pods are running
kubectl get pods -n booking-engine -o wide

# Check service endpoints
kubectl get svc -n booking-engine

# View application logs
kubectl logs -n booking-engine deployment/booking-engine -f

# Access the application
kubectl port-forward -n booking-engine svc/booking-engine-service 8080:80
# Then visit: http://localhost:8080
```

### Database Access

```bash
# PostgreSQL is automatically set up with:
# Host: postgres-service (accessible within cluster)
# Port: 5432
# Database: booking_engine
# User: booking_user
# Password: provided through booking-engine-db-secret; do not print Secret values

# Connect directly (from outside cluster):
kubectl port-forward -n booking-engine postgres-0 5432:5432
psql -h localhost -U booking_user -d booking_engine
```

### Configuration

**To change database credentials:**
`booking-engine-db-secret` is provisioned out of band. For an initialized database, changing the Secret alone does not change PostgreSQL's stored password; rotate the role, update the Secret, and restart both API and worker Deployments as described in `CONFIGURATION.md`.

**To change resource limits:**
1. Edit resources section in `k8s-deployment.yaml` deployment spec
2. Apply: `kubectl apply -f k8s-deployment.yaml`
3. Pods will be recreated with new limits

**To change replicas:**
1. Manual: `kubectl scale deployment/booking-engine -n booking-engine --replicas=4`
2. HPA will adjust between 2-5 based on CPU/memory usage

### Health Checks

Your deployment includes:
- **Liveness probe** (/health): Checks if pod is alive - restarts if fails
- **Readiness probe** (/health): Checks if pod is ready for traffic

| Workload | Probe | Timeout | Period | Failure threshold |
| --- | --- | ---: | ---: | ---: |
| API | Liveness | 5s | 10s | 6 |
| API | Readiness | 5s | 5s | 3 |
| Redis | Liveness | 5s | 10s | 6 |
| Redis | Readiness | 3s | 5s | 3 |
| PostgreSQL | Liveness | 5s | 10s | 6 |

The liveness settings tolerate about 60 seconds of failed probes before a restart; readiness failures only stop traffic to a pod.

⚠️ **Note**: Ensure your application implements a `/health` endpoint, or update the probes in `k8s-deployment.yaml`.

### Security Features

✅ Non-root container execution
✅ Dropped Linux capabilities
✅ Read-only root filesystem with /tmp emptyDir
✅ No privilege escalation
✅ RBAC with minimal permissions
✅ Secrets for sensitive data
✅ Resource limits to prevent resource exhaustion

### Monitoring

```bash
# Watch pod status in real-time
kubectl get pods -n booking-engine -w

# Monitor HPA decisions
kubectl get hpa -n booking-engine -w

# Check resource usage
kubectl top pods -n booking-engine

# View events
kubectl get events -n booking-engine --sort-by='.lastTimestamp'
```

### Troubleshooting

```bash
# If pods crash immediately
kubectl logs -n booking-engine <pod-name> --previous

# If liveness/readiness probes fail
kubectl describe pod -n booking-engine <pod-name>

# If database connection fails
kubectl exec -it -n booking-engine postgres-0 -- psql -U booking_user -d booking_engine -c "SELECT 1;"

# Check deployment events
kubectl describe deployment/booking-engine -n booking-engine
```

### Cleanup

```bash
# Removes workload resources, but keeps the namespace, both Secrets, and the PostgreSQL/Redis PVCs.
./undeploy.sh

# Delete both Secrets, but keep the namespace and PVCs; or delete the namespace and PVCs too.
./undeploy.sh --purge-secrets
./undeploy.sh --purge-namespace
```

### Next Steps

1. ⏳ Integrate the out-of-band database Secret with an approved secret manager.
2. ⏳ Configure PostgreSQL PVC backups, restore testing, and production retention.
3. ⏳ Define first-use tenant/resource provisioning; non-Development deployments do not seed test data.
4. ⏳ Configure ingress, a real hostname, TLS/cert-manager, a reachable registry, and metrics-server for the target cluster.
5. ⏳ Add a Prometheus exporter if `/metrics` scraping is required, and configure network policies and logging.

### Important Notes

- **Image Registry**: Deployment uses `localhost:5000` by default (Kubernetes Docker Desktop)
  - For other registries, pass `DOCKER_REGISTRY=...` to `deploy.sh`; it renders both image references at apply time.
  - Configure ImagePullSecret or workload identity for a private remote registry as appropriate.

- **Database Persistence**: PostgreSQL uses the `postgres-data-postgres-0` PVC (5Gi, `ReadWriteOnce`)
  - Normal undeploy keeps the claim and data; deleting the namespace or PVC removes the claim
  - The local StorageClass uses reclaim policy `Delete`; configure backups and retention for real clusters

- **Redis and Data Protection**: Both API replicas share the Redis key ring stored in the `BookingEngine:DataProtection-Keys` list; the 1Gi `redis-data-booking-engine-redis-0` PVC with AOF preserves it across Redis pod restarts. Provision `booking-engine-secrets/dataprotection-certificate` for new key XML to be encrypted at rest; existing unencrypted XML is not rewritten. Redis has no password, so this Redis configuration remains local-only.

- **Redis `SocketClosed`**: This SignalR backplane log indicates that Redis closed or interrupted its subscription connection (for example during a Redis restart or host stall). The backplane reconnects; after the Redis pod was recreated, its `BookingEngine` channels returned without restarting the API pods.

- **Health Endpoint**: Deployment expects `/health` endpoint
  - If not implemented, update probes to match your endpoint

- **Ingress**: Uses NGINX ingress controller and hostname `booking-engine.local`
  - The local `docker-desktop` cluster has no ingress controller installed, so the Ingress has no address there; use `kubectl port-forward`
  - With a controller installed, add the hostname to `/etc/hosts` or update DNS
  - For production, use proper domain and SSL

### Support & Documentation

- Full documentation: `KUBERNETES_DEPLOYMENT.md`
- Kubernetes docs: https://kubernetes.io/docs/
- .NET on Kubernetes: https://learn.microsoft.com/en-us/dotnet/architecture/cloud-native/

---

**Runtime Environment**: `Production` (`ASPNETCORE_ENVIRONMENT` and `DOTNET_ENVIRONMENT`)
**Local Target**: `docker-desktop` with `localhost:5000` by default
**Application**: BookingEngine (.NET 11)
**Database**: PostgreSQL 16
**Replicas**: 2 (autoscales to 5 max)

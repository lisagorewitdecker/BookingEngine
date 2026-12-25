# Kubernetes Deployment Guide for BookingEngine

## Overview

This guide covers local `docker-desktop` iteration and preparation for a real Kubernetes cluster. The checked-in manifest runs the API and worker with the `Production` environment, uses an out-of-band database Secret and a PVC, but backups, secret-manager integration, ingress, and metrics configuration still need hardening before a real production deployment.

## Prerequisites

- Kubernetes cluster (1.24+) with kubectl configured; a single-node `docker-desktop` cluster is sufficient for local iteration, while multiple nodes are recommended for availability
- Docker registry (local or remote)
- kubectl CLI installed and configured
- Sufficient CPU and memory for the API, worker, Redis, and PostgreSQL workloads

## Files Generated

- **Dockerfile**: Multi-stage Docker image for BookingEngine API
- **Dockerfile.worker**: Multi-stage Docker image for the outbox worker
- **.dockerignore**: Excludes build output, local secrets, and files not needed by either image
- **k8s-deployment.yaml**: Core Kubernetes resources (Namespace, ConfigMap, PostgreSQL and Redis StatefulSets/PVC templates, Redis Service, and API/worker Deployments); database Secrets are provisioned out of band
- **k8s-ingress-hpa.yaml**: Ingress, selector-less blocked Service for `/admin` and `/internal`, Pod Disruption Budget, and Horizontal Pod Autoscaler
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

Provision the required shared application keys outside the repository before running the deployment script. Add the optional `admin-api-key` when first-use provisioning is needed; it must contain at least 32 bytes. For example, after creating the namespace:

```bash
kubectl create namespace booking-engine --dry-run=client -o yaml | kubectl apply -f -
DATAPROTECTION_CERTIFICATE="$(./scripts/generate-dataprotection-certificate.sh print)"
kubectl create secret generic booking-engine-secrets \
  --namespace=booking-engine \
  --from-literal=internal-broadcast-api-key='<strong-random-key>' \
  --from-literal=jwt-signing-key='<at-least-32-random-bytes>' \
  --from-literal=jwt-issuer='<your-issuer>' \
  --from-literal=jwt-audience='<your-audience>' \
  --from-literal=admin-api-key='<optional-32+-byte-random-key>' \
  --from-literal=dataprotection-certificate="${DATAPROTECTION_CERTIFICATE}"
unset DATAPROTECTION_CERTIFICATE
```

Before running `deploy.sh`, provision both Secrets: `booking-engine-secrets` with the four required application keys and, if enabling `/admin`, `admin-api-key`; and `booking-engine-db-secret` with `connection-string`, `postgres-user`, `postgres-password`, and `postgres-db` (see the PostgreSQL Secret instructions below). The Data Protection certificate is optional for compatibility, but without it Redis key XML is unencrypted at rest; the script warns when it is absent. The script also warns when the optional admin key is absent; without it, every `/admin` request returns 401, and a configured key under 32 bytes prevents API startup. Use your cluster's approved secret manager or external-secrets integration in shared and production environments rather than putting secret values in this file or a checked-in manifest.

If the cluster still has the old `emptyDir` PostgreSQL StatefulSet, the script stops before building images because `volumeClaimTemplates` is immutable. Follow the one-time recreation instructions under Database Configuration; the old `emptyDir` data is lost when that StatefulSet is removed.

```bash
# Make script executable
chmod +x deploy.sh

# Deploy with a unique, versioned tag (default registry: localhost:5000)
./deploy.sh prod-20261130-1

# Deploy with custom registry
DOCKER_REGISTRY=myregistry.azurecr.io ./deploy.sh prod-20261130-1
```

`deploy.sh` builds and pushes `booking-engine-api` and `booking-engine-worker` with the requested versioned tag (and also publishes a `latest` convenience tag). Before applying the core manifest, it renders both Deployment image fields to the requested registry and tag, so it does not first roll out the manifest's older pinned tags. The tag argument is required: `./deploy.sh` without one prints its usage and exits before touching the cluster. Use a new tag for each release; pods are not restarted when the tag is unchanged. The `.dockerignore` excludes host `bin/` and `obj/` output, local secret/environment/runtime files, logs, and docs/tests/scripts from the build context.

On local `docker-desktop`, the cluster pulls from the `localhost:5000` registry running on the same machine. The nodes of a real cluster cannot reach that address, so set `DOCKER_REGISTRY` to a registry they can pull from and configure pull credentials for it.

### Manual Deployment Steps

#### 1. Provision the broadcast key

```bash
kubectl create namespace booking-engine --dry-run=client -o yaml | kubectl apply -f -
DATAPROTECTION_CERTIFICATE="$(./scripts/generate-dataprotection-certificate.sh print)"
kubectl create secret generic booking-engine-secrets \
  --namespace=booking-engine \
  --from-literal=internal-broadcast-api-key='<strong-random-key>' \
  --from-literal=jwt-signing-key='<at-least-32-random-bytes>' \
  --from-literal=jwt-issuer='<your-issuer>' \
  --from-literal=jwt-audience='<your-audience>' \
  --from-literal=dataprotection-certificate="${DATAPROTECTION_CERTIFICATE}"
unset DATAPROTECTION_CERTIFICATE
```

#### 2. Provision the PostgreSQL Secret

`booking-engine-db-secret` is no longer defined in the checked-in manifest. Provision it before deployment with the four required keys; use an approved secret manager instead of literals for shared or real clusters.

```bash
DB_PASSWORD="$(openssl rand -hex 24)"
kubectl create secret generic booking-engine-db-secret \
  --namespace=booking-engine \
  --from-literal=postgres-user=booking_user \
  --from-literal=postgres-password="${DB_PASSWORD}" \
  --from-literal=postgres-db=booking_engine \
  --from-literal=connection-string="Server=postgres-service;Port=5432;Database=booking_engine;User Id=booking_user;Password=${DB_PASSWORD};" \
  --dry-run=client -o yaml | kubectl apply -f -
unset DB_PASSWORD
```

The previous sample password `booking_password` remains in git history; never reuse it on a real cluster. Applying the new manifest does not delete a Secret already present in the cluster. `deploy.sh` checks for this Secret and all four keys before building or pushing images.

#### 3. Build and push both images

```bash
TAG=prod-20261130-1
REGISTRY=myregistry.example
docker build -f Dockerfile -t "$REGISTRY/booking-engine-api:$TAG" -t "$REGISTRY/booking-engine-api:latest" .
docker build -f Dockerfile.worker -t "$REGISTRY/booking-engine-worker:$TAG" -t "$REGISTRY/booking-engine-worker:latest" .
docker push "$REGISTRY/booking-engine-api:$TAG"
docker push "$REGISTRY/booking-engine-api:latest"
docker push "$REGISTRY/booking-engine-worker:$TAG"
docker push "$REGISTRY/booking-engine-worker:latest"
```

#### 4. Set image references and apply the manifests

For a manual rollout, update both Deployment image references in `k8s-deployment.yaml` to the exact pushed versioned tags, then apply both manifests. The recommended `deploy.sh` flow renders these image references for you:

```bash
kubectl apply -f k8s-deployment.yaml
kubectl apply -f k8s-ingress-hpa.yaml
kubectl rollout status statefulset/postgres -n booking-engine --timeout=5m
kubectl rollout status statefulset/booking-engine-redis -n booking-engine --timeout=5m
kubectl rollout status deployment/booking-engine -n booking-engine --timeout=5m
kubectl rollout status deployment/booking-engine-worker -n booking-engine --timeout=5m
```

## Configuration

### Environment Variables

**ConfigMap** (`booking-engine-config`):
- `ASPNETCORE_ENVIRONMENT`: Production
- `DOTNET_ENVIRONMENT`: Production
- `ASPNETCORE_URLS`: http://+:8080

**Secret** (`booking-engine-db-secret`):
- `connection-string`: PostgreSQL connection string
- `postgres-password`: Database password
- `postgres-user`: Database username
- `postgres-db`: Database name

Provision this Secret out of band before deployment; `deploy.sh` verifies all four keys before it builds images. The PostgreSQL container reads `POSTGRES_PASSWORD` only when initializing an empty data directory. Changing the Secret alone does not rotate the password of an initialized database; use the rotation procedure in `docs/CONFIGURATION.md`.

Both API and worker receive the database connection as `ConnectionStrings__bookingdb`.

### SignalR Redis Backplane

The API reads `ConnectionStrings:redis` and configures the SignalR Redis backplane with the `BookingEngine` channel prefix. The development manifest runs one `redis:7-alpine` replica as the `booking-engine-redis` StatefulSet behind `redis-service` and injects `ConnectionStrings__redis=redis-service:6379,abortConnect=false` into every API replica. Redis starts with append-only persistence enabled (`--appendonly yes --dir /data`) and stores its data on the 1Gi `ReadWriteOnce` claim `redis-data-booking-engine-redis-0`, mounted at `/data`. Aspire similarly creates a `redis` resource and passes its connection string to the API. Without a configured Redis connection, the API keeps the default in-process SignalR manager.

The local Redis instance has no authentication or high availability and is only suitable for local development. Use a secured, monitored Redis deployment or managed service in shared and production environments, with network access restricted to the API. Redis Pub/Sub relays broadcasts between currently connected API replicas; it is not a durable event queue, so clients disconnected during a publish can miss that event.

### Data Protection Key Ring

When a Redis connection string is configured, both API replicas use the `BookingEngine` Data Protection application name and store their XML key ring in the Redis list `BookingEngine:DataProtection-Keys`. The Redis AOF and PVC preserve the list across Redis pod recreation; deleting the PVC or namespace deletes the key ring. The API reads the base64 PKCS#12 certificate from `DataProtection__CertificateBase64`, which the manifest maps from `booking-engine-secrets/dataprotection-certificate`; the Secret reference is optional so an existing cluster can still deploy, but without it the key XML is unencrypted and ASP.NET Core logs `No XML encryptor configured`. All API replicas must use the same certificate. Generate a development certificate with `./scripts/generate-dataprotection-certificate.sh print` and provision the output through an approved secret manager. Keep the private key backed up and stable: replacing it without a coordinated key-ring transition makes old encrypted keys unavailable and invalidates cookies and antiforgery tokens that use them. Redis itself also needs authentication and restricted network access outside local development.

### Health Endpoints and Probes

The API exposes `/alive` and `/health` in every environment. `/alive` checks only the process and is used by the API liveness probe and the Docker image healthcheck. `/health` runs a bounded PostgreSQL `SELECT 1` and, when Redis is configured, a Redis `PING`; it is used for Kubernetes readiness. PostgreSQL failure produces 503 `Unhealthy`, taking API pods out of the Service without restarting them. Redis-only failure produces 200 `Degraded`, because booking still needs only PostgreSQL while SignalR live updates are impaired.

### Worker Security and Liveness

The worker pod runs as UID 1000 with a read-only root filesystem, no Linux capabilities, no privilege escalation, and no service-account token. `/tmp` is an `emptyDir` for the heartbeat file. The polling loop updates `OutboxWorker__HeartbeatFilePath` at most every 10 seconds, including after each message in a batch; I/O failures are logged without terminating the worker. Kubernetes checks that `/tmp/outbox-worker.heartbeat` is younger than two minutes, starting after 60 seconds and probing every 30 seconds with three failures allowed, so a stopped polling loop is restarted after about three minutes.

### Redis `SocketClosed` Log Entries

`StackExchange.Redis.RedisConnectionException: SocketClosed` on the SignalR subscription connection means the Redis-side socket was closed or interrupted, for example during a Redis restart or a long host stall. The backplane is configured to reconnect; after a Redis restart, the `BookingEngine` SignalR channels should reappear without restarting the API pods. The more tolerant liveness probes reduce restarts during short stalls but do not eliminate the underlying cause of a prolonged host stall.

The nginx ingress configures persistent cookie affinity so SignalR negotiation and transport requests stay on one API replica. If using a different ingress or load balancer, configure equivalent session affinity; direct service clients bypass ingress annotations.

The database Secret is provisioned out of band and is not included in the checked-in manifest. Use an approved secret-manager integration for shared and real clusters. When rotating the database password, change the PostgreSQL role and update the Secret, then restart both API and worker Deployments; changing the Secret alone does not change PostgreSQL's stored password.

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
- **Storage**: a 5Gi `ReadWriteOnce` PVC from `volumeClaimTemplates` (the cluster default StorageClass is used)
- **Replicas**: 1 (high availability not configured)
- **PVC name**: `postgres-data-postgres-0`; deleting the StatefulSet or running `./undeploy.sh` keeps the PVC and its data

The volume is mounted at `/var/lib/postgresql/data`, and `PGDATA` points to a subdirectory so files such as `lost+found` at the volume root do not prevent initialization. The local `standard` StorageClass uses the `local-path` provisioner with reclaim policy `Delete`; data is removed when the PVC is deleted (including when its namespace is deleted). Configure backups and a suitable StorageClass for a real cluster.

#### One-time recreation for an existing emptyDir StatefulSet

Kubernetes does not allow adding `volumeClaimTemplates` to an existing StatefulSet. On the first deployment of this manifest, `deploy.sh` stops before building images and prints the required command if it finds the old StatefulSet. Deleting it also deletes its pod and the old `emptyDir` data; this procedure does not migrate that data.

```bash
kubectl delete statefulset postgres -n booking-engine
./deploy.sh prod-YYYYMMDD-N
kubectl get pvc postgres-data-postgres-0 -n booking-engine
kubectl rollout status statefulset/postgres -n booking-engine --timeout=5m
```

Choose a new versioned tag in place of `prod-YYYYMMDD-N`. The next deploy creates the StatefulSet with its PVC template. Do not delete the PVC to remove only the workload.

### Current Manifest Review

- The API Deployment starts with two replicas and uses a rolling update (`maxSurge: 1`, `maxUnavailable: 0`). Its liveness probe calls `/alive`, readiness calls `/health`, and there is no startup probe.
- Redis runs as a one-replica StatefulSet with append-only persistence and PVC `redis-data-booking-engine-redis-0` (1Gi, `ReadWriteOnce`).
- The API requests `250m` CPU and `512Mi` memory, with limits of `500m` CPU and `1Gi` memory. PostgreSQL has separate requests and limits in `k8s-deployment.yaml`.
- The ConfigMap sets both `ASPNETCORE_ENVIRONMENT` and `DOTNET_ENVIRONMENT` to `Production`.
- The API reads optional `Admin__ApiKey` from `booking-engine-secrets/admin-api-key`. `/admin` fails closed when the key is absent; the public Ingress routes `/admin` and `/internal` to `booking-engine-blocked`, a Service with no selector or endpoints.
- `booking-engine-db-secret` is provisioned out of band and must contain `connection-string`, `postgres-user`, `postgres-password`, and `postgres-db`. PostgreSQL stores data in the `postgres-data-postgres-0` PVC; the existing `emptyDir` StatefulSet must be deleted once before this immutable volume template can be applied.
- The manifest currently pins `localhost:5000/booking-engine-api:prod-20261129-5` and `localhost:5000/booking-engine-worker:prod-20261129-4`. `deploy.sh <tag>` renders both image fields to the requested registry and versioned tag before applying the manifest; it also pushes `latest` aliases, but the manifest rollout uses the supplied tag.
- `k8s-deployment.yaml` is multi-document and starts with the Namespace. A real apply persists each resource; a server dry-run does not persist the Namespace for later namespaced documents, so it can fail when the namespace is not already present.
- The worker Deployment uses the API Service URL and the same database and broadcast Secret references as the API. Its pod runs as UID 1000 with a read-only root filesystem, dropped capabilities, no service-account token, and a heartbeat liveness probe; deploy the API and worker images together when changing their shared broadcast contract.

### Local `docker-desktop` Cluster Caveats

Checked against the local cluster on 2026-12-01 after the `prod-20261201-3` rollout. The API and worker use the `prod-20261201-3` image tag; the namespace runs the API at 2/2 replicas, one worker, the Redis StatefulSet at 1/1, and PostgreSQL at 1/1. The legacy Redis Deployment is absent.

- **Ingress**: no ingress controller or IngressClass is installed, so `booking-engine-ingress` has no address. Use `kubectl port-forward` (see Accessing the Application) until ingress-nginx is installed.
- **TLS**: cert-manager is not installed, so the `letsencrypt-staging` issuer named in the Ingress annotation does not exist and `booking-engine-tls` is never issued. `booking-engine.local` is a local-only hostname that a public issuer cannot validate; a real cluster needs a real hostname and issuer. The API only applies HTTPS redirection when an HTTPS port or HTTPS listener is configured; the local port-forward is HTTP, and a TLS-terminating ingress should handle external HTTP-to-HTTPS redirects.
- **Autoscaling**: metrics-server `v0.9.1` is installed in this local cluster, so `booking-engine-hpa` receives CPU and memory metrics. The post-rollout check reported `5%/70%` CPU and `17%/80%` memory with two replicas. The local metrics-server uses `--kubelet-insecure-tls` because Docker Desktop's kubelet serving certificate is not trusted by the metrics-server; do not use that workaround on a production cluster.
- **Database storage and backups**: the local PostgreSQL StatefulSet uses PVC `postgres-data-postgres-0`, and the 02:00 UTC `postgres-backup` CronJob writes verified dumps to the separate 2Gi `postgres-backups` PVC, retaining seven. The local StorageClass has reclaim policy `Delete`; normal undeploy retains both claims while namespace deletion removes them. Both volumes are on the same machine, so copy dumps off-cluster for protection against node loss.
- **Redis and key ring**: Redis AOF data is on `redis-data-booking-engine-redis-0` (1Gi, `ReadWriteOnce`); normal undeploy retains this claim. Data Protection keys are stored in the `BookingEngine:DataProtection-Keys` Redis list. New keys are encrypted when `booking-engine-secrets/dataprotection-certificate` is provisioned; existing unencrypted key XML is not rewritten, and Redis itself has no password. The Redis instance remains local-development-only; there are no Redis backups.

To install the same pinned metrics-server release on a local Docker Desktop cluster, use the upstream manifest and add the local-only kubelet TLS workaround:

```bash
kubectl apply -f https://github.com/kubernetes-sigs/metrics-server/releases/download/v0.9.1/components.yaml
kubectl patch deployment metrics-server -n kube-system --type=json \
  -p='[{"op":"add","path":"/spec/template/spec/containers/0/args/-","value":"--kubelet-insecure-tls"}]'
kubectl rollout status deployment/metrics-server -n kube-system --timeout=2m
kubectl top pods -n booking-engine
kubectl get hpa -n booking-engine
```

Remove the cluster-wide installation with `kubectl delete -f https://github.com/kubernetes-sigs/metrics-server/releases/download/v0.9.1/components.yaml`.

### First Use Outside Development

The application does not seed tenant/resource test data outside `Development`. Set `booking-engine-secrets/admin-api-key` to a random value of at least 32 bytes, then run the bootstrap script from the repository. It opens a loopback-only port-forward by default, creates a tenant, resource, Monday-to-Sunday schedule, and active Admin member, then prints the IDs and a 60-minute token:

```bash
./scripts/bootstrap-tenant.sh
# Add to an existing tenant instead of creating another tenant:
./scripts/bootstrap-tenant.sh --tenant-id <tenant-guid>
# Or use an existing local port-forward/API URL:
./scripts/bootstrap-tenant.sh --base-url http://127.0.0.1:8080 --tenant-id <tenant-guid>
```

The script reads the key from the Kubernetes Secret unless `ADMIN_API_KEY` is set in its environment. Treat the returned token as a secret. The admin key is not exposed through the public Ingress; use the script's `kubectl port-forward` or another private path. The `/admin` API can create/list tenants, create resources, replace availability, create/update memberships, and issue tokens for active members. Tokens use `sub` (user GUID), `tenant_id` (tenant GUID), and `role` (`Admin` or `Member`); they are signed with the same HS256 key, issuer, and audience the API validates.

Booking and slot requests remain public and tenant-header scoped; the slots request must include `X-Tenant-Id`:

```bash
curl -H "X-Tenant-Id: <tenant-guid>" \
  "http://localhost:8080/api/availability/slots?resourceId=<resource-guid>&date=2026-11-30"
```

Only active members whose token names the requested tenant can connect with `?tenantId=` or join a SignalR tenant group. The browser check's Kubernetes mode also provisions a member and fetches its token through `/admin`; it needs the optional admin key. The internal broadcast endpoint remains protected by its separate `X-Internal-Outbox-Key`.

## Health Checks

The API uses separate liveness and readiness endpoints, and the worker uses its heartbeat file for liveness:

| Workload | Probe | Initial delay | Period | Timeout | Failure threshold |
| --- | --- | ---: | ---: | ---: | ---: |
| API | Liveness (`/alive`) | 30s | 10s | 5s | 6 |
| API | Readiness (`/health`) | 10s | 5s | 5s | 3 |
| Worker | Liveness (heartbeat file) | 60s | 30s | 5s | 3 |
| Redis | Liveness (TCP) | 5s | 10s | 5s | 6 |
| Redis | Readiness (TCP) | 2s | 5s | 3s | 3 |
| PostgreSQL | Liveness (`pg_isready`) | 30s | 10s | 5s | 6 |

The API, Redis, and PostgreSQL liveness probes tolerate about 60 seconds of failed checks before Kubernetes restarts a container. The worker probe requires a heartbeat younger than two minutes and allows three failed checks, so it restarts after about three minutes without a heartbeat. Readiness failures remove a pod from service but do not restart it.

## PostgreSQL Backups and Restore Check

The manifest creates a `postgres-backup` CronJob at 02:00 UTC and a separate 2Gi `postgres-backups` PVC. The Job reads `postgres-db`, `postgres-user`, and `postgres-password` from `booking-engine-db-secret`, and dumps the database named by `postgres-db` (currently `booking_engine`) to `/backups/bookingdb-<UTC timestamp>.dump`. It validates each custom-format dump with `pg_restore --list` before renaming the `.partial` file, then retains the newest seven completed dumps. Failed runs remove both the partial file and any final file created by that run.

Run the CronJob on demand with the command printed by `deploy.sh`:

```bash
kubectl create job --from=cronjob/postgres-backup \
  "postgres-backup-manual-$(date -u +%Y%m%dT%H%M%SZ)" -n booking-engine
```

To create a fresh dump, restore it into a uniquely named scratch database, compare the table list, EF migration history, and row counts with the live database, and drop the scratch database, run:

```bash
./scripts/restore-check.sh
```

Run the check during a quiet period so concurrent writes do not change the live row counts while the dump is being compared. The PVC uses the cluster's local storage and stays on the same machine; it protects against loss of the PostgreSQL data volume, not loss of the node or cluster. Copy backups to off-cluster storage before treating this as production disaster recovery. `undeploy.sh` keeps `postgres-backups` by default; deleting the namespace or that PVC deletes the dumps.

## Accessing the Application

### Via kubectl port-forward

```bash
kubectl port-forward -n booking-engine svc/booking-engine-service 8080:80
```
Then access: `http://localhost:8080`

### Via Ingress

Requires an ingress controller, which the local `docker-desktop` cluster does not have by default (see Local `docker-desktop` Cluster Caveats). If one is installed:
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
# Build, push, and roll out both API and worker with one versioned tag
./deploy.sh prod-20261130-2

# Monitor rollout
kubectl rollout status deployment/booking-engine -n booking-engine --timeout=5m

# Rollback if needed
kubectl rollout undo deployment/booking-engine -n booking-engine
```

## Cleanup

### Remove Workloads and Retain the Namespace/Secrets

```bash
./undeploy.sh
```

`undeploy.sh` removes the workload resources but filters the Namespace and Secret documents out of `k8s-deployment.yaml`; it leaves the namespace, both externally provisioned Secrets, and the PostgreSQL and Redis PVCs in place. Database data and the Redis key ring survive workload removal and StatefulSet recreation. Running it again when the resources are already gone is safe.

```bash
# Also delete booking-engine-secrets and booking-engine-db-secret
./undeploy.sh --purge-secrets

# Also delete the namespace and everything left in it, including both Secrets and the PVC
./undeploy.sh --purge-namespace
```

After either purge, provision both Secrets again before the next deploy; `deploy.sh` refuses to run without them. After `--purge-secrets` alone, the PVCs still exist, so the new database Secret's password must match the password already stored in PostgreSQL (or rotate the role before recreating the Secret). To intentionally reset only the database, delete `postgres-data-postgres-0`; to reset Redis and its Data Protection key ring, delete `redis-data-booking-engine-redis-0`. The local StorageClass then deletes the corresponding backing volume.

### Delete the Entire Namespace (Including Shared Secrets)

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

1. Integrate `booking-engine-db-secret` with an approved secret manager and configure PostgreSQL backups and restore testing.
2. Select a production StorageClass and retention policy for the PostgreSQL PVC.
3. Decide on an authenticated tenant/resource provisioning workflow for non-Development environments.
4. For local `docker-desktop`, install ingress-nginx or disable the unused Ingress resource; metrics-server `v0.9.1` is installed locally with the documented kubelet TLS workaround. A real cluster needs a reachable registry, real hostname/TLS issuer, metrics-server configured with trusted kubelet certificates, and a metrics exporter if Prometheus scraping is required.
5. Add worker security context/probes and move its Debug logging setting to environment-aware configuration.
6. Configure network policies, logging aggregation, and CI/CD for the target cluster.

## Support

For issues or questions:
1. Follow [Quick Pod Triage](#quick-pod-triage) to inspect pod state and events before reviewing each pod's logs.
2. Use [Validate Deployment YAML](#validate-deployment-yaml) to check manifests without persisting them.
3. Review the [Kubernetes documentation](https://kubernetes.io/docs/).

---

Generated deployment configuration for BookingEngine Kubernetes deployment.

# BookingEngine Environment & Configuration Guide

## Application Configuration

### Environment Variables

#### ASP.NET CORE Configuration
```
ASPNETCORE_ENVIRONMENT=Development
ASPNETCORE_URLS=http://+:8080
ASPNETCORE_LOGGING__LOGLEVEL__DEFAULT=Information
ASPNETCORE_LOGGING__LOGLEVEL__MICROSOFT=Warning
```

#### Public API Rate Limiting

The anonymous slot-lookup and booking-creation endpoints use separate per-pod token buckets keyed by the connection address. IPv6 addresses are grouped by `/64`; forwarded headers are not used. Configure the defaults with environment variables:

```text
RateLimiting__Enabled=true
RateLimiting__SlotLookupPermitLimit=120
RateLimiting__BookingCreatePermitLimit=10
RateLimiting__WindowSeconds=60
```

The slot lookup allows 120 requests per window and the booking endpoint 10, with tokens replenished evenly across the 60-second default window. Set `RateLimiting__Enabled=false` to disable both limits. Permit limits and the window must be greater than zero; invalid values prevent the API from starting. A rejected request receives 429 ProblemDetails with a `Retry-After` header. Limits are per pod, so the aggregate cluster capacity scales with the number of API replicas.

#### Outbox Worker Heartbeat

```text
OutboxWorker__HeartbeatFilePath=/tmp/outbox-worker.heartbeat
```

The heartbeat path is optional; unset or empty disables file writes. In Kubernetes, the worker writes the file in its writable `/tmp` volume, and the liveness probe restarts the container when the file is older than two minutes. The worker refreshes it at most every 10 seconds and logs file I/O errors without stopping its polling loop.

#### Database Connection
```
ConnectionStrings__DefaultConnection=Server=postgres-service;Port=5432;Database=booking_engine;User Id=booking_user;Password=<from-booking-engine-db-secret>;
```

#### Kubernetes-Specific
```
DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false
DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE=false
```

## Secret Management

### Database Credentials

The `booking-engine-db-secret` Secret is provisioned out of band and is not defined in `k8s-deployment.yaml`. It must contain `postgres-user`, `postgres-password`, `postgres-db`, and `connection-string`. Use a generated password for a new database and an approved secret manager on shared or real clusters.

### Provisioning a Secret for a New Database

```bash
DB_PASSWORD="$(openssl rand -hex 24)"
kubectl create secret generic booking-engine-db-secret \
  --from-literal=postgres-user=booking_user \
  --from-literal=postgres-password="${DB_PASSWORD}" \
  --from-literal=postgres-db="booking_engine" \
  --from-literal=connection-string="Server=postgres-service;Port=5432;Database=booking_engine;User Id=booking_user;Password=${DB_PASSWORD};" \
  --namespace=booking-engine \
  --dry-run=client \
  -o yaml | kubectl apply -f -
unset DB_PASSWORD

# List key names only; do not print Secret values.
kubectl get secret booking-engine-db-secret -n booking-engine \
  -o go-template='{{range $k, $v := .data}}{{$k}}{{"\n"}}{{end}}'
```

The old example password `booking_password` is present in git history and must not be reused on a real cluster.

### Administrative API Key

The optional `booking-engine-secrets/admin-api-key` Secret key maps to `Admin:ApiKey` through the `Admin__ApiKey` environment variable. It enables the key-protected `/admin` provisioning routes and must contain at least 32 bytes. If it is absent, `/admin` returns 401; if it is configured with fewer than 32 bytes, API startup fails. `deploy.sh` warns when this optional key is absent but does not block deployments.

Keep the key in an approved secret manager and use the bootstrap script over a loopback-only `kubectl port-forward`; `/admin` is blocked by the public Ingress. When rotating the key, update the Secret through the secret manager and restart the API Deployment so all replicas load the new value. The old key is rejected as soon as the new pods replace the old ones.

### Data Protection Key Ring Certificate

When `DataProtection:CertificateBase64` is configured, the API loads a base64-encoded PKCS#12 (`.pfx`) certificate containing a private key and uses it to encrypt Data Protection keys before they are stored in the shared Redis key ring. Configure `DataProtection__CertificateBase64` as a secret; `DataProtection__CertificatePassword` is optional for password-protected PFX files. In Kubernetes, these map to the optional `booking-engine-secrets/dataprotection-certificate` and `booking-engine-secrets/dataprotection-certificate-password` keys. The certificate must be identical across all API replicas. Without the certificate, the API retains the framework's default key protection behavior and Redis key XML is not encrypted at rest.

For local Aspire runs, generate a self-signed development certificate and save it directly in AppHost user secrets:

```bash
./scripts/generate-dataprotection-certificate.sh aspire
```

For Kubernetes, use the script's `print` mode to produce a base64 PFX value for the out-of-band `booking-engine-secrets/dataprotection-certificate` key. The checked-in API manifest treats this key as optional for compatibility, but `deploy.sh` warns when it is absent. Provision it through an approved secret manager and never commit the generated certificate or its private key.

Keep the certificate backed up and stable. Replacing it without retaining the old certificate makes key-ring entries encrypted with the old certificate unreadable, invalidating protected cookies and antiforgery tokens that rely on those keys. Do not simply replace the configured certificate while retaining the existing Redis key ring; coordinate rotation with a key-ring transition or allow old protected payloads to expire before removing the old key material.

### Rotating an Initialized Database Password

PostgreSQL only uses `POSTGRES_PASSWORD` when initializing an empty data directory; changing the Kubernetes Secret alone does not change the stored role password. Generate a new password, update the PostgreSQL role, update the Secret, and restart both application Deployments:

```bash
DB_PASSWORD="$(openssl rand -hex 24)"
kubectl exec -n booking-engine postgres-0 -- \
  psql -U booking_user -d booking_engine \
  -c "ALTER ROLE booking_user WITH PASSWORD '${DB_PASSWORD}';"
kubectl create secret generic booking-engine-db-secret \
  --from-literal=postgres-user=booking_user \
  --from-literal=postgres-password="${DB_PASSWORD}" \
  --from-literal=postgres-db=booking_engine \
  --from-literal=connection-string="Server=postgres-service;Port=5432;Database=booking_engine;User Id=booking_user;Password=${DB_PASSWORD};" \
  --namespace=booking-engine --dry-run=client -o yaml | kubectl apply -f -
kubectl rollout restart deployment/booking-engine -n booking-engine
kubectl rollout restart deployment/booking-engine-worker -n booking-engine
kubectl rollout status deployment/booking-engine -n booking-engine --timeout=5m
kubectl rollout status deployment/booking-engine-worker -n booking-engine --timeout=5m
unset DB_PASSWORD
```

Do not restart the PostgreSQL StatefulSet just to rotate this Secret. On a database that has already initialized, restarting the container with a different Secret value will not update PostgreSQL's stored password.

### Best Practices for Secrets

- ✅ Use strong passwords (min 16 characters, mixed case, numbers, symbols)
- ✅ Rotate secrets regularly
- ✅ Use external secret management (HashiCorp Vault, Azure Key Vault, etc.)
- ✅ Enable encryption at rest for etcd
- ✅ Restrict RBAC access to secrets
- ✅ Audit secret access

Generate a unique password for each database rather than copying an example value.

## Resource Configuration

### CPU & Memory

**Current Settings**:
```yaml
requests:
  memory: "512Mi"
  cpu: "250m"
limits:
  memory: "1Gi"
  cpu: "500m"
```

**What It Means**:
- Requested CPU: 250 millicores (1/4 of a CPU core)
- Limited CPU: 500 millicores (1/2 of a CPU core)
- Requested Memory: 512 MiB
- Limited Memory: 1 GiB (1024 MiB)

### Recommended Configurations by Environment

#### Development (Current)
```yaml
requests:
  cpu: "250m"
  memory: "512Mi"
limits:
  cpu: "500m"
  memory: "1Gi"
```

#### Staging
```yaml
requests:
  cpu: "500m"
  memory: "1Gi"
limits:
  cpu: "1000m"
  memory: "2Gi"
```

#### Production
```yaml
requests:
  cpu: "1000m"      # 1 full CPU core
  memory: "2Gi"
limits:
  cpu: "2000m"      # 2 CPU cores
  memory: "4Gi"
```

### Updating Resources

```bash
# Edit deployment
kubectl edit deployment/booking-engine -n booking-engine

# Or patch directly
kubectl patch deployment booking-engine -n booking-engine --type='json' -p='[
  {"op": "replace", "path": "/spec/template/spec/containers/0/resources/requests/cpu", "value":"500m"},
  {"op": "replace", "path": "/spec/template/spec/containers/0/resources/requests/memory", "value":"1Gi"},
  {"op": "replace", "path": "/spec/template/spec/containers/0/resources/limits/cpu", "value":"1000m"},
  {"op": "replace", "path": "/spec/template/spec/containers/0/resources/limits/memory", "value":"2Gi"}
]'

# Monitor rollout
kubectl rollout status deployment/booking-engine -n booking-engine
```

## Autoscaling Configuration

### HPA Settings

**Current Configuration**:
```yaml
minReplicas: 2
maxReplicas: 5
metrics:
- type: Resource
  resource:
    name: cpu
    target:
      type: Utilization
      averageUtilization: 70
- type: Resource
  resource:
    name: memory
    target:
      type: Utilization
      averageUtilization: 80
```

**Scale-Up Behavior**: Aggressive (immediate if threshold exceeded)
**Scale-Down Behavior**: Conservative (5 minute stabilization)

### Adjusting HPA

```bash
# View current HPA
kubectl get hpa -n booking-engine
kubectl describe hpa booking-engine-hpa -n booking-engine

# Change min/max replicas
kubectl patch hpa booking-engine-hpa -n booking-engine \
  --type merge \
  -p '{"spec":{"minReplicas":3,"maxReplicas":10}}'

# Monitor HPA in real-time
kubectl get hpa -n booking-engine -w
```

## Health Checks Configuration

### Liveness Probe
```yaml
httpGet:
  path: /health
  port: 8080
initialDelaySeconds: 30    # Wait 30s before first check
periodSeconds: 10           # Check every 10s
timeoutSeconds: 5           # Timeout if no response in 5s
failureThreshold: 3         # Restart after 3 failures (30s)
```

**When it fires**: Pod is restarted
**Purpose**: Restart hung processes

### Readiness Probe
```yaml
httpGet:
  path: /health
  port: 8080
initialDelaySeconds: 10     # Wait 10s before first check
periodSeconds: 5            # Check every 5s
timeoutSeconds: 3           # Timeout if no response in 3s
failureThreshold: 2         # Remove from load balancer after 2 failures (10s)
```

**When it fires**: Pod is removed from service load balancer
**Purpose**: Wait for pod to be ready, remove temporarily if unhealthy

### Implementing /health Endpoint

If not implemented, add to your ASP.NET application:

```csharp
// Program.cs or Startup.cs
app.MapGet("/health", () => Results.Ok(new { status = "healthy" }))
    .WithName("Health")
    .WithOpenApi()
    .ExcludeFromDescription();

// Or with more details
app.MapGet("/health/live", async (AppDbContext db) => 
{
    var dbHealthy = await db.Database.CanConnectAsync();
    return dbHealthy 
        ? Results.Ok(new { status = "healthy", database = "connected" })
        : Results.ServiceUnavailable(new { status = "unhealthy", database = "disconnected" });
})
.WithName("HealthLive")
.WithOpenApi();
```

## Network Configuration

### Service
- **Type**: ClusterIP (internal only)
- **Port**: 80 (external)
- **Target Port**: 8080 (pod)

### Ingress
- **Host**: booking-engine.local
- **TLS**: Configured but needs certificate (staging by default)
- **Paths**: booking traffic uses `/`; `/admin` and `/internal` route to a selector-less Service with no endpoints

### Local Testing

Add to `/etc/hosts`:
```
127.0.0.1 booking-engine.local
```

Then access: `http://booking-engine.local`

## Logging Configuration

### Application Logs
```bash
# View logs
kubectl logs -n booking-engine deployment/booking-engine

# Follow logs in real-time
kubectl logs -n booking-engine deployment/booking-engine -f

# View logs from specific pod
kubectl logs -n booking-engine booking-engine-<hash>

# View logs from previous pod (if crashed)
kubectl logs -n booking-engine <pod-name> --previous

# View logs with timestamps
kubectl logs -n booking-engine deployment/booking-engine --timestamps=true

# View only errors
kubectl logs -n booking-engine deployment/booking-engine | grep ERROR
```

### Log Level Configuration

**Current**: Information level (from ConfigMap)

To change:
```bash
kubectl set env deployment/booking-engine \
  ASPNETCORE_LOGGING__LOGLEVEL__DEFAULT=Debug \
  -n booking-engine
```

**Available Levels**:
- `Critical` - Only critical errors
- `Error` - Errors and above
- `Warning` - Warnings and above (default)
- `Information` - General information (current)
- `Debug` - Detailed debug information
- `Trace` - Most detailed

## Persistence Configuration

### Current Setup
- **Manifest storage**: 5Gi `ReadWriteOnce` PVC from the StatefulSet's `volumeClaimTemplates`
- **PVC**: `postgres-data-postgres-0` (uses the cluster's default StorageClass)
- **Lifespan**: Retained when the StatefulSet or workloads are removed; deleting the PVC or namespace deletes the claim

The local `docker-desktop` StatefulSet was recreated on 2026-11-30 and now uses the PVC. A cluster that still runs the old `emptyDir` StatefulSet needs the one-time recreation documented below; changing the manifest alone does not migrate it.

The local `standard` StorageClass uses the `local-path` provisioner with reclaim policy `Delete`. Configure backups and an appropriate StorageClass/retention policy for real clusters.

### One-Time StatefulSet Recreation

The `volumeClaimTemplates` field is immutable on an existing StatefulSet. The first rollout from the old `emptyDir` manifest requires deleting the old `postgres` StatefulSet before running `deploy.sh`; this removes the old pod and its `emptyDir` data. The deployment script detects this and stops before building images. The new StatefulSet creates `postgres-data-postgres-0` automatically.

```bash
kubectl delete statefulset postgres -n booking-engine
./deploy.sh prod-YYYYMMDD-N
kubectl get pvc postgres-data-postgres-0 -n booking-engine
```

## Environment-Specific Configurations

### Development (Current)
- Replicas: 2
- Resource requests: 250m CPU, 512Mi memory
- Logging: Information level
- Database: Local PostgreSQL in cluster
- TLS: Staging certificates
- Secrets: Default values

### Staging
- Replicas: 3 (min), 8 (max)
- Resource requests: 500m CPU, 1Gi memory
- Logging: Information level
- Database: External PostgreSQL instance
- TLS: Staging certificates
- Secrets: Updated credentials

### Production
- Replicas: 3 (min), 10 (max)
- Resource requests: 1000m CPU, 2Gi memory
- Logging: Warning level
- Database: External managed PostgreSQL (RDS, Azure Database, etc.)
- TLS: Production certificates (Let's Encrypt or CA signed)
- Secrets: Vault integration, encrypted at rest
- Monitoring: Prometheus, Grafana
- Backups: Automated daily

## Troubleshooting Configuration Issues

### Pod Not Starting

1. Check resource availability:
```bash
kubectl describe node
```

2. Check resource requests don't exceed limits:
```bash
kubectl top nodes
kubectl top pods -n booking-engine
```

3. Check image exists:
```bash
kubectl describe pod <pod-name> -n booking-engine
```

### Health Check Failing

1. Test endpoint directly:
```bash
kubectl exec -it -n booking-engine <pod-name> -- curl http://localhost:8080/health
```

2. Check pod logs:
```bash
kubectl logs -n booking-engine <pod-name>
```

3. If endpoint not found, implement `/health` endpoint

### Database Connection Failing

1. Test PostgreSQL connectivity:
```bash
kubectl exec -it -n booking-engine <pod-name> -- \
  psql -h postgres-service -U booking_user -d booking_engine -c "SELECT 1;"
```

2. Verify the Secret exists and list key names only (avoid exposing values):
```bash
kubectl get secret booking-engine-db-secret -n booking-engine \
  -o go-template='{{range $k, $v := .data}}{{$k}}{{"\n"}}{{end}}'
```

3. Check PostgreSQL logs:
```bash
kubectl logs -n booking-engine postgres-0
```

## Configuration Files Location

```
.

├── k8s-deployment.yaml          # Main configuration
├── k8s-ingress-hpa.yaml         # Ingress and autoscaling
├── Dockerfile                   # Container image
├── KUBERNETES_DEPLOYMENT.md     # Deployment guide
├── DEPLOYMENT_CHECKLIST.md      # Verification checklist
└── DEPLOYMENT_SUMMARY.md        # Quick reference
```

## Configuration Best Practices

✅ Use ConfigMaps for non-sensitive configuration
✅ Use Secrets for sensitive data (passwords, tokens)
✅ Set resource requests and limits
✅ Implement health checks (/health endpoint)
✅ Use meaningful environment variable names
✅ Document all configuration options
✅ Version control Kubernetes manifests (except secrets)
✅ Use Kustomize or Helm for environment-specific configurations
✅ Regularly review and update configurations
✅ Monitor resource usage and adjust limits accordingly

---

For complete deployment guide, see `KUBERNETES_DEPLOYMENT.md`

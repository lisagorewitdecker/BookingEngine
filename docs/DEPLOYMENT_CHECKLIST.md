# BookingEngine Kubernetes Deployment Checklist

## Pre-Deployment Checklist

- [ ] Kubernetes cluster is up and running
  ```bash
  kubectl cluster-info
  ```

- [ ] kubectl is configured and authenticated
  ```bash
  kubectl auth can-i create deployments --all-namespaces
  ```

- [ ] Docker is installed and running
  ```bash
  docker --version
  docker ps
  ```

- [ ] Cluster has sufficient CPU and memory for the API, worker, Redis, and PostgreSQL workloads; multiple nodes are recommended for availability, but a single-node local `docker-desktop` cluster is supported
  ```bash
  kubectl get nodes
  kubectl describe nodes | grep -E "Name:|cpu|memory"
  ```

- [ ] Docker registry is accessible (or Docker Desktop for local testing)
  ```bash
  docker info | grep Registry
  ```

## Deployment Steps

### Step 1: Prepare Required Secrets
- [ ] Provision the namespace, required `booking-engine-secrets` keys, and the optional 32+ byte admin key if first-use provisioning is needed:
  ```bash
  kubectl create namespace booking-engine --dry-run=client -o yaml | kubectl apply -f -
  kubectl create secret generic booking-engine-secrets --namespace=booking-engine \
    --from-literal=internal-broadcast-api-key='<strong-random-key>' \
    --from-literal=jwt-signing-key='<at-least-32-random-bytes>' \
    --from-literal=jwt-issuer='<your-issuer>' \
    --from-literal=jwt-audience='<your-audience>' \
    --from-literal=admin-api-key='<optional-32+-byte-random-key>' \
    --dry-run=client -o yaml | kubectl apply -f -
  ```
- [ ] Use a cluster secret manager for shared/real clusters; do not commit actual values.
- [ ] Confirm required keys and, if using `/admin`, `admin-api-key` are present (lists key names only, not values):
  ```bash
  kubectl get secret booking-engine-secrets -n booking-engine \
    -o go-template='{{range $k, $v := .data}}{{$k}}{{"\n"}}{{end}}'
  ```
- [ ] Provision the PostgreSQL Secret before deployment; the manifest no longer defines it:
  ```bash
  DB_PASSWORD="$(openssl rand -hex 24)"
  kubectl create secret generic booking-engine-db-secret --namespace=booking-engine \
    --from-literal=postgres-user=booking_user \
    --from-literal=postgres-password="${DB_PASSWORD}" \
    --from-literal=postgres-db=booking_engine \
    --from-literal=connection-string="Server=postgres-service;Port=5432;Database=booking_engine;User Id=booking_user;Password=${DB_PASSWORD};" \
    --dry-run=client -o yaml | kubectl apply -f -
  unset DB_PASSWORD
  ```
- [ ] Never reuse the previous sample password `booking_password`; it remains in git history. Use an approved secret manager on a real cluster.
- [ ] Confirm the database Secret has all four keys (`deploy.sh` checks these before image builds):
  ```bash
  kubectl get secret booking-engine-db-secret -n booking-engine \
    -o go-template='{{range $k, $v := .data}}{{$k}}{{"\n"}}{{end}}'
  ```

### Step 2: Build and Deploy Both Images
- [ ] Choose a new versioned tag for each rollout (example: `prod-20261130-1`). The tag is required; `./deploy.sh` without one exits with a usage message.
- [ ] Confirm the target registry is reachable; the default is `localhost:5000` for local `docker-desktop`.
- [ ] Run from the project root: `./deploy.sh prod-20261130-1`
- [ ] If this cluster still has the old `emptyDir` PostgreSQL StatefulSet, stop at the script's preflight message. The StatefulSet storage template is immutable; deleting it once removes the old pod and its `emptyDir` data. Then rerun the deploy to create the PVC-backed StatefulSet.
- [ ] For a remote registry, run: `DOCKER_REGISTRY=myregistry.example ./deploy.sh prod-20261130-1`
- [ ] Confirm the script builds and pushes `booking-engine-api` and `booking-engine-worker`, renders both manifest image references to the selected registry/tag before applying, and waits for rollouts.
- [ ] Confirm `.dockerignore` excludes `bin/`, `obj/`, local secrets/runtime files, docs, tests, and scripts from the Docker build context.
- [ ] Review `k8s-ingress-hpa.yaml` for the target cluster's hostname, ingress controller, and HPA support; `deploy.sh` applies this file after the core manifest.
- [ ] Confirm `booking-engine-blocked` has no endpoints and that the Ingress routes `/admin` and `/internal` to it.
  ```bash
  kubectl get service,endpoints booking-engine-blocked -n booking-engine
  kubectl describe ingress booking-engine-ingress -n booking-engine
  ```

### Step 3: Verify Deployment
- [ ] Check rollout status for the API and the worker:
  ```bash
  kubectl rollout status statefulset/postgres -n booking-engine --timeout=5m
  kubectl rollout status deployment/booking-engine -n booking-engine --timeout=5m
  kubectl rollout status deployment/booking-engine-worker -n booking-engine --timeout=5m
  ```

- [ ] Confirm both Deployments run the tag you passed to `deploy.sh`:
  ```bash
  kubectl get deployment booking-engine booking-engine-worker -n booking-engine \
    -o custom-columns=NAME:.metadata.name,IMAGE:.spec.template.spec.containers[0].image
  ```

- [ ] Confirm both Secrets exist:
  ```bash
  kubectl get secret booking-engine-secrets booking-engine-db-secret -n booking-engine
  ```

- [ ] Verify pods are running:
  ```bash
  kubectl get pods -n booking-engine
  ```
- [ ] Verify the PostgreSQL claim is bound and persistent:
  ```bash
  kubectl get pvc postgres-data-postgres-0 -n booking-engine
  ```

- [ ] Check all resources:
  ```bash
  kubectl get all -n booking-engine
  ```

### Step 4: Test Application
- [ ] Port-forward to service:
  ```bash
  kubectl port-forward -n booking-engine svc/booking-engine-service 8080:80
  ```

- [ ] Test health endpoint:
  ```bash
  curl http://localhost:8080/health
  ```

- [ ] Test API endpoints:
  ```bash
  curl -H "X-Tenant-Id: <tenant-guid>" \
    "http://localhost:8080/api/availability/slots?resourceId=<resource-guid>&date=2026-11-30"
  ```

- [ ] For first use, run `./scripts/bootstrap-tenant.sh` (or pass `--tenant-id <guid>` for an existing tenant). It reads `admin-api-key` from the Secret, provisions a tenant/resource/weekly schedule/member, and prints a short-lived token; the admin API is not routed through the public Ingress.
- [ ] Use the returned token only for the SignalR hub; booking and slot requests remain tenant-header scoped with `X-Tenant-Id`.

### Step 5: Verify Database
- [ ] Connect to PostgreSQL:
  ```bash
  kubectl port-forward -n booking-engine postgres-0 5432:5432
  psql -h localhost -U booking_user -d booking_engine
  ```

- [ ] Check if migrations ran:
  ```sql
  \dt  -- List tables
  SELECT * FROM __EFMigrationsHistory;  -- Check migrations
  ```

## Post-Deployment Verification

### Logs
- [ ] Check application logs:
  ```bash
  kubectl logs -n booking-engine deployment/booking-engine -f
  ```

- [ ] Check database logs:
  ```bash
  kubectl logs -n booking-engine postgres-0
  ```

### Health Checks
- [ ] Liveness probe passing:
  ```bash
  kubectl get pods -n booking-engine -o jsonpath='{.items[*].status.containerStatuses[*].livenessProbe}' | jq .
  ```

- [ ] Readiness probe passing:
  ```bash
  kubectl get pods -n booking-engine -o jsonpath='{.items[*].status.containerStatuses[*].readinessProbe}' | jq .
  ```

### Performance
- [ ] Check resource usage:
  ```bash
  kubectl top pods -n booking-engine
  ```

- [ ] Monitor HPA status:
  ```bash
  kubectl get hpa -n booking-engine -w
  ```

## Common Issues & Solutions

### Pod in CrashLoopBackOff
```bash
# Check previous logs
kubectl logs -n booking-engine <pod-name> --previous

# Common causes:
# - Application failed to start
# - Database connection failed
# - Missing environment variables
```

### Liveness/Readiness Probe Failing
```bash
# Check if health endpoint exists
kubectl exec -it -n booking-engine <pod-name> -- curl http://localhost:8080/health

# If endpoint not found, implement /health or update probes
```

### Database Connection Error
```bash
# Test connectivity
kubectl exec -it -n booking-engine <app-pod-name> -- \
  psql -h postgres-service -U booking_user -d booking_engine -c "SELECT 1;"

# If fails, check postgres pod is running and database initialized
```

### Image Pull Failed
```bash
# Verify image is pushed to registry
docker images | grep booking-engine

# Check Docker registry is running
docker ps | grep registry

# Verify image reference in k8s-deployment.yaml matches registry
```

### Insufficient Resources
```bash
# Check cluster capacity
kubectl describe nodes

# If not enough resources:
# 1. Add more nodes to cluster
# 2. Reduce resource requests in k8s-deployment.yaml
# 3. Scale down other deployments
```

## Maintenance Tasks

### Updating Application
```bash
# Build, push, and roll out API and worker together with a fresh versioned tag
./deploy.sh prod-20261130-2
```

### Rolling Back
```bash
# See rollout history
kubectl rollout history deployment/booking-engine -n booking-engine

# Rollback to previous version
kubectl rollout undo deployment/booking-engine -n booking-engine

# Rollback to specific revision
kubectl rollout undo deployment/booking-engine -n booking-engine --to-revision=2
```

### Scaling
```bash
# Manual scale
kubectl scale deployment/booking-engine -n booking-engine --replicas=4

# Check HPA is not overriding manual scale
kubectl get hpa -n booking-engine
```

### Database Backup
```bash
# Backup PostgreSQL
kubectl exec -n booking-engine postgres-0 -- \
  pg_dump -U booking_user booking_engine > backup.sql

# Restore from backup
kubectl exec -i -n booking-engine postgres-0 -- \
  psql -U booking_user booking_engine < backup.sql
```

## Cleanup

### Remove Workloads and Keep the Namespace and Secrets
```bash
./undeploy.sh
```
This keeps the `booking-engine` namespace, both externally provisioned Secrets, and the `postgres-data-postgres-0` PVC. PostgreSQL data remains when the workload and StatefulSet are removed.

- [ ] Confirm the namespace and both Secrets survived the teardown:
  ```bash
  kubectl get namespace booking-engine
  kubectl get secret booking-engine-secrets booking-engine-db-secret -n booking-engine
  ```
- [ ] Use `./undeploy.sh --purge-secrets` or `./undeploy.sh --purge-namespace` only when intended. After `--purge-secrets`, the PVC remains, so provision the DB Secret with the database's current password or rotate the PostgreSQL role first. `--purge-namespace` also deletes the PVC and its data.
- [ ] To intentionally reset only PostgreSQL, delete `postgres-data-postgres-0` with `kubectl delete pvc postgres-data-postgres-0 -n booking-engine`.

### Delete Entire Namespace (Including Shared Secrets)
```bash
kubectl delete namespace booking-engine
```

### Remove Docker Image
```bash
TAG=prod-20261130-1
docker rmi "localhost:5000/booking-engine-api:$TAG" "localhost:5000/booking-engine-worker:$TAG"
```

## Success Criteria

✅ Deployment successful when:
- [ ] All pods are in `Running` state
- [ ] Ready count matches replica count (e.g., 2/2)
- [ ] Health checks are passing
- [ ] Application logs show no errors
- [ ] API endpoints are responding
- [ ] Database connectivity is working
- [ ] HPA is monitoring metrics

## Support Resources

- **Kubernetes Documentation**: https://kubernetes.io/docs/
- **.NET on Kubernetes**: https://learn.microsoft.com/en-us/dotnet/architecture/cloud-native/
- **Docker Documentation**: https://docs.docker.com/
- **PostgreSQL on Kubernetes**: https://www.postgresql.org/docs/

## Deployment Date & Time

- **Runtime environment**: `Production` (`ASPNETCORE_ENVIRONMENT` and `DOTNET_ENVIRONMENT`)
- **Local iteration**: `docker-desktop` with the default `localhost:5000` registry
- **Real-cluster prerequisites**: Integrate database credentials with an approved secret manager, configure PVC backups/retention, registry/ingress/TLS/metrics, and define tenant/resource provisioning.
- **Application**: BookingEngine (.NET 11)
- **Database**: PostgreSQL 16

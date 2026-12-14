#!/usr/bin/env bash
set -euo pipefail

NAMESPACE="${BOOKING_ENGINE_NAMESPACE:-booking-engine}"
TIMESTAMP="$(date -u +%Y%m%d%H%M%S)"
BACKUP_JOB="postgres-backup-restore-check-${TIMESTAMP}"
RESTORE_POD="postgres-restore-check-${TIMESTAMP}"
RESTORE_DATABASE="bookingdb_restore_check_${TIMESTAMP}"
POD_CREATED=false
POD_READY=false
SCRATCH_DATABASE_CREATED=false

cleanup() {
    local exit_code=$?
    trap - EXIT

    if [[ "$SCRATCH_DATABASE_CREATED" == true && "$POD_READY" == true ]]; then
        kubectl exec "$RESTORE_POD" --namespace "$NAMESPACE" -- sh -c \
            'dropdb --if-exists --maintenance-db="$POSTGRES_DB" "$1"' sh "$RESTORE_DATABASE" \
            >/dev/null 2>&1 || true
    fi

    if [[ "$POD_CREATED" == true ]]; then
        kubectl delete pod "$RESTORE_POD" --namespace "$NAMESPACE" --ignore-not-found --wait=true >/dev/null || true
    fi

    exit "$exit_code"
}
trap cleanup EXIT

echo "Creating an on-demand backup Job in namespace ${NAMESPACE}..."
kubectl create job --from=cronjob/postgres-backup "$BACKUP_JOB" --namespace "$NAMESPACE"
if ! kubectl wait --for=condition=complete "job/${BACKUP_JOB}" --namespace "$NAMESPACE" --timeout=20m; then
    kubectl logs "job/${BACKUP_JOB}" --namespace "$NAMESPACE" --all-containers=true || true
    echo "Backup Job ${BACKUP_JOB} did not complete successfully." >&2
    exit 1
fi

echo "Starting a temporary restore-check pod..."
kubectl apply --namespace "$NAMESPACE" -f - <<EOF
apiVersion: v1
kind: Pod
metadata:
  name: ${RESTORE_POD}
  namespace: ${NAMESPACE}
spec:
  automountServiceAccountToken: false
  restartPolicy: Never
  securityContext:
    runAsNonRoot: true
    runAsUser: 70
    fsGroup: 70
  containers:
  - name: restore-check
    image: postgres:16-alpine
    imagePullPolicy: IfNotPresent
    command:
    - sh
    - -c
    - sleep 3600
    env:
    - name: PGHOST
      value: postgres-service
    - name: PGPORT
      value: "5432"
    - name: PGUSER
      valueFrom:
        secretKeyRef:
          name: booking-engine-db-secret
          key: postgres-user
    - name: PGPASSWORD
      valueFrom:
        secretKeyRef:
          name: booking-engine-db-secret
          key: postgres-password
    - name: POSTGRES_DB
      valueFrom:
        secretKeyRef:
          name: booking-engine-db-secret
          key: postgres-db
    volumeMounts:
    - name: backups
      mountPath: /backups
      readOnly: true
    - name: tmp
      mountPath: /tmp
    securityContext:
      allowPrivilegeEscalation: false
      readOnlyRootFilesystem: true
      capabilities:
        drop:
        - ALL
  volumes:
  - name: backups
    persistentVolumeClaim:
      claimName: postgres-backups
  - name: tmp
    emptyDir: {}
EOF
POD_CREATED=true

kubectl wait --for=condition=Ready "pod/${RESTORE_POD}" --namespace "$NAMESPACE" --timeout=120s
POD_READY=true

DUMP_PATH="$(kubectl exec "$RESTORE_POD" --namespace "$NAMESPACE" -- \
    sh -c 'ls -1t /backups/bookingdb-*.dump 2>/dev/null | head -n 1')"
if [[ -z "$DUMP_PATH" ]]; then
    echo "No completed bookingdb dump was found on the postgres-backups volume." >&2
    exit 1
fi

echo "Restoring ${DUMP_PATH} into ${RESTORE_DATABASE}..."
kubectl exec "$RESTORE_POD" --namespace "$NAMESPACE" -- sh -c \
    'createdb --maintenance-db="$POSTGRES_DB" "$1"' sh "$RESTORE_DATABASE"
SCRATCH_DATABASE_CREATED=true
kubectl exec "$RESTORE_POD" --namespace "$NAMESPACE" -- sh -c \
    'pg_restore --no-owner --no-acl --exit-on-error --dbname="$1" "$2"' \
    sh "$RESTORE_DATABASE" "$DUMP_PATH"

kubectl exec "$RESTORE_POD" --namespace "$NAMESPACE" -- sh -c '
set -eu

restore_database="$1"

table_list() {
    psql -X -v ON_ERROR_STOP=1 -At --dbname="$1" \
        -c "SELECT format('\''%I.%I'\'', schemaname, tablename) FROM pg_tables WHERE schemaname NOT IN ('\''pg_catalog'\'', '\''information_schema'\'') ORDER BY 1"
}

migration_list() {
    psql -X -v ON_ERROR_STOP=1 -At --dbname="$1" \
        -c "SELECT \"MigrationId\" || chr(9) || \"ProductVersion\" FROM \"__EFMigrationsHistory\" ORDER BY \"MigrationId\""
}

row_counts() {
    database="$1"
    table_list "$database" | while IFS= read -r table; do
        count=$(psql -X -v ON_ERROR_STOP=1 -At --dbname="$database" -c "SELECT count(*) FROM $table")
        printf "%s\t%s\n" "$table" "$count"
    done
}

compare_values() {
    label="$1"
    live_values="$2"
    restored_values="$3"
    if [ "$live_values" != "$restored_values" ]; then
        printf "Mismatch in %s.\nLive:\n%s\nRestored:\n%s\n" "$label" "$live_values" "$restored_values" >&2
        return 1
    fi
}

live_tables=$(table_list "$POSTGRES_DB")
restored_tables=$(table_list "$restore_database")
compare_values "table list" "$live_tables" "$restored_tables"

live_migrations=$(migration_list "$POSTGRES_DB")
restored_migrations=$(migration_list "$restore_database")
compare_values "migration history" "$live_migrations" "$restored_migrations"

live_counts=$(row_counts "$POSTGRES_DB")
restored_counts=$(row_counts "$restore_database")
compare_values "row counts" "$live_counts" "$restored_counts"
' sh "$RESTORE_DATABASE"

kubectl exec "$RESTORE_POD" --namespace "$NAMESPACE" -- sh -c \
    'dropdb --if-exists --maintenance-db="$POSTGRES_DB" "$1"' sh "$RESTORE_DATABASE"
SCRATCH_DATABASE_CREATED=false

echo "Restore check passed: table list, migration history, and row counts match the live database."
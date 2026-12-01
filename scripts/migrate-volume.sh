#!/usr/bin/env bash
# Copy a Docker Compose volume (or host directory) into a k3s PersistentVolume.
# Run ON THE SERVER, as root, with the source container stopped and the target
# workload scaled to 0 (see README "Migrating a Compose stack").
#
#   sudo bash scripts/migrate-volume.sh <docker-volume|/host/path> <namespace> <pvc>
#
# Examples:
#   sudo bash scripts/migrate-volume.sh data_postgres-db-volume data data-postgres-0
#   sudo bash scripts/migrate-volume.sh n8n_n8n-data n8n n8n-data
#   sudo bash scripts/migrate-volume.sh /var/lib/selfhost/minio/data data minio-data
set -euo pipefail
export KUBECONFIG="${KUBECONFIG:-/etc/rancher/k3s/k3s.yaml}"

src="${1:?source docker volume or path}"
ns="${2:?namespace}"
pvc="${3:?pvc name}"

[[ $EUID -eq 0 ]] || { echo "Run as root (sudo)."; exit 1; }
command -v rsync >/dev/null || apt-get install -y rsync >/dev/null

if [[ "${src}" == /* ]]; then
  from="${src}"
else
  from="$(docker volume inspect -f '{{ .Mountpoint }}' "${src}")"
fi
[[ -d "${from}" ]] || { echo "Source ${from} not found."; exit 1; }

pv="$(kubectl -n "${ns}" get pvc "${pvc}" -o jsonpath='{.spec.volumeName}')"
[[ -n "${pv}" ]] || { echo "PVC ${ns}/${pvc} is not bound yet. Let the app start once so the volume exists."; exit 1; }
to="$(kubectl get pv "${pv}" -o jsonpath='{.spec.hostPath.path}{.spec.local.path}')"
[[ -d "${to}" ]] || { echo "Volume path ${to} not found on this node."; exit 1; }

# Refuse while a running pod still mounts the claim.
users="$(kubectl -n "${ns}" get pods -o json | jq -r --arg c "${pvc}" \
  '.items[] | select(.status.phase=="Running") | select(any(.spec.volumes[]?; .persistentVolumeClaim.claimName==$c)) | .metadata.name')"
if [[ -n "${users}" ]]; then
  echo "Pods still using ${pvc}: ${users}"
  echo "First: flux suspend kustomization <app>; kubectl -n ${ns} scale deploy,sts --all --replicas=0"
  exit 1
fi

echo "Copy ${from}/ -> ${to}/ (existing files in the target are replaced)"
read -r -p "Type yes to continue: " ok
[[ "${ok}" == "yes" ]] || exit 1
rsync -aHAX --delete --numeric-ids "${from}/" "${to}/"
echo "Done. Resume: flux resume kustomization <app>"

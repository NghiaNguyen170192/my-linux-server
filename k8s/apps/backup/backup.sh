#!/bin/bash
# Nightly backup into RustFS (bucket "backups"):
#   daily/<date>/postgres.sql.gz      pg_dumpall of the shared Postgres (data ns)
#   daily/<date>/ghost-mysql.sql.gz   mysqldump of Ghost's MySQL, while Ghost runs
#   daily/<date>/volumes/<ns>_<pvc>.tar.gz   every other app volume
# Sundays also copy to weekly/<date>/. Keeps KEEP_DAILY dailies, KEEP_WEEKLY weeklies.
# (No curly-brace variables here: Flux substitutes those in manifests.)
set -euo pipefail
export AWS_ACCESS_KEY_ID=$RUSTFS_ACCESS_KEY AWS_SECRET_ACCESS_KEY=$RUSTFS_SECRET_KEY
export AWS_DEFAULT_REGION=us-east-1 AWS_EC2_METADATA_DISABLED=true
s3() { aws --endpoint-url "$S3_ENDPOINT" "$@"; }
day=$(date +%F)
dest="s3://$BUCKET/daily/$day"
work=/work

s3 s3api head-bucket --bucket "$BUCKET" 2>/dev/null || s3 s3 mb "s3://$BUCKET"

echo "postgres"
kubectl -n data exec postgres-0 -c postgres -- sh -c 'pg_dumpall -U "$POSTGRES_USER"' | gzip > $work/postgres.sql.gz
dumps="postgres.sql.gz"
# Ghost is retired (scaled to 0). Dump its MySQL only while it runs; otherwise
# its data volume is archived with the other volumes below (MySQL is stopped,
# so the files are consistent), and older dumps can rotate out safely.
skip_ghost_volume=no
if kubectl -n ghost get pod ghost-db-0 >/dev/null 2>&1; then
  echo "ghost mysql"
  kubectl -n ghost exec ghost-db-0 -- sh -c 'mysqldump -uroot -p"$MYSQL_ROOT_PASSWORD" --all-databases --single-transaction --routines --events 2>/dev/null' | gzip > $work/ghost-mysql.sql.gz
  dumps="$dumps ghost-mysql.sql.gz"
  skip_ghost_volume=yes
fi
for f in $dumps; do
  [ "$(stat -c %s $work/$f)" -gt 1024 ] || { echo "$f is suspiciously small"; exit 1; }
  s3 s3 cp --only-show-errors $work/$f "$dest/$f"
  rm -f $work/$f
done

# Volumes, straight from the local-path directories (pvc-<uid>_<ns>_<pvc>).
# Database files are covered by the dumps; RustFS itself and Prometheus
# (rebuildable metrics) are skipped.
for dir in /volumes/pvc-*; do
  name=$(basename "$dir"); name=$(echo "$name" | cut -d_ -f2-)
  case "$name" in
    data_data-postgres-0|monitoring_data-prometheus-0|storage_*) continue ;;
    ghost_data-ghost-db-0) [ "$skip_ghost_volume" = yes ] && continue ;;
  esac
  echo "volume $name"
  tar -C "$dir" -czf $work/v.tar.gz .
  s3 s3 cp --only-show-errors $work/v.tar.gz "$dest/volumes/$name.tar.gz"
  rm -f $work/v.tar.gz
done

if [ "$(date +%u)" = 7 ]; then
  echo "weekly copy"
  s3 s3 cp --only-show-errors --recursive "$dest/" "s3://$BUCKET/weekly/$day/"
fi

prune() {  # prune <prefix> <keep>; `aws s3 ls` exits 1 while the prefix is empty
  list=$(s3 s3 ls "s3://$BUCKET/$1/" 2>/dev/null | awk '$1=="PRE"{print $2}' | sort) || true
  echo "$list" | awk -v keep="$2" 'NF{a[NR]=$0} END{for(i=1;i<=NR-keep;i++) print a[i]}' | while read -r p; do
    echo "prune $1/$p"; s3 s3 rm --only-show-errors --recursive "s3://$BUCKET/$1/$p"
  done
}
prune daily "$KEEP_DAILY"
prune weekly "$KEEP_WEEKLY"
echo "backup $day done"
s3 s3 ls --recursive --human-readable --summarize "$dest/" | tail -2

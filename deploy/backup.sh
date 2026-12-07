#!/bin/sh
# Run from deploy/. Secrets come from the protected service environment.
set -eu
: "${RESTIC_REPOSITORY:?Independent encrypted restic repository is required}"
: "${RESTIC_PASSWORD_FILE:?A protected restic password file is required}"
: "${RR_STORAGE_PATH:?Absolute server storage directory is required}"
: "${RR_BACKUP_STAGE:?Private staging directory is required}"
case "$RR_STORAGE_PATH:$RR_BACKUP_STAGE" in /*:/*) ;; *) echo 'Absolute storage and staging paths required.' >&2; exit 1;; esac
umask 077
test "$RR_BACKUP_STAGE" != / && test "$RR_STORAGE_PATH" != /
test ! -L "$RR_BACKUP_STAGE"
mkdir -p -m 700 "$RR_BACKUP_STAGE"
if [ "$(stat -c %a "$RR_BACKUP_STAGE")" != 700 ]; then
  echo 'Backup staging must be a dedicated directory with mode 0700.' >&2
  exit 1
fi
exec 9>"$RR_BACKUP_STAGE/backup.lock"
flock -n 9 || { echo 'Another backup is running.' >&2; exit 1; }
stamp=$(date -u +%Y-%m-%dT%H-%M-%SZ)
dump="$RR_BACKUP_STAGE/archive-$stamp.dump"
host=${RR_BACKUP_HOST:-riyadh-archive}
test ! -e "$dump"
docker compose exec -T postgres pg_dump -U archive -d archive -Fc > "$dump.partial"
test -s "$dump.partial"
mv "$dump.partial" "$dump"
# Capture database before the immutable committed file contents.
restic backup "$dump" "$RR_STORAGE_PATH" --tag riyadh-archive --host "$host"
restic check
# Ignore timestamped paths when grouping; leave unrelated snapshots alone.
restic forget --tag riyadh-archive --host "$host" --group-by host,tags --keep-within 30d --prune
printf '{"completedUtc":"%s","retentionDays":30}\n' "$(date -u +%Y-%m-%dT%H:%M:%SZ)" > "$RR_BACKUP_STAGE/last-success.json.partial"
mv "$RR_BACKUP_STAGE/last-success.json.partial" "$RR_BACKUP_STAGE/last-success.json"
rm -f -- "$dump"
printf 'Backup and 30-day retention completed: %s\n' "$stamp"

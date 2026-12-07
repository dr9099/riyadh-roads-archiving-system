#!/bin/sh
# Only a disposable database and separately restored, read-only files.
set -eu
: "${RR_RESTORE_DUMP:?Restored pg_dump archive is required}"
: "${RR_RESTORE_FILES:?Absolute restored files directory is required}"
: "${RR_STORAGE_PATH:?Production storage root is required for the safety check}"
test -s "$RR_RESTORE_DUMP"
verify_service=api
compose() { docker compose "$@"; }
if [ -s .rolling/active ]; then
  verify_service=$(cat .rolling/active)
  case "$verify_service" in api|api_next) ;; *) echo 'Invalid active deployment slot.' >&2; exit 1;; esac
  compose() (
    unset RR_IMAGE_BLUE RR_IMAGE_GREEN
    docker compose --env-file .env --env-file .rolling/images.env -f compose.yaml -f compose.rolling.yaml "$@"
  )
fi
restored=$(realpath "$RR_RESTORE_FILES")
live=$(realpath "$RR_STORAGE_PATH")
case "$restored/" in "$live/"*) echo 'Use a restored file tree, not live storage.' >&2; exit 1;; esac
name="restore_check_$(cat /proc/sys/kernel/random/uuid | tr -d '-')"
compose exec -T postgres createdb -U archive "$name"
cleanup() { compose exec -T postgres dropdb -U archive --if-exists "$name"; }
trap cleanup 0
trap 'exit 130' INT
trap 'exit 143' TERM
compose exec -T postgres pg_restore -U archive -d "$name" --exit-on-error < "$RR_RESTORE_DUMP"
compose run --rm --no-deps --pull never -T -e "RR_VERIFY_DATABASE_NAME=$name" -e RR_VERIFY_FILE_ROOT=/verify/files -v "$restored:/verify/files:ro" "$verify_service" --verify-restore
printf 'Isolated database, encrypted payloads, keys, chats and attachments verified.\n'

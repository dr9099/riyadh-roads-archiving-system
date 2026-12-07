#!/bin/sh
# Single-host, two-slot API releases. Database, keys, files and gateway stay in place.
# Requires an operator-reviewed, backwards-compatible database/file-format release.
set -eu
cd "$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)"
umask 077
state=.rolling
fail() { printf '%s\n' "$*" >&2; exit 1; }
action=${1:-}
image=${2:-}
case "$action" in init|update|rollback|recover) ;; *) fail 'Usage: rolling-deploy.sh init IMAGE@sha256:DIGEST | update IMAGE@sha256:DIGEST --compatible | rollback --compatible | recover';; esac
test -f .env || fail 'Create the protected deployment .env first.'
test ! -L "$state" || fail 'State directory cannot be a symlink.'
mkdir -p -m 700 "$state"
test "$(stat -c %a "$state")" = 700 || fail 'Rolling state directory must have mode 0700.'
exec 9>"$state/deploy.lock"
flock -n 9 || fail 'Another deployment is running.'
compose() (
    # Shell variables have priority over --env-file; always resolve pinned slot images from state.
    unset RR_IMAGE_BLUE RR_IMAGE_GREEN
    docker compose --env-file .env --env-file "$state/images.env" -f compose.yaml -f compose.rolling.yaml "$@"
)
pinned() { printf '%s\n' "$1" | grep -Eq '^[A-Za-z0-9][A-Za-z0-9._:/-]*@sha256:[a-f0-9]{64}$'; }
write_images() { printf 'RR_IMAGE_BLUE=%s\nRR_IMAGE_GREEN=%s\n' "$1" "$2" > "$state/images.env.partial"; mv "$state/images.env.partial" "$state/images.env"; }
write_active() { printf '%s\n' "$1" > "$state/active.partial"; mv "$state/active.partial" "$state/active"; date +%s > "$state/switched-at.partial"; mv "$state/switched-at.partial" "$state/switched-at"; }
route() {
    printf '{$RR_DOMAIN} {\n encode zstd gzip\n header Strict-Transport-Security "max-age=31536000"\n request_body {\n  max_size 90MB\n }\n reverse_proxy %s:8080 {\n  lb_try_duration 5s\n  fail_duration 10s\n }\n}\n' "$1" > gateway/Caddyfile.next
}
reload() { compose exec -T gateway caddy reload --config /etc/caddy/Caddyfile --adapter caddyfile; }
probe() {
    # Probe from the trusted gateway. Application API still requires HTTPS forwarding.
    compose exec -T gateway wget -q -T 5 -O /dev/null --header 'X-Forwarded-Proto: https' "http://$1:8080/health/ready"
}
wait_ready() {
    attempt=0
    until probe "$1"; do
        attempt=$((attempt+1)); test "$attempt" -lt 30 || return 1
        sleep 2
    done
}
live_slot() {
    # Caddy's admin endpoint stays on container loopback; no admin port is published.
    config=$(compose exec -T gateway wget -q -T 5 -O - http://127.0.0.1:2019/config/)
    printf '%s' "$config" | grep -oE '"dial"[[:space:]]*:[[:space:]]*"api(_next)?:8080"' | tr -d '[:space:]' | sed 's/"dial":"//;s/:8080"//'
}
committed=0
switching=0
transaction=0
cleanup() {
    result=$?
    trap - 0
    recovered=1
    if [ "$switching" = 1 ] && [ "$committed" = 0 ]; then
        cp "$state/previous.Caddyfile" gateway/Caddyfile.restore
        mv gateway/Caddyfile.restore gateway/Caddyfile
        if reload && [ "$(live_slot)" = "$active" ]; then
            write_active "$active"
            rm -f "$state/incomplete-switch"
        else
            recovered=0
            printf 'Gateway rollback could not be confirmed. Both API slots remain; run recover after checking the gateway.\n' >&2
        fi
    fi
    if [ "$transaction" = 1 ] && [ "$committed" = 0 ]; then
        cp "$state/previous-images.env" "$state/images.env.restore"
        mv "$state/images.env.restore" "$state/images.env"
        if [ "$recovered" = 1 ]; then rm -f "$state/deployment-in-progress"; fi
    fi
    exit "$result"
}
trap cleanup 0
trap 'exit 130' INT
trap 'exit 143' TERM

if [ "$action" = init ]; then
    pinned "$image" || fail 'Use an immutable registry image reference with its SHA-256 digest.'
    test ! -e "$state/active" && test ! -e "$state/incomplete-switch" || fail 'Deployment already initialized or needs recovery.'
    existing=$(docker compose -f compose.yaml ps -aq)
    if [ -n "$existing" ]; then
        test -s "$state/initializing" && test "$(cat "$state/initializing")" = "$image" || fail 'Init is only for a new deployment or a retry of the same initial image.'
    fi
    printf '%s\n' "$image" > "$state/initializing"
    write_images "$image" "$image"
    docker pull "$image"
    compose pull postgres gateway
    route api
    mv gateway/Caddyfile.next gateway/Caddyfile
    compose up -d --no-build --pull never postgres api gateway
    wait_ready api || fail 'Initial API is not ready. Keep data and inspect service logs.'
    test "$(live_slot)" = api || fail 'Initial gateway did not select the API. Inspect the gateway and retry.'
    write_active api
    rm -f "$state/initializing"
    printf 'Initialized API slot api.\n'
    exit 0
fi

test -s "$state/active" && test -s "$state/images.env" || fail 'Initialize the deployment first.'
active=$(cat "$state/active")
case "$active" in api) target=api_next;; api_next) target=api;; *) fail 'Invalid active slot; inspect state before continuing.';; esac
if [ "$action" = recover ]; then
    test -s "$state/deployment-in-progress" && test -s "$state/previous-images.env" || fail 'No interrupted deployment to recover.'
    previous=$(head -n 1 "$state/deployment-in-progress")
    case "$previous" in api|api_next) ;; *) fail 'Invalid interrupted-switch marker.';; esac
    wait_ready "$previous" || fail 'Previous API is not ready; no routing change was made.'
    if [ -e "$state/incomplete-switch" ]; then
        test -s "$state/previous.Caddyfile" || fail 'Previous gateway configuration is missing.'
        cp "$state/previous.Caddyfile" gateway/Caddyfile.restore
        mv gateway/Caddyfile.restore gateway/Caddyfile
        reload && [ "$(live_slot)" = "$previous" ] || fail 'Recovery reload could not be confirmed; retain both slots and inspect the gateway.'
    else
        test "$(live_slot)" = "$previous" || fail 'Live routing changed outside the interrupted deployment; inspect the gateway first.'
    fi
    cp "$state/previous-images.env" "$state/images.env.restore"
    mv "$state/images.env.restore" "$state/images.env"
    write_active "$previous"
    rm -f "$state/incomplete-switch" "$state/deployment-in-progress"
    printf 'Recovered routing to %s.\n' "$previous"
    exit 0
fi
test ! -e "$state/incomplete-switch" && test ! -e "$state/deployment-in-progress" || fail 'An interrupted deployment must be recovered first.'
test "$(live_slot)" = "$active" || fail 'Live gateway routing differs from recorded state; no containers were replaced.'
if [ "$action" = update ]; then
    test "${3:-}" = --compatible || fail 'Review database and file-format backwards compatibility, then pass --compatible.'
    pinned "$image" || fail 'Use an immutable registry image reference with its SHA-256 digest.'
else
    test "$image" = --compatible || fail 'Rollback also requires a compatible database and file format; pass --compatible.'
fi
# Keep the previous slot untouched for at least two minutes after each switch.
# Existing requests drain while new requests go to the newly selected slot.
last=$(cat "$state/switched-at")
case "$last" in ''|*[!0-9]*) fail 'Invalid switch timestamp.';; esac
remaining=$((120-($(date +%s)-last)))
test "$remaining" -le 120 || fail 'Host clock moved backwards; inspect before deployment.'
if [ "$remaining" -gt 0 ]; then printf 'Waiting for the previous slot to drain before reuse.\n'; fi
while [ "$remaining" -gt 0 ]; do delay=30; test "$remaining" -ge 30 || delay=$remaining; sleep "$delay"; remaining=$((remaining-delay)); done
blue=$(sed -n 's/^RR_IMAGE_BLUE=//p' "$state/images.env")
green=$(sed -n 's/^RR_IMAGE_GREEN=//p' "$state/images.env")
pinned "$blue" && pinned "$green" || fail 'Invalid pinned image state.'
cp "$state/images.env" "$state/previous-images.env"
printf '%s\n%s\n' "$active" "$target" > "$state/deployment-in-progress.partial"
mv "$state/deployment-in-progress.partial" "$state/deployment-in-progress"
transaction=1
if [ "$action" = update ]; then
    docker pull "$image"
    if [ "$target" = api ]; then blue=$image; else green=$image; fi
    write_images "$blue" "$green"
fi
compose up -d --no-build --pull never --no-deps "$target"
wait_ready "$target" || fail 'Candidate is not ready. Active routing and data were left in place.'
route "$target"
compose exec -T gateway caddy validate --config /etc/caddy/Caddyfile.next --adapter caddyfile
cp gateway/Caddyfile "$state/previous.Caddyfile"
printf '%s\n%s\n' "$active" "$target" > "$state/incomplete-switch.partial"
mv "$state/incomplete-switch.partial" "$state/incomplete-switch"
switching=1
mv gateway/Caddyfile.next gateway/Caddyfile
reload
test "$(live_slot)" = "$target" || fail 'Gateway did not select the candidate; returning to the previous route.'
probe "$target"
write_active "$target"
committed=1
rm -f "$state/incomplete-switch" "$state/deployment-in-progress"
printf '%s %s -> %s\n' "$(date -u +%Y-%m-%dT%H:%M:%SZ)" "$active" "$target" >> "$state/events.log"
printf 'Traffic switched to %s. Previous slot remains running for rollback.\n' "$target"

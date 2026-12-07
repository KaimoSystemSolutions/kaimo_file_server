#!/bin/bash
# sync-config.sh runtime exchange with the bridge:
#  - "reset client caches" (cache_reset_requested_at): every new request value
#    disconnects all SMB sessions exactly once, so clients reconnect and drop
#    their cached directory listings;
#  - the running Samba version is handed to kaimo_configsync (KAIMO_SAMBA_VERSION)
#    so the bridge can show it on the file services tab.
set -uo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SCRIPTS="${KAIMO_SCRIPTS_DIR:-$HERE/../..}"
SUT="${SYNC_CONFIG_SUT:-$SCRIPTS/sync-config.sh}"

WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
fail=0

export CONFIG_STATE="$WORK/config.tsv"
export CONFIG_RESPONSE="$WORK/response"
export CALL_LOG="$WORK/calls.log"
export VERSION_SEEN="$WORK/version.seen"
export KAIMO_SAMBA_PATH_PREFIX=""
export KAIMO_LOG_CONSOLE_LEVEL_FILE="$WORK/console-log-level"
export KAIMO_SMB_LOCKOUT_STATE_FILE="$WORK/lockout-applied"
export KAIMO_SMB_CACHE_RESET_STATE_FILE="$WORK/cache-reset-applied"
export KAIMO_SAMBA_VERSION_FILE="$WORK/samba-version"
export KAIMO_SESSION_REVOKER="$WORK/bin/revoke-sessions"
# Every run is a full reconciliation; the steady-state skip has its own tests.
export KAIMO_SYNC_STATE_FILE=""
mkdir -p "$WORK/bin"

cat > "$WORK/bin/kaimo_configsync" <<'EOF'
#!/bin/bash
printf '%s' "${KAIMO_SAMBA_VERSION-<unset>}" > "$VERSION_SEEN"
cat "$CONFIG_RESPONSE"
EOF
cat > "$WORK/bin/net" <<'EOF'
#!/bin/bash
[ "${1:-}" = conf ] || exit 2
case "${2:-}" in
    listshares) printf '%s\n' global projects ;;
    showshare) awk -F '\t' 'BEGIN { print "[global]" } { print "\t" $1 " = " $2 }' "$CONFIG_STATE" ;;
    getparm) awk -F '\t' -v p="$4" '$1 == p { print $2; found=1 } END { exit !found }' "$CONFIG_STATE" ;;
    setparm)
        parameter="$4"
        [ "$parameter" != "smb encrypt" ] || parameter="server smb encrypt"
        awk -F '\t' -v p="$parameter" '$1 != p' "$CONFIG_STATE" > "$CONFIG_STATE.tmp"
        printf '%s\t%s\n' "$parameter" "$5" >> "$CONFIG_STATE.tmp"
        mv "$CONFIG_STATE.tmp" "$CONFIG_STATE"
        ;;
    *) exit 2 ;;
esac
EOF
cat > "$WORK/bin/smbcontrol" <<'EOF'
#!/bin/bash
echo "smbcontrol $*" >> "$CALL_LOG"
EOF
cat > "$WORK/bin/smbd" <<'EOF'
#!/bin/bash
[ "${1:-}" = --version ] || exit 2
echo "smbd --version" >> "$CALL_LOG"
[ "${SMBD_VERSION_EXIT:-0}" = 0 ] || exit "$SMBD_VERSION_EXIT"
printf '%s\n' "${SMBD_VERSION_OUTPUT-Version 4.24.9}"
EOF
cat > "$WORK/bin/revoke-sessions" <<'EOF'
#!/bin/bash
[ "${SMBD_RUNNING:-0}" = 1 ] || exit 0  # like revoke-samba-sessions.sh: no smbd, nothing to close
echo "revoke $*" >> "$CALL_LOG"
exit "${REVOKE_EXIT:-0}"
EOF
cat > "$WORK/bin/pidof" <<'EOF'
#!/bin/bash
[ "${SMBD_RUNNING:-0}" = 1 ]
EOF
cat > "$WORK/bin/pgrep" <<'EOF'
#!/bin/bash
exit 1
EOF
cat > "$WORK/bin/pdbedit" <<'EOF'
#!/bin/bash
[ "${3:-}" = -C ] && exit 0
echo "account policy \"$2\" value is: 0"
EOF
chmod +x "$WORK/bin"/*
export PATH="$WORK/bin:$PATH"

# response [cache_reset_requested_at JSON value | "absent"] [hosts_allow JSON array]
response() {
    local reset_field=""
    [ "${1:-absent}" = absent ] || reset_field=",\"cache_reset_requested_at\":$1"
    printf '{"version":1,"config":{"min_protocol":"SMB2_10","max_protocol":"SMB3_11","require_signing":false,"require_encryption":false,"enabled":true,"enable_ws_discovery":false,"enable_audit_log":false,"log_level":"Warning","lockout_enabled":false,"lockout_attempts":0,"lockout_minutes":0%s,"hosts_allow":%s}}\n' \
        "$reset_field" "${2:-[]}" > "$CONFIG_RESPONSE"
}
reset() {
    : > "$CONFIG_STATE"
    : > "$CALL_LOG"
    rm -f "$KAIMO_SMB_CACHE_RESET_STATE_FILE" "$KAIMO_SAMBA_VERSION_FILE" "$VERSION_SEEN"
}
run_sut() {
    output="$(env "$@" bash "$SUT" 2>&1)"
    rc=$?
}
revokes() { grep -c '^revoke ' "$CALL_LOG"; }
applied() { cat "$KAIMO_SMB_CACHE_RESET_STATE_FILE" 2>/dev/null; }
check() {
    if eval "$2"; then
        echo "  ok: $1"
    else
        echo "FAIL: $1 (rc=$rc)"
        printf '%s\n' "$output" | sed 's/^/    /'
        sed 's/^/    log: /' "$CALL_LOG"
        fail=1
    fi
}

# ------------------------------------------------------------- cache reset
reset; response 0
run_sut SMBD_RUNNING=1
check "no request disconnects nothing" '[ "$rc" = 0 ] && [ "$(revokes)" = 0 ]'

reset; response absent
run_sut SMBD_RUNNING=1
check "an older configsync without the field is accepted" '[ "$rc" = 0 ] && [ "$(revokes)" = 0 ]'

reset; response 1793474721584
run_sut SMBD_RUNNING=1
check "a new request disconnects every session once" \
    '[ "$rc" = 0 ] && [ "$(revokes)" = 1 ] && grep -q "^revoke client cache reset requested" "$CALL_LOG" && [ "$(applied)" = 1793474721584 ]'
check "the reset is reported" 'grep -q "client cache reset" <<<"$output"'

: > "$CALL_LOG"
run_sut SMBD_RUNNING=1
check "the same request is not applied twice" '[ "$rc" = 0 ] && [ "$(revokes)" = 0 ]'

response 1793474799999
run_sut SMBD_RUNNING=1
check "a later request disconnects again" '[ "$rc" = 0 ] && [ "$(revokes)" = 1 ] && [ "$(applied)" = 1793474799999 ]'

reset; response 1793474721584
run_sut SMBD_RUNNING=0
check "without running smbd there is nothing to disconnect, the request is recorded" \
    '[ "$rc" = 0 ] && [ "$(revokes)" = 0 ] && [ "$(applied)" = 1793474721584 ]'

reset; response 1793474721584
run_sut SMBD_RUNNING=1 REVOKE_EXIT=1
check "a failed disconnect fails the cycle and is retried" \
    '[ "$rc" != 0 ] && [ -z "$(applied)" ] && grep -q "cannot disconnect sessions for the client cache reset" <<<"$output"'
run_sut SMBD_RUNNING=1
check "the retry applies the request" '[ "$rc" = 0 ] && [ "$(applied)" = 1793474721584 ]'

reset; response 1793474721584
run_sut SMBD_RUNNING=1
response absent
: > "$CALL_LOG"
run_sut SMBD_RUNNING=1
check "an unknown request (field absent) keeps the applied state" \
    '[ "$rc" = 0 ] && [ "$(revokes)" = 0 ] && [ "$(applied)" = 1793474721584 ]'
response 1793474721584
run_sut SMBD_RUNNING=1
check "the known request is not applied again once it is reported again" '[ "$rc" = 0 ] && [ "$(revokes)" = 0 ]'

reset; response 1793474721584 '["10.0.0.0/8"]'
run_sut SMBD_RUNNING=1
check "a hosts allow change in the same cycle disconnects only once" \
    '[ "$rc" = 0 ] && [ "$(revokes)" = 1 ] && [ "$(applied)" = 1793474721584 ]'

for invalid in -1 1.5 '"1793474721584"' true null; do
    reset; response "$invalid"
    run_sut SMBD_RUNNING=1
    check "invalid request value $invalid is rejected before any mutation" \
        '[ "$rc" != 0 ] && [ "$(revokes)" = 0 ] && [ ! -s "$CONFIG_STATE" ]'
done

# ------------------------------------------------------------- Samba version
reset; response 0
run_sut
check "the running Samba version is handed to configsync" \
    '[ "$rc" = 0 ] && [ "$(cat "$VERSION_SEEN")" = 4.24.9 ] && [ "$(cat "$KAIMO_SAMBA_VERSION_FILE")" = 4.24.9 ]'
: > "$CALL_LOG"
run_sut SMBD_VERSION_EXIT=1
check "the version is read once and then taken from the cache" \
    '[ "$rc" = 0 ] && [ "$(cat "$VERSION_SEEN")" = 4.24.9 ] && ! grep -q "smbd --version" "$CALL_LOG"'

reset; response 0
run_sut SMBD_VERSION_EXIT=1
check "an unreadable version does not block the config sync" \
    '[ "$rc" = 0 ] && [ -z "$(cat "$VERSION_SEEN")" ] && [ ! -e "$KAIMO_SAMBA_VERSION_FILE" ]'

reset; response 0
run_sut SMBD_VERSION_OUTPUT=$'Version 4.24.9\nforged'
check "multi-line version output is reduced to the first line" '[ "$rc" = 0 ] && [ "$(cat "$VERSION_SEEN")" = 4.24.9 ]'

exit "$fail"

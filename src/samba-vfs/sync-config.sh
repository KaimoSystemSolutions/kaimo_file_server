#!/bin/bash
# Phase 4 - Protocol settings: mirrors SMB protocol/security options
# (dialect range, signing, encryption) from Kaimo DB (ISmbConfigStore, maintained
# via web UI) into Samba's global registry config (net conf setparm global).
# Corresponds to what SmbServer.LoadProtocolSettings() fed into the old
# .NET SMB Server at (re)start.
#
# smbd adopts changed globals after `smbcontrol smbd reload-config` (only
# new connections; existing ones stay). Idempotent; reload ONLY on actual
# change and only if smbd is running (at initial sync before smbd start, smbd
# reads the registry fresh anyway at startup).
#
# Every pull also reports the running Samba version to the bridge (file services
# tab) and receives the latest "reset client caches" request, which disconnects
# every SMB session once per new value.
#
# Exit 0 only on successful retrieval from bridge (for retry loop in entrypoint).
set -uo pipefail
SAMBA_PATH_PREFIX="${KAIMO_SAMBA_PATH_PREFIX-/opt/samba/sbin:/opt/samba/bin}"
[ -n "$SAMBA_PATH_PREFIX" ] && export PATH="$SAMBA_PATH_PREFIX:$PATH"

# Running Samba version for the bridge. Read once per container and cached on
# tmpfs: the binary cannot change while the container lives. Purely
# informational, so an unreadable version is simply not reported.
SAMBA_VERSION_FILE="${KAIMO_SAMBA_VERSION_FILE:-/var/run/kaimo/samba-version}"
samba_version="$(head -n 1 -- "$SAMBA_VERSION_FILE" 2>/dev/null)"
if [ -z "$samba_version" ] && version_output="$(smbd --version 2>/dev/null)"; then
    version_output="${version_output%%$'\n'*}"
    samba_version="${version_output#Version }"
    if [ -n "$samba_version" ]; then
        { printf '%s\n' "$samba_version" >"$SAMBA_VERSION_FILE.tmp.$$" \
            && mv -f -- "$SAMBA_VERSION_FILE.tmp.$$" "$SAMBA_VERSION_FILE"; } 2>/dev/null \
            || rm -f -- "$SAMBA_VERSION_FILE.tmp.$$"
    fi
fi
export KAIMO_SAMBA_VERSION="$samba_version"

OUT="$(kaimo_configsync 2>/tmp/configsync.err)"
rc=$?
if [ $rc -ne 0 ]; then
    echo "[sync-config] Bridge unreachable (rc=$rc) - see /tmp/configsync.err"
    exit 1
fi

command -v jq >/dev/null 2>&1 || {
    echo "[sync-config] jq is required for structured synchronization." >&2
    exit 1
}
MAX_JSON_BYTES="${KAIMO_CONFIG_SYNC_MAX_JSON_BYTES:-65536}"
case "$MAX_JSON_BYTES" in
    ''|*[!0-9]*|0)
        echo "[sync-config] Invalid KAIMO_CONFIG_SYNC_MAX_JSON_BYTES." >&2
        exit 1
        ;;
esac
if [ "${#OUT}" -gt "$MAX_JSON_BYTES" ]; then
    echo "[sync-config] Structured response exceeds size limit." >&2
    exit 1
fi
console_level_file="${KAIMO_LOG_CONSOLE_LEVEL_FILE:-/var/run/kaimo/console-log-level}"
LOCKOUT_STATE_FILE="${KAIMO_SMB_LOCKOUT_STATE_FILE:-/var/run/kaimo/smb-lockout-applied}"
CACHE_RESET_STATE_FILE="${KAIMO_SMB_CACHE_RESET_STATE_FILE:-/var/run/kaimo/smb-cache-reset-applied}"

# --- Steady state: skip an unchanged reconciliation (sync-applied-state.sh) ---
# Desired state includes the log-level override; local inputs are the global
# registry, the account policies and the files this script writes. An expiring
# record also restarts a vanished wsdd.
here="${BASH_SOURCE[0]%/*}"; [ "$here" = "${BASH_SOURCE[0]}" ] && here=.
. "$here/sync-applied-state.sh" || {
    echo "[sync-config] cannot load sync-applied-state.sh." >&2
    exit 1
}
DESIRED_STATE="$OUT"$'\n'"${KAIMO_LOG_LEVEL-<unset>}"
WATCHED_FILES="${KAIMO_CONFIG_SYNC_WATCHED_FILES-/opt/samba/var/locks/registry.tdb:/opt/samba/var/locks/account_policy.tdb}"
WATCHED_FILES="${WATCHED_FILES:+$WATCHED_FILES:}$console_level_file:$LOCKOUT_STATE_FILE:$CACHE_RESET_STATE_FILE"
if applied_state_unchanged "$DESIRED_STATE" "$WATCHED_FILES"; then
    echo "[sync-config] unchanged since the last verified reconciliation; skipped."
    exit 0
fi
applied_state_discard || {
    echo "[sync-config] cannot discard the applied-state record." >&2
    exit 1
}

if ! CONFIG_RECORD="$(printf '%s' "$OUT" | jq -s -e -r '
    def exact_keys($expected): (keys | sort) == ($expected | sort);
    def dialect:
        . == "SMB2_02" or . == "SMB2_10" or . == "SMB3_00"
        or . == "SMB3_02" or . == "SMB3_11";
    def int_between($low; $high):
        type == "number" and . == floor and . >= $low and . <= $high;
    # Canonical CIDR only (the bridge normalizes): no separators, quotes or
    # spaces can reach the `hosts allow` value.
    def cidr4:
        [match("^([0-9]{1,3})\\.([0-9]{1,3})\\.([0-9]{1,3})\\.([0-9]{1,3})/([0-9]{1,2})$")
            .captures[].string | tonumber] as $p
        | ($p | length) == 5 and ($p[0:4] | all(. <= 255)) and $p[4] <= 32;
    # Dots: .NET writes IPv4-compatible/translated networks as ::10.0.0.0/104.
    def cidr6:
        length <= 50 and test("^[0-9A-Fa-f:]*:[0-9A-Fa-f:.]*/[0-9]{1,3}$")
        and ((split("/")[1] | tonumber) <= 128);
    def network: type == "string" and (cidr4 or cidr6);
    def required_keys: [
        "min_protocol", "max_protocol", "require_signing",
        "require_encryption", "enabled", "enable_ws_discovery",
        "enable_audit_log", "log_level", "lockout_enabled",
        "lockout_attempts", "lockout_minutes", "hosts_allow"];
    # Optional: absent when the bridge could not read it or a component is older (= unknown).
    def cache_reset: if has("cache_reset_requested_at") then .cache_reset_requested_at else null end;
    if length != 1 then error("expected exactly one JSON document")
    else .[0]
    end
    | if type != "object"
       or (exact_keys(["version", "config"]) | not)
       or .version != 1
       or (.config | type) != "object"
       or (.config | (exact_keys(required_keys)
            or exact_keys(required_keys + ["cache_reset_requested_at"])) | not)
       or ((.config.min_protocol | type) != "string")
       or (.config.min_protocol | dialect | not)
       or ((.config.max_protocol | type) != "string")
       or (.config.max_protocol | dialect | not)
       or (.config.require_signing | type) != "boolean"
       or (.config.require_encryption | type) != "boolean"
       or (.config.enabled | type) != "boolean"
       or (.config.enable_ws_discovery | type) != "boolean"
       or (.config.enable_audit_log | type) != "boolean"
       or ((.config.log_level | type) != "string")
       or ((.config.log_level == "Debug"
            or .config.log_level == "Information"
            or .config.log_level == "Warning"
            or .config.log_level == "Error") | not)
       or (.config.lockout_enabled | type) != "boolean"
       or (.config.lockout_attempts | int_between(0; 1000) | not)
       or (.config.lockout_minutes | int_between(0; 10080) | not)
       # An enabled lockout needs both values; an old bridge sends neither and false.
       or (.config.lockout_enabled
           and (.config.lockout_attempts < 1 or .config.lockout_minutes < 1))
       or (.config.hosts_allow | type) != "array"
       or (.config.hosts_allow | length) > 256
       or (.config.hosts_allow | all(network) | not)
       or (.config | has("cache_reset_requested_at")
            and (.cache_reset_requested_at | int_between(0; 9007199254740991) | not))
    then error("invalid config sync schema")
    else .config | [
        .min_protocol, .max_protocol,
        (if .require_signing then "1" else "0" end),
        (if .require_encryption then "1" else "0" end),
        (if .enabled then "1" else "0" end),
        (if .enable_ws_discovery then "1" else "0" end),
        (if .enable_audit_log then "1" else "0" end),
        .log_level,
        (if .lockout_enabled then "1" else "0" end),
        (.lockout_attempts | tostring),
        (.lockout_minutes | tostring),
        (cache_reset | if . == null then "unknown" else tostring end),
        (.hosts_allow | join(" "))
    ] | @tsv
    end
')"; then
    echo "[sync-config] Invalid structured config response." >&2
    exit 1
fi
# hosts_allow stays last: an empty list is an empty trailing field.
IFS=$'\t' read -r min_proto max_proto req_sign req_enc enabled wsdd_on audit_on app_log_level \
    lockout_on lockout_attempts lockout_minutes cache_reset_at hosts_allow <<<"$CONFIG_RECORD"

dialect_rank() {
    case "$1" in
        SMB2_02) printf '0' ;;
        SMB2_10) printf '1' ;;
        SMB3_00) printf '2' ;;
        SMB3_02) printf '3' ;;
        SMB3_11) printf '4' ;;
        *) return 1 ;;
    esac
}
min_rank="$(dialect_rank "$min_proto")" || exit 1
max_rank="$(dialect_rank "$max_proto")" || exit 1
if [ "$min_rank" -gt "$max_rank" ]; then
    echo "[sync-config] Invalid protocol range: $min_proto > $max_proto." >&2
    exit 1
fi

# Phase 5: on/off state. The authoritative gate is the bridge's AuthorizeConnect
# (deny-all when disabled), enforced in the VFS connect hook — smbd keeps listening
# but grants no TREE_CONNECT. In addition (backlog #12) we force ALREADY-established
# sessions off every share when the service is disabled, so toggling SMB off is a
# hard stop for existing clients, not just a block on new TREE_CONNECTs.
if [ "${enabled:-1}" = "0" ]; then
    echo "[sync-config] smb service: DISABLED (bridge denies all TREE_CONNECT)."
    if pidof smbd >/dev/null 2>&1; then
        # Close each registry share -> disconnects clients currently using it.
        if ! share_output="$(net conf listshares 2>/dev/null)"; then
            echo "[sync-config] cannot enumerate shares for service disable." >&2
            exit 1
        fi
        while IFS= read -r _share; do
            [ -z "$_share" ] && continue
            [ "$_share" = "global" ] && continue
            smbcontrol smbd close-share "$_share" >/dev/null 2>&1 || {
                echo "[sync-config] cannot disconnect share '$_share'." >&2
                exit 1
            }
        done <<<"$share_output"
        echo "[sync-config] disabled: forced existing sessions off all shares."
    fi
else
    echo "[sync-config] smb service: enabled."
fi

# Bool -> Samba semantics.
[ "${req_sign:-0}" = "1" ] && signing="mandatory" || signing="auto"
[ "${req_enc:-0}"  = "1" ] && encrypt="required"  || encrypt="default"

# The environment variable is the explicit highest-priority manual override.
effective_log_level="${KAIMO_LOG_LEVEL:-$app_log_level}"
case "${effective_log_level,,}" in
    # Samba's DBG_* severities use these numeric values (util/debug.h):
    # ERR=0, WARNING=1, NOTICE=3, INFO=5, DEBUG=10.
    debug)       samba_log_level="10"; console_log_level="Debug" ;;
    information) samba_log_level="5";  console_log_level="Information" ;;
    # Samba must produce Information for the archive. The forwarder applies the
    # lower-volume Settings threshold only to container stdout.
    warning)     samba_log_level="5";  console_log_level="Warning" ;;
    error)       samba_log_level="5";  console_log_level="Error" ;;
    *)
        echo "[sync-config] Invalid KAIMO_LOG_LEVEL/log level '$effective_log_level'." >&2
        exit 1
        ;;
esac

console_level_tmp="${console_level_file}.tmp.$$"
printf '%s\n' "$console_log_level" >"$console_level_tmp"
chmod 0644 "$console_level_tmp"
mv -f -- "$console_level_tmp" "$console_level_file"

changed=0
# Snapshot all global registry parameters with ONE `net` call. Every `net`
# invocation loads the full Samba configuration (~50 ms), and this script runs
# every few seconds, so per-parameter getparm calls dominated container CPU.
# A missing [global] section (fresh registry) yields an empty snapshot; an unset
# parameter reads as empty, exactly as `net conf getparm` failing did before.
declare -A global_params=()
if global_output="$(net conf showshare global 2>/dev/null)"; then
    while IFS= read -r line; do
        [[ "$line" == $'\t'*' = '* ]] || continue
        line="${line#$'\t'}"
        global_params["${line%% = *}"]="${line#* = }"
    done <<< "$global_output"
fi

# apply <set-param> <value> [read-param]: sets a global registry parameter only
# if it differs from the canonical registry value. Most parameters use the same
# name for set/get. Samba 4.19 accepts "smb encrypt" on setparm but persists it
# as "server smb encrypt", so callers can provide that canonical read-back name.
# An unchanged value is already verified by the registry snapshot; a written
# value is read back individually.
apply() {
    local param="$1" value="$2" read_param="${3:-$1}" curr actual
    curr="${global_params[$read_param]-}"
    [ "$curr" = "$value" ] && return 0
    net conf setparm global "$param" "$value" >/dev/null 2>&1 || {
        echo "[sync-config] FAILED to set '$param'." >&2
        return 1
    }
    echo "[sync-config] $param: '${curr:-<unset>}' -> '$value'"
    changed=1
    actual="$(net conf getparm global "$read_param" 2>/dev/null)" || {
        echo "[sync-config] FAILED to read back '$param' as registry parameter '$read_param'." >&2
        return 1
    }
    if [ "$actual" != "$value" ]; then
        echo "[sync-config] FAILED verification for '$param' via registry parameter '$read_param': '$actual' != '$value'." >&2
        return 1
    fi
}

apply "server min protocol" "$min_proto" || exit 1
apply "server max protocol" "$max_proto" || exit 1
apply "server signing"      "$signing" || exit 1
apply "smb encrypt"         "$encrypt" "server smb encrypt" || exit 1
apply "log level"           "$samba_log_level" || exit 1

# --- Audit log (backlog #7): toggle the full_audit VFS module globally ---
# The module stack is set inline in smb.conf.vfs (`vfs objects = kaimo_bridge`);
# because `include = registry` follows, the global here overrides it. full_audit
# only LOGS, so ordering after kaimo_bridge is fine. Params are set idempotently and
# are harmless when the module isn't loaded. `full_audit:syslog = no` routes events
# through smbd's debug system (container stdout) instead of syslog.
if [ "${audit_on:-0}" = "1" ]; then
    apply "vfs objects"        "kaimo_bridge full_audit" || exit 1
    apply "full_audit:syslog"  "no" || exit 1
    apply "full_audit:priority" "NOTICE" || exit 1
    apply "full_audit:prefix"  "%u|%I|%S" || exit 1
    # IMPORTANT: these MUST be valid Samba VFS operation names, or full_audit
    # rejects the list and *fails every TREE_CONNECT* (incl. IPC$ -> no logins).
    # Samba 4.19+ (ABI 49 and later) uses the *at-based names: openat/renameat/unlinkat/mkdirat
    # (there is no legacy `open`/`rename`/`unlink`/`mkdir`/`rmdir` op). rmdir is done
    # via unlinkat(AT_REMOVEDIR), so it's covered by unlinkat.
    apply "full_audit:success" "connect disconnect openat close renameat unlinkat mkdirat" || exit 1
    apply "full_audit:failure" "connect openat renameat unlinkat mkdirat" || exit 1
else
    apply "vfs objects"        "kaimo_bridge" || exit 1
fi

# --- AP8c: client networks (`hosts allow`) ---
# Loopback always stays allowed: the container health checks connect locally.
# An empty list removes the parameter (every network allowed).
hosts_changed=0
sessions_revoked=0
if [ -n "$hosts_allow" ]; then
    desired_hosts="127.0.0.1 ::1 $hosts_allow"
    [ "${global_params[hosts allow]-}" = "$desired_hosts" ] || hosts_changed=1
    apply "hosts allow" "$desired_hosts" || exit 1
elif [ -n "${global_params[hosts allow]+set}" ]; then
    net conf delparm global "hosts allow" >/dev/null 2>&1 || {
        echo "[sync-config] FAILED to remove 'hosts allow'." >&2
        exit 1
    }
    echo "[sync-config] hosts allow: removed (every network allowed)."
    changed=1
    hosts_changed=1
fi

# --- AP8b: SMB account lockout (tdbsam account policies) ---
# Samba keeps these in the passdb, not in the registry. The applied values are
# remembered on tmpfs so a steady cycle costs no pdbedit call; after a restart
# they are applied once more, which is idempotent. Switched off, only the
# attempt threshold drops to 0; existing locks still expire after their duration.
if [ "$lockout_on" = "1" ]; then
    desired_lockout="$lockout_attempts $lockout_minutes"
else
    desired_lockout="0 -"
fi
set_policy() {
    local policy="$1" value="$2" actual
    pdbedit -P "$policy" -C "$value" >/dev/null 2>&1 || {
        echo "[sync-config] FAILED to set account policy '$policy'." >&2
        return 1
    }
    actual="$(pdbedit -P "$policy" 2>/dev/null | sed -n 's/.*value is: \(-\{0,1\}[0-9][0-9]*\).*/\1/p' | tail -n 1)"
    if [ "$actual" != "$value" ]; then
        echo "[sync-config] FAILED verification for account policy '$policy': '$actual' != '$value'." >&2
        return 1
    fi
}
if [ "$(cat -- "$LOCKOUT_STATE_FILE" 2>/dev/null)" != "$desired_lockout" ]; then
    rm -f -- "$LOCKOUT_STATE_FILE"
    if [ "$lockout_on" = "1" ]; then
        set_policy "bad lockout attempt" "$lockout_attempts" || exit 1
        set_policy "lockout duration" "$lockout_minutes" || exit 1
        set_policy "reset count minutes" "$lockout_minutes" || exit 1
        echo "[sync-config] smb lockout: $lockout_attempts attempts, $lockout_minutes minutes."
    else
        set_policy "bad lockout attempt" "0" || exit 1
        echo "[sync-config] smb lockout: off."
    fi
    lockout_tmp="${LOCKOUT_STATE_FILE}.tmp.$$"
    printf '%s\n' "$desired_lockout" >"$lockout_tmp" && mv -f -- "$lockout_tmp" "$LOCKOUT_STATE_FILE" || {
        rm -f -- "$lockout_tmp"
        echo "[sync-config] cannot record the applied lockout policy." >&2
        exit 1
    }
fi

if [ "$changed" = "1" ]; then
    if pidof smbd >/dev/null 2>&1; then
        if smbcontrol smbd reload-config >/dev/null 2>&1; then
            echo "[sync-config] smbd reload-config triggered."
        else
            echo "[sync-config] reload-config failed." >&2
            exit 1
        fi
        # Clients outside a narrowed network list must not keep their sessions.
        if [ "$hosts_changed" = "1" ]; then
            "${KAIMO_SESSION_REVOKER:-/usr/local/bin/revoke-samba-sessions.sh}" "hosts allow changed" || {
                echo "[sync-config] cannot disconnect sessions after a hosts allow change." >&2
                exit 1
            }
            sessions_revoked=1
        fi
    else
        echo "[sync-config] smbd not yet running - registry will be read at startup."
    fi
else
    echo "[sync-config] no change."
fi

# --- Client cache reset (file services tab) ---
# Windows caches directory listings and file metadata per connection. Samba
# cannot invalidate a client cache remotely, so every new request value closes
# every share connection once; clients reconnect transparently and re-read the
# directories. The applied value lives on tmpfs (missing = 0 = no request):
# after a container start the first pass only records it (the revoker is a
# no-op while smbd is not running yet). An unknown request (the bridge could
# not read it) keeps the applied state. Sessions already closed in this cycle
# (hosts allow change) are not closed a second time.
applied_cache_reset="$(cat -- "$CACHE_RESET_STATE_FILE" 2>/dev/null)"
if [ "$cache_reset_at" != "unknown" ] && [ "${applied_cache_reset:-0}" != "$cache_reset_at" ]; then
    if [ "$cache_reset_at" = "0" ]; then
        :
    elif [ "$sessions_revoked" = "1" ]; then
        echo "[sync-config] client cache reset: sessions already disconnected in this cycle."
    else
        "${KAIMO_SESSION_REVOKER:-/usr/local/bin/revoke-samba-sessions.sh}" "client cache reset requested" || {
            echo "[sync-config] cannot disconnect sessions for the client cache reset." >&2
            exit 1
        }
        echo "[sync-config] client cache reset applied."
    fi
    cache_reset_tmp="${CACHE_RESET_STATE_FILE}.tmp.$$"
    printf '%s\n' "$cache_reset_at" >"$cache_reset_tmp" && mv -f -- "$cache_reset_tmp" "$CACHE_RESET_STATE_FILE" || {
        rm -f -- "$cache_reset_tmp"
        echo "[sync-config] cannot record the applied client cache reset." >&2
        exit 1
    }
fi

# --- WS-Discovery (backlog #7): manage the wsdd responder daemon ---
# There is no smb.conf parameter for WS-Discovery; it is a separate UDP responder
# (port 3702) that makes the server appear in Windows Explorer's "Network" view.
# Run it only when SMB is enabled AND the toggle is on; stop it otherwise. Idempotent.
manage_wsdd() {
    local want="$1"  # 1 = should run, 0 = should not
    local bin
    bin="$(command -v wsdd 2>/dev/null || command -v wsdd.py 2>/dev/null || true)"
    if [ -z "$bin" ]; then
        if [ "$want" = "1" ]; then
            echo "[sync-config] wsdd requested but not installed." >&2
            return 1
        fi
        return 0
    fi
    if [ "$want" = "1" ]; then
        if ! pgrep -f "$bin" >/dev/null 2>&1; then
            "$bin" >/dev/null 2>&1 &
            wsdd_pid=$!
            if ! kill -0 "$wsdd_pid" >/dev/null 2>&1; then
                echo "[sync-config] wsdd failed to start." >&2
                return 1
            fi
            echo "[sync-config] wsdd started."
        fi
    else
        if pgrep -f "$bin" >/dev/null 2>&1; then
            pkill -f "$bin" >/dev/null 2>&1 || {
                echo "[sync-config] wsdd failed to stop." >&2
                return 1
            }
            if pgrep -f "$bin" >/dev/null 2>&1; then
                echo "[sync-config] wsdd remains active after stop." >&2
                return 1
            fi
            echo "[sync-config] wsdd stopped."
        fi
    fi
}

if [ "${enabled:-1}" = "1" ] && [ "${wsdd_on:-0}" = "1" ]; then
    manage_wsdd 1 || exit 1
else
    manage_wsdd 0 || exit 1
fi

applied_state_record "$DESIRED_STATE" "$WATCHED_FILES" \
    || echo "[sync-config] cannot record the applied state; the next cycle reconciles fully." >&2
exit 0

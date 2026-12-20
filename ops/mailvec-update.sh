#!/usr/bin/env bash
# Unattended, patch-only updater for a Docker host running the published
# images. Meant to run from a systemd timer (docs/deploy-docker.md, "Unattended
# patch updates"), and safe to run by hand: without --apply it only reports.
#
# What it automates is the manual procedure: fetch tags, pick a release,
# verify both images, back up, move the clone and the .env pins to the
# release, recreate, check, and roll back if the checks fail. The approval
# step moves to GitHub: cutting a release tag IS the decision to deploy it,
# so this script trusts nothing it reads from GitHub until the image itself
# proves it was built from that tag's commit on main.
#
# What it applies on its own, and what it leaves for a person:
#
#   - Only a newer PATCH of the running minor (v0.14.3 -> v0.14.4). A newer
#     minor or major is reported and left alone unless --allow-minor or an
#     explicit --to names it. A patch release is, by the release rule in
#     CLAUDE.md, one that needs no operator action.
#   - NEVER a release whose schema/ differs from the running one, whatever the
#     flags. Startup migrates the archive and the downgrade guard then refuses
#     the old image, so rolling back needs the pre-migration database. That is
#     the manual runbook's job, not a timer's.
#   - NEVER from a dirty clone, an unparseable .env, or a stack whose doctor
#     cannot run beforehand: each is a state this script cannot reason about.
#   - NEVER a release that already failed here and was rolled back, until a
#     person names it with --to.
#
# The checks, in order, all before anything on the host changes:
#   1. the tag's commit is on origin's main and descends from the running one;
#   2. the tag equals <Version> at that commit;
#   3. each image's tag resolves ONCE to a digest, and everything after works
#      on the digest (a tag can move between two reads);
#   4. the digest carries this repository's build-provenance attestation,
#      signed by publish-images.yml on refs/heads/main, on a GitHub-hosted
#      runner (exact --cert-identity: --signer-workflow is a prefix match);
#   5. both platform images are labelled with the tag's commit AND the
#      image's own name (both images of one commit share signer and revision,
#      so without the name one could be deployed as the other).
# Then: pull by digest, record the doctor's failures, back up, write the
# in-progress record, check out the tag, rewrite the two pins, recreate, and
# wait. A service that ran before must run after, one that was healthy must
# be healthy again, every container must then hold steady (same container,
# no restarts) for --settle-seconds, and doctor must not fail a check that
# passed before. Otherwise the old pins and commit are put back and the
# stack recreated from the images already on the host.
#
# The in-progress record is what makes a run that dies part-way (a timeout, a
# reboot, SIGKILL) visible: it is written before the first change and filed
# away only once the outcome is verified, so the next run finds it and stops
# for a person instead of reading the half-applied pins as "already current".
# --recover rolls such a run back. SIGTERM, SIGINT and SIGHUP roll back
# directly.
#
# Exit codes (a timer's OnFailure= sees every nonzero one):
#   0  nothing to do, or updated and verified
#   1  error before the stack was touched: no container recreated, .env and
#      the clone as they were (tags may have been fetched, images pulled, and
#      the backup may have run)
#   2  usage
#   3  report mode: an update would be applied
#   4  needs a person: a newer minor/major, a schema change, a dirty clone,
#      an interrupted run, a release that failed here before ...
#   5  the update failed its checks and was rolled back
#   6  the update failed and the rollback did not verify: look now
#
# Requires: bash, git, docker (compose v2 + buildx), jq, flock, gh. gh needs a
# token (GH_TOKEN, or a systemd credential named gh-token): a fine-grained
# token with read-only access to public repositories and no permissions is
# enough, because the repository and its attestations are public.

# shellcheck source-path=SCRIPTDIR
set -euo pipefail
# For the records and temp files this script writes. The checkout restores
# the usual 022, so tracked files keep the modes git would give them.
umask 077

REPO="djdelaney/Mailvec"
STACK="$(pwd)"
APPLY=0
RECOVER=0
ALLOW_MINOR=0
TARGET=""
EXPLICIT_TARGET=0
BACKUP_CMD=""
NO_BACKUP=0
WAIT_SECONDS=300
SETTLE_SECONDS=60
PROFILES=()

usage() {
    cat <<'EOF'
usage: mailvec-update.sh [--apply] [--stack DIR] [--to vX.Y.Z] [--allow-minor]
                         [--backup-cmd CMD | --no-backup] [--profile NAME]...
                         [--wait-seconds N] [--settle-seconds N] [--repo OWNER/NAME]
       mailvec-update.sh --recover [--stack DIR] [--profile NAME]... [...]

  --apply            change the host (default: report only, exit 3 if an update applies)
  --recover          roll back an update an earlier run did not finish
  --stack DIR        the Compose directory, a clone of the repository (default: .)
  --to vX.Y.Z        this release instead of the newest patch; may be a newer
                     minor or major, and may retry one that failed here before
  --allow-minor      also take a newer minor of the running major
  --backup-cmd CMD   run before anything changes (via sh -c); a failure aborts
  --no-backup        apply without a backup (refused unless given explicitly)
  --profile NAME     pass --profile NAME to every docker compose call (repeatable;
                     COMPOSE_PROFILES in .env does the same)
  --wait-seconds N   how long the services get to come back (default 300)
  --settle-seconds N how long they must then hold steady (default 60)
  --repo OWNER/NAME  the GitHub repository the images must be attested by
EOF
}

while (($#)); do
    case "$1" in
        --apply) APPLY=1 ;;
        --recover) RECOVER=1 ;;
        --stack) STACK="${2:?--stack needs a directory}"; shift ;;
        --to) TARGET="${2:?--to needs a tag}"; EXPLICIT_TARGET=1; shift ;;
        --allow-minor) ALLOW_MINOR=1 ;;
        --backup-cmd) BACKUP_CMD="${2:?--backup-cmd needs a command}"; shift ;;
        --no-backup) NO_BACKUP=1 ;;
        --profile) PROFILES+=(--profile "${2:?--profile needs a name}"); shift ;;
        --wait-seconds) WAIT_SECONDS="${2:?--wait-seconds needs a number}"; shift ;;
        --settle-seconds) SETTLE_SECONDS="${2:?--settle-seconds needs a number}"; shift ;;
        --repo) REPO="${2:?--repo needs OWNER/NAME}"; shift ;;
        -h|--help) usage; exit 0 ;;
        *) echo "unknown argument: $1" >&2; usage >&2; exit 2 ;;
    esac
    shift
done

[[ "$WAIT_SECONDS" =~ ^[0-9]+$ ]] || { echo "--wait-seconds must be a whole number" >&2; exit 2; }
[[ "$SETTLE_SECONDS" =~ ^[0-9]+$ ]] || { echo "--settle-seconds must be a whole number" >&2; exit 2; }
[[ "$REPO" =~ ^[A-Za-z0-9-]+/[A-Za-z0-9._-]+$ ]] || { echo "--repo must be OWNER/NAME" >&2; exit 2; }
if ((RECOVER)) && { ((APPLY || ALLOW_MINOR || EXPLICIT_TARGET || NO_BACKUP)) || [[ -n "$BACKUP_CMD" ]]; }; then
    echo "--recover only rolls back; it takes none of --apply, --to, --allow-minor, --backup-cmd, --no-backup" >&2
    exit 2
fi
if ((APPLY)) && [[ -z "$BACKUP_CMD" ]] && ((!NO_BACKUP)); then
    echo "--apply needs --backup-cmd, or --no-backup to say there is another backup" >&2
    exit 2
fi
[[ -z "$BACKUP_CMD" ]] || ((!NO_BACKUP)) || { echo "--backup-cmd and --no-backup contradict each other" >&2; exit 2; }

RELEASE_RE='^v[0-9]+\.[0-9]+\.[0-9]+$'
DIGEST_RE='^sha256:[0-9a-f]{64}$'
[[ -z "$TARGET" || "$TARGET" =~ $RELEASE_RE ]] || { echo "--to must look like vX.Y.Z" >&2; exit 2; }

OWNER="${REPO%%/*}"
REGISTRY="ghcr.io/${OWNER,,}"
APP_IMAGE="$REGISTRY/mailvec"
MBSYNC_IMAGE="$REGISTRY/mailvec-mbsync"
SIGNER="https://github.com/${REPO}/.github/workflows/publish-images.yml@refs/heads/main"

log()   { printf '%s %s\n' "$(date -u +%Y-%m-%dT%H:%M:%SZ)" "$*"; }
fail()  { log "ERROR: $*" >&2; exit 1; }
human() { log "NEEDS A PERSON: $*" >&2; exit 4; }

for cmd in git docker jq flock gh; do
    command -v "$cmd" >/dev/null || fail "$cmd is not installed"
done

# A systemd credential keeps the token out of the unit file. It is handed to
# gh alone, in gh's environment: never exported to git, docker or the backup
# command, and never on a command line, where other users can read it.
GH_TOKEN_CRED=""
if [[ -z "${GH_TOKEN:-}" && -n "${CREDENTIALS_DIRECTORY:-}" && -r "$CREDENTIALS_DIRECTORY/gh-token" ]]; then
    GH_TOKEN_CRED="$(<"$CREDENTIALS_DIRECTORY/gh-token")"
fi
gh_run() {
    if [[ -n "$GH_TOKEN_CRED" ]]; then GH_TOKEN="$GH_TOKEN_CRED" gh "$@"; else gh "$@"; fi
}
# A unit started without User= has no HOME, and gh wants one for its config.
if [[ -z "${HOME:-}" ]]; then
    HOME="$(getent passwd "$(id -u)" | cut -d: -f6)"
    export HOME
fi

cd "$STACK" || fail "cannot enter $STACK"
STACK="$(pwd -P)"
[[ "$(git rev-parse --show-toplevel 2>/dev/null)" == "$STACK" ]] \
    || fail "$STACK is not the top of a git clone of $REPO"
[[ -f .env ]] || fail "$STACK/.env not found"

# The dev box's frozen corpus must not start moving because someone pointed
# this at the wrong directory. On a deployment host the marker never exists.
if [[ -f ops/frozen-corpus-guard.sh ]]; then
    # shellcheck source=frozen-corpus-guard.sh
    source ops/frozen-corpus-guard.sh
    require_unfrozen "mailvec-update.sh"
fi

# One run at a time. The lock lives in .git: always present, never tracked.
GIT_DIR_ABS="$(git rev-parse --absolute-git-dir)"
exec 9>"$GIT_DIR_ABS/mailvec-update.lock"
flock -n 9 || fail "another mailvec-update.sh is running"

STATE_DIR="$GIT_DIR_ABS/mailvec-update"
IN_PROGRESS="$STATE_DIR/in-progress"
mkdir -p "$STATE_DIR"

PIN_RE_APP="^${APP_IMAGE//./\\.}:(v[0-9]+\.[0-9]+\.[0-9]+)(@sha256:[0-9a-f]{64})?$"
PIN_RE_MBSYNC="^${MBSYNC_IMAGE//./\\.}:(v[0-9]+\.[0-9]+\.[0-9]+)(@sha256:[0-9a-f]{64})?$"

# --- Reading and changing the stack -----------------------------------------------

compose() { docker compose "${PROFILES[@]}" "$@"; }

# One JSON object per container, whichever shape this compose version prints.
services_state() {
    compose ps --all --format json | jq -c 'if type == "array" then .[] else . end
        | {service: .Service, state: .State, health: (.Health // ""), image: .Image, id: .ID}'
}
# Doctor exits 1 when any check fails, which is an answer, not a failure to
# run. Anything else is no answer: another exit code (compose exec uses 1
# for its own errors too, so the output decides), no output, or output that
# is not doctor's JSON with at least one check in it.
doctor_failures() {
    local out rc=0
    out="$(compose exec -T mcp mailvec doctor --json)" || rc=$?
    ((rc == 0 || rc == 1)) || return 1
    [[ -n "$out" ]] || return 1
    jq -r 'if (.checks | type) != "array" or (.checks | length) == 0 then error("not doctor output")
           else .checks[] | select(.status == "fail") | "\(.section)/\(.name)" end' <<<"$out" | sort
}
# The image a container actually runs, by ID (the reference compose shows is
# only what it was asked for), and what says whether it has stayed up.
image_id() { docker image inspect --format '{{.Id}}' "$1"; }
container_info() { docker inspect --format '{{.Image}} {{.RestartCount}} {{.State.StartedAt}}' "$1"; }

# A pin (REPO:vX.Y.Z[@sha256:...]) as the reference to inspect: by digest
# when it has one.
by_digest() { [[ "$1" == *@* ]] && printf '%s@%s\n' "${1%%:v*}" "${1##*@}" || printf '%s\n' "$1"; }

# Rewrites the two pin lines in place: same owner, same mode, flushed, one
# rename. .env must be a plain file (checked before anything changes): a
# rename over a symlink would replace the link and leave its target as it was.
write_pins() {
    local app="$1" mbsync="$2" tmp
    tmp="$(mktemp "$STACK/.env.mailvec-update.XXXXXX")" || return 1
    if chown --reference=.env "$tmp" && chmod --reference=.env "$tmp" \
        && awk -v app="$app" -v mbsync="$mbsync" '
            /^MAILVEC_IMAGE=/        { print "MAILVEC_IMAGE=" app; next }
            /^MAILVEC_MBSYNC_IMAGE=/ { print "MAILVEC_MBSYNC_IMAGE=" mbsync; next }
            { print }' .env >"$tmp" \
        && sync -- "$tmp" \
        && mv -f "$tmp" .env; then
        sync -- . || true
        return 0
    fi
    rm -f "$tmp"
    return 1
}

deploy() { # deploy COMMIT APP_PIN MBSYNC_PIN pull|no-pull
    (umask 022 && git -c advice.detachedHead=false checkout --quiet --detach "$1") \
        && write_pins "$2" "$3" \
        || return 1
    if [[ "$4" == pull ]]; then
        compose pull --quiet && compose up -d
    else
        # A rollback must not need the registry: the failure it is undoing
        # may be the registry's. Everything it runs was on the host already.
        compose up -d --pull never
    fi
}

# Waits for the stack to match what ran before and to hold steady, then
# compares doctor. "Holds steady" is what catches a service with no
# healthcheck that is crash-looping under restart: unless-stopped: it reads
# "running" between restarts, but its restart count or start time moves.
check() { # check APP_PIN MBSYNC_PIN
    local deadline=$((SECONDS + WAIT_SECONDS)) state problems fingerprint last_fingerprint="" stable_since=-1
    local doctor new_fails want_app want_mbsync
    want_app="$(image_id "$(by_digest "$1")")" || { log "image $1 is not on this host" >&2; return 1; }
    want_mbsync="$(image_id "$(by_digest "$2")")" || { log "image $2 is not on this host" >&2; return 1; }
    while :; do
        problems=""
        fingerprint=""
        state="$(services_state)" || state=""
        while IFS= read -r before; do
            local service was_state was_health now
            service="$(jq -r .service <<<"$before")"
            was_state="$(jq -r .state <<<"$before")"
            was_health="$(jq -r .health <<<"$before")"
            [[ "$was_state" == running ]] || continue
            now="$(jq -c --arg s "$service" 'select(.service == $s)' <<<"$state" | head -n 1)"
            if [[ -z "$now" ]]; then
                problems+="$service is gone; "
                continue
            fi
            [[ "$(jq -r .state <<<"$now")" == running ]] || problems+="$service is not running; "
            [[ "$was_health" != healthy || "$(jq -r .health <<<"$now")" == healthy ]] || problems+="$service is not healthy; "
        done <<<"$BEFORE_STATE"
        # Every container: steady, and on a Mailvec image the pinned one, by ID.
        while IFS= read -r now; do
            [[ -n "$now" ]] || continue
            local id service image info running restarts started want
            id="$(jq -r .id <<<"$now")"
            service="$(jq -r .service <<<"$now")"
            image="$(jq -r .image <<<"$now")"
            if ! info="$(container_info "$id")"; then
                problems+="cannot inspect $service; "
                continue
            fi
            read -r running restarts started <<<"$info"
            fingerprint+="$service $id $restarts $started; "
            case "$image" in
                "$APP_IMAGE":*|"$APP_IMAGE"@*)       want="$want_app" ;;
                "$MBSYNC_IMAGE":*|"$MBSYNC_IMAGE"@*) want="$want_mbsync" ;;
                *) continue ;;
            esac
            [[ "$running" == "$want" ]] || problems+="$service runs $image ($running); "
        done <<<"$state"
        if [[ -n "$problems" ]]; then
            stable_since=-1
        elif [[ "$fingerprint" != "$last_fingerprint" || $stable_since -lt 0 ]]; then
            last_fingerprint="$fingerprint"
            stable_since=$SECONDS
        fi
        if [[ -z "$problems" ]] && ((SECONDS - stable_since >= SETTLE_SECONDS)); then
            break
        fi
        if ((SECONDS >= deadline)); then
            log "not back and steady after ${WAIT_SECONDS}s: ${problems:-containers kept restarting or being replaced}" >&2
            return 1
        fi
        sleep 2
    done
    doctor="$(doctor_failures)" || { log "doctor did not run after the update" >&2; return 1; }
    new_fails="$(comm -13 <(printf '%s\n' "$BEFORE_FAILS") <(printf '%s\n' "$doctor") | grep . || true)"
    [[ -z "$new_fails" ]] || { log "doctor fails checks that passed before: $(tr '\n' ' ' <<<"$new_fails")" >&2; return 1; }
    compose exec -T mcp mailvec status >/dev/null || { log "mailvec status failed" >&2; return 1; }
}

# Files the in-progress record away once its outcome is verified.
finish() { # finish OUTCOME
    local dest
    dest="$STATE_DIR/history/$(date -u +%Y%m%dT%H%M%SZ)-$CURRENT-to-$TARGET-$1"
    if ! { mkdir -p "$STATE_DIR/history" && mv "$IN_PROGRESS" "$dest"; }; then
        log "could not file $IN_PROGRESS under history; the next run will stop until it is removed" >&2
    fi
}

rollback() {
    # A second signal must not abandon the rollback half-way. A handler,
    # unlike an ignored signal, is not inherited by the commands run below.
    trap 'log "already rolling back" >&2' TERM INT HUP
    mkdir -p "$STATE_DIR/failed" && date -u +%Y-%m-%dT%H:%M:%SZ >"$STATE_DIR/failed/$TARGET" || true
    log "rolling back to $CURRENT" >&2
    if deploy "$CURRENT_COMMIT" "$OLD_APP_PIN" "$OLD_MBSYNC_PIN" no-pull && check "$OLD_APP_PIN" "$OLD_MBSYNC_PIN"; then
        finish rolled-back
        log "rolled back to $CURRENT and verified; $TARGET was not kept, and is not retried without --to $TARGET" >&2
        exit 5
    fi
    log "ROLLBACK DID NOT VERIFY. The pins and commit to restore are in $IN_PROGRESS/record; the backup was taken before anything changed" >&2
    exit 6
}
# shellcheck disable=SC2329 # invoked by trap
on_signal() { log "interrupted during the update" >&2; rollback; }

# --- A run that did not finish ---------------------------------------------------

if [[ -e "$IN_PROGRESS" ]]; then
    record() { sed -n "s/^$1=//p" "$IN_PROGRESS/record" 2>/dev/null; }
    CURRENT="$(record from)"
    TARGET="$(record to)"
    if ((!RECOVER)); then
        human "an earlier run stopped part-way through updating ${CURRENT:-?} to ${TARGET:-?}, so the stack may be running a release that was never verified. Run with --recover to roll back to ${CURRENT:-?}; or, once you have checked ${TARGET:-?} by hand, remove $IN_PROGRESS"
    fi
    CURRENT_COMMIT="$(record commit)"
    OLD_APP_PIN="$(record MAILVEC_IMAGE)"
    OLD_MBSYNC_PIN="$(record MAILVEC_MBSYNC_IMAGE)"
    [[ "$CURRENT" =~ $RELEASE_RE && "$TARGET" =~ $RELEASE_RE && "$CURRENT_COMMIT" =~ ^[0-9a-f]{40}([0-9a-f]{24})?$ \
        && "$OLD_APP_PIN" =~ $PIN_RE_APP && "$OLD_MBSYNC_PIN" =~ $PIN_RE_MBSYNC \
        && -f "$IN_PROGRESS/before-state" && -f "$IN_PROGRESS/before-fails" ]] \
        || human "$IN_PROGRESS/record is not a record this script wrote; restore by hand"
    BEFORE_STATE="$(<"$IN_PROGRESS/before-state")"
    BEFORE_FAILS="$(<"$IN_PROGRESS/before-fails")"
    log "recovering: rolling back the unfinished update of $CURRENT to $TARGET"
    trap on_signal TERM INT HUP
    rollback
fi
if ((RECOVER)); then
    log "no unfinished update to recover"
    exit 0
fi

# --- What is running now -----------------------------------------------------

# .env must be a plain file: the pins are rewritten by a rename, which would
# replace a symlink rather than write through it (and break a hard link).
[[ ! -L .env ]] || human ".env is a symlink; this script rewrites .env in place and will not replace the link"
[[ "$(stat -c %h .env)" == 1 ]] || human ".env has other hard links; this script rewrites .env by a rename, which would break them"

# Exactly one unquoted line each, NAME=REF:vX.Y.Z[@sha256:...], and nothing
# compose would read in its place: an `export NAME=` or indented line (the
# last assignment wins in compose's .env) or the variable in this process's
# environment (which beats .env). Anything else is a layout this script would
# have to guess about, so it does not.
read_pin() {
    local name="$1" pattern="$2" lines any value
    [[ -z "${!name+set}" ]] || human "$name is set in this script's environment, which overrides .env for compose; unset it"
    lines="$(grep -c "^${name}=" .env || true)"
    any="$(grep -cE "^[[:space:]]*(export[[:space:]]+)?${name}[[:space:]]*=" .env || true)"
    [[ "$lines" == 1 && "$any" == 1 ]] || human ".env must set $name exactly once, as $name=... at the start of a line (found $any assignments)"
    value="$(sed -n "s/^${name}=//p" .env)"
    [[ "$value" =~ $pattern ]] || human "$name in .env is not IMAGE:vX.Y.Z[@sha256:...] for the expected image (found '$value')"
    printf '%s\n' "$value"
}
OLD_APP_PIN="$(read_pin MAILVEC_IMAGE "$PIN_RE_APP")"
OLD_MBSYNC_PIN="$(read_pin MAILVEC_MBSYNC_IMAGE "$PIN_RE_MBSYNC")"
CURRENT="${OLD_APP_PIN#"$APP_IMAGE":}"; CURRENT="${CURRENT%@*}"
mbsync_tag="${OLD_MBSYNC_PIN#"$MBSYNC_IMAGE":}"; mbsync_tag="${mbsync_tag%@*}"
[[ "$CURRENT" == "$mbsync_tag" ]] || human ".env pins two releases: mailvec $CURRENT, mailvec-mbsync $mbsync_tag"

# Tracked files only: .env, data, mail and the rest are untracked by design.
[[ -z "$(git status --porcelain --untracked-files=no)" ]] \
    || human "the clone has uncommitted changes to tracked files; this script deploys a tag's files exactly ('git status' shows them)"

# Refs are fully qualified throughout: a bare vX.Y.Z or main can be shadowed
# by a branch or tag of that name. Tags are fetched without '+', so a tag
# that moved since it was last fetched fails the fetch instead of updating;
# --prune drops a release tag deleted at origin, so a retracted release seen
# once is never deployed later.
git fetch --quiet --prune --no-tags origin \
    '+refs/heads/main:refs/remotes/origin/main' 'refs/tags/v*:refs/tags/v*' \
    || fail "git fetch failed (a release tag that moved also fails here)"

commit_of() { git rev-parse --verify --quiet "refs/tags/$1^{commit}"; }

CURRENT_COMMIT="$(commit_of "$CURRENT")" || human "the running release $CURRENT has no tag in this clone (or no longer has one at origin)"
HEAD_COMMIT="$(git rev-parse --verify HEAD)"
[[ "$HEAD_COMMIT" == "$CURRENT_COMMIT" ]] \
    || human "the clone is at $(git describe --tags --always HEAD), not the running $CURRENT; check it out (git checkout --detach refs/tags/$CURRENT) after confirming nothing else depends on it"

# --- Which release -----------------------------------------------------------

semver() { local v="${1#v}"; IFS=. read -r MAJ MIN PAT <<<"$v"; }
semver "$CURRENT"; CUR_MAJ=$MAJ; CUR_MIN=$MIN
newer() { # newer A B: is release A newer than B?
    local a b i; semver "$1"; a=("$MAJ" "$MIN" "$PAT"); semver "$2"; b=("$MAJ" "$MIN" "$PAT")
    for i in 0 1 2; do
        ((10#${a[i]} > 10#${b[i]})) && return 0
        ((10#${a[i]} < 10#${b[i]})) && return 1
    done
    return 1
}

RELEASES=()
while IFS= read -r tag; do
    [[ "$tag" =~ $RELEASE_RE ]] && newer "$tag" "$CURRENT" && RELEASES+=("$tag")
done < <(git for-each-ref --format='%(refname:strip=2)' 'refs/tags/v*')

PENDING=""
if ((EXPLICIT_TARGET)); then
    [[ "$TARGET" == "$CURRENT" ]] && { log "$CURRENT is already running"; exit 0; }
    newer "$TARGET" "$CURRENT" || human "--to $TARGET is not newer than the running $CURRENT; a downgrade is the manual runbook's job"
    commit_of "$TARGET" >/dev/null || fail "no tag $TARGET at origin"
else
    for tag in "${RELEASES[@]}"; do
        semver "$tag"
        if ((10#$MAJ == 10#$CUR_MAJ && (10#$MIN == 10#$CUR_MIN || ALLOW_MINOR))); then
            [[ -z "$TARGET" ]] || newer "$tag" "$TARGET" && TARGET="$tag"
        elif [[ -z "$PENDING" ]] || newer "$tag" "$PENDING"; then
            PENDING="$tag"
        fi
    done
    if [[ -z "$TARGET" ]]; then
        [[ -z "$PENDING" ]] || human "$PENDING is out and is not a patch of $CURRENT; review its notes and run with --to $PENDING"
        log "$CURRENT is the newest applicable release; nothing to do"
        exit 0
    fi
    [[ -z "$PENDING" ]] || log "note: $PENDING is also out and is not a patch of $CURRENT; it needs a person after this"
    # A release that failed its checks here and was rolled back would fail
    # again the same way, with a backup, a deploy and an outage each time.
    if [[ -e "$STATE_DIR/failed/$TARGET" ]]; then
        human "$TARGET failed its checks here on $(<"$STATE_DIR/failed/$TARGET") and was rolled back; it is not retried automatically. Run with --to $TARGET to retry it"
    fi
fi

TARGET_COMMIT="$(commit_of "$TARGET")"
log "update: $CURRENT ($CURRENT_COMMIT) -> $TARGET ($TARGET_COMMIT)"

# --- Is the release what it says it is ---------------------------------------

git merge-base --is-ancestor "$TARGET_COMMIT" refs/remotes/origin/main \
    || fail "$TARGET points at $TARGET_COMMIT, which is not on origin's main"
git merge-base --is-ancestor "$CURRENT_COMMIT" "$TARGET_COMMIT" \
    || fail "$TARGET does not descend from the running $CURRENT"

version="$(git show "$TARGET_COMMIT:Directory.Build.props" | sed -nE 's|.*<Version>([0-9]+\.[0-9]+\.[0-9]+)</Version>.*|\1|p')" \
    || fail "cannot read Directory.Build.props at $TARGET"
[[ "v$version" == "$TARGET" ]] || fail "$TARGET's Directory.Build.props says <Version>$version</Version>"

if ! git diff --quiet "$CURRENT_COMMIT" "$TARGET_COMMIT" -- schema/; then
    git diff --stat "$CURRENT_COMMIT" "$TARGET_COMMIT" -- schema/ >&2
    human "$TARGET changes schema/; a migration needs a preserved pre-migration database and the manual runbook"
fi

changed="$(git diff --stat "$CURRENT_COMMIT" "$TARGET_COMMIT" -- 'compose*.yml' .env.example)"
[[ -z "$changed" ]] || { log "compose files and .env.example change in $TARGET (applied with the tag's files):"; printf '%s\n' "$changed"; }

# Resolve once, verify that digest, and never read the tag again.
verify_image() {
    local image="$1" title="$2" digest labels
    digest="$(docker buildx imagetools inspect "$image:$TARGET" --format '{{json .Manifest.Digest}}' | tr -d '"')" \
        || fail "cannot resolve $image:$TARGET"
    [[ "$digest" =~ $DIGEST_RE ]] || fail "$image:$TARGET resolved to '$digest', not a digest"
    gh_run attestation verify "oci://$image@$digest" \
        --repo "$REPO" \
        --cert-identity "$SIGNER" \
        --source-ref refs/heads/main \
        --deny-self-hosted-runners \
        --limit 1000 >/dev/null \
        || fail "$image@$digest has no attestation from publish-images.yml on main of $REPO"
    labels="$(docker buildx imagetools inspect "$image@$digest" --format '{{json .Image}}' \
        | jq -r 'if has("config") then [.] else [to_entries[] | select(.key | startswith("unknown") | not) | .value] end
                 | .[] | (.config.Labels["org.opencontainers.image.revision"] // "none") + " " + (.config.Labels["org.opencontainers.image.title"] // "none")')" \
        || fail "cannot read the labels of $image@$digest"
    if [[ "$(grep -c . <<<"$labels")" != 2 ]] || grep -vqx "$TARGET_COMMIT $title" <<<"$labels"; then
        fail "$image@$digest is not $TARGET's $title image (want '$TARGET_COMMIT $title' on both platforms; labels: $(tr '\n' ';' <<<"$labels"))"
    fi
    log "verified $image:$TARGET = $digest" >&2
    printf '%s\n' "$digest"
}
APP_DIGEST="$(verify_image "$APP_IMAGE" mailvec)"
MBSYNC_DIGEST="$(verify_image "$MBSYNC_IMAGE" mailvec-mbsync)"
NEW_APP_PIN="$APP_IMAGE:$TARGET@$APP_DIGEST"
NEW_MBSYNC_PIN="$MBSYNC_IMAGE:$TARGET@$MBSYNC_DIGEST"

if ((!APPLY)); then
    log "would deploy $NEW_APP_PIN and $NEW_MBSYNC_PIN (run with --apply)"
    exit 3
fi

# --- The state to compare against ----------------------------------------------

for image in "$APP_IMAGE@$APP_DIGEST" "$MBSYNC_IMAGE@$MBSYNC_DIGEST"; do
    docker pull --quiet "$image" >/dev/null || fail "cannot pull $image"
done

BEFORE_STATE="$(services_state)" || fail "cannot read the stack's state"
[[ -n "$BEFORE_STATE" ]] || human "no containers in this stack; start it once by hand first"
BEFORE_FAILS="$(doctor_failures)" || human "doctor cannot run in the mcp container before the update; fix the stack first"
[[ -z "$BEFORE_FAILS" ]] || log "doctor already fails before the update (these will not count against it): $(tr '\n' ' ' <<<"$BEFORE_FAILS")"

if [[ -n "$BACKUP_CMD" ]]; then
    # Not logged: a command line can carry a secret, and this goes to the
    # journal. The lock descriptor is closed for it, so anything it leaves
    # running in the background cannot hold the lock after this run ends.
    log "running the backup command"
    sh -c "$BACKUP_CMD" 9>&- || fail "the backup command failed; nothing was changed"
fi

# --- The update ------------------------------------------------------------------

# The in-progress record holds the two pins and the commit to go back to, and
# the state the checks compare against; never .env itself, which holds
# credentials (a copy of it is a copy of them). It is written whole, by one
# rename, before the first change.
staging="$(mktemp -d "$STATE_DIR/.in-progress.XXXXXX")" || fail "cannot write the in-progress record"
if ! { printf 'from=%s\nto=%s\ncommit=%s\nMAILVEC_IMAGE=%s\nMAILVEC_MBSYNC_IMAGE=%s\n' \
        "$CURRENT" "$TARGET" "$CURRENT_COMMIT" "$OLD_APP_PIN" "$OLD_MBSYNC_PIN" >"$staging/record" \
    && printf '%s\n' "$BEFORE_STATE" >"$staging/before-state" \
    && printf '%s\n' "$BEFORE_FAILS" >"$staging/before-fails" \
    && sync -- "$staging/record" "$staging/before-state" "$staging/before-fails" \
    && mv "$staging" "$IN_PROGRESS"; }; then
    rm -rf "$staging"
    fail "cannot write the in-progress record"
fi
log "in-progress record: $IN_PROGRESS"
trap on_signal TERM INT HUP

log "deploying $TARGET"
if deploy "$TARGET_COMMIT" "$NEW_APP_PIN" "$NEW_MBSYNC_PIN" pull && check "$NEW_APP_PIN" "$NEW_MBSYNC_PIN"; then
    finish deployed
    trap - TERM INT HUP
    rm -f "$STATE_DIR/failed/$TARGET"
    log "deployed and verified $TARGET: $NEW_APP_PIN, $NEW_MBSYNC_PIN"
    exit 0
fi
log "$TARGET did not verify" >&2
rollback

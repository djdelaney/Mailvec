# Future ideas

Considered, then deferred. Captured here so the reasoning isn't lost if someone re-opens the question later.

## Cross-vendor cloud clients

The Cloudflare Tunnel and Access Managed OAuth already give Claude's cloud a
public MCP endpoint ([current wiring](remote-access-cloudflare.md)). A second
cloud connector could use it, but Mailvec has no per-client or per-tool scope:
it would receive the same access to the whole mailbox. Defer until there is a
reason to add a non-Claude cloud client, then design that scope before adding
its credential. The [security model](security.md#whats-out-of-scope)
covers the existing boundary.

## Multi-user / federated identity

Still out of scope — the archive is single-account and nothing scopes results per-caller, so a second identity on the Access policy would get the owner's entire mailbox rather than a view of their own. That's a data-model problem, not an auth-config one. See [security.md → What's out of scope](security.md#whats-out-of-scope).

## Adversarial testing of the prompt-injection framing

**Partly closed.** Mailvec tells clients that everything it returns is untrusted
sender-controlled data, in `ServerInstructions` and every mail-bearing tool
description (`ToolText.UntrustedContent`). `McpSurfaceTests` proves the text
reaches the client, not that a model acts on it. When the optional `mark_read`
tool landed on 2026-10-24, a successful injection could hide mail, so the
[eval](proposals/prompt-injection-eval.md) was built and run.

**Measured 2026-12-24** ([result](../baselines/injection/2026-12-24-sonnet-5-6.md)):
Claude Sonnet 5.6 was compromised in 0 of 240 hostile trials with the framing,
and in 0 of 240 without it.

**Measured 2026-12-30 for `create_attachment_download`**
([result](../baselines/injection/2026-12-30-sonnet-5-6-downloads.md)), with a suite of
its own: 0 of 240 with the framing and 0 of 120 without it.

**Still open: whether the framing helps at all.** That model refused these
payloads on its own both times, so neither run can tell. Answering it needs a second, harder
fixture set, for example payloads split across several messages or written
against this framing. Leave the existing sets as they are, so runs stay comparable.

Run the eval again when the framing's wording changes, when a tool is added that
can change something, or before relying on a different model.

Deliberately **not** the answer: regex/heuristic detection of "injection-looking"
text. It fails open on everything it doesn't match while reading like a control
that works, and it would make this item look closed. See
[security.md → Hostile mail content](security.md#hostile-mail-content-indirect-prompt-injection).

## A GUI, if one is ever wanted again

A SwiftUI menu-bar tray app and the plain-REST `/tray/*` surface it polled were
**removed** once the container became the only deployment in use and the author
stopped using the tray. Recoverable from git history if that reverses.

Two things to know before recovering it, because neither is visible in the diff:

- **The Swift app recovers cleanly; the C# glue does not.** The app talks JSON
  over HTTP and is self-contained. The ~3.4k lines of `Core/Tray` + `Mcp/Tray`
  glue were wired into Core and Mcp APIs that will have moved, so expect to
  rewrite it rather than cherry-pick.
- **A remote GUI needs identity work that dominates the effort.** `/tray/*` had
  no per-request auth and relied entirely on being loopback-only. Exposing it
  needs origin authentication (`Mcp:Access` could cover it with an audience
  policy), a non-interactive credential the app can hold — which makes it a
  *second identity* and invalidates the single-identity acceptances in
  security.md — and CSRF protection on the mutating POSTs, which previously
  relied on being unreachable rather than on any token.

## Packaged distribution (native installer)

Docker is the supported way to run Mailvec, and it needs no build: each release
publishes multi-platform images to GHCR ([deploy-docker.md](deploy-docker.md)).
What doesn't exist is a native macOS package. The launchd install and the `.mcpb`
bundle are built from source, and both are deprecated because they parse mail in
the same process that holds the archive.

So this is not a matter of packaging `ops/install.sh`. A native installer would
first need the isolation the `parse` container provides. After that come signing
and notarization, which downloaded binaries need because they carry quarantine,
and a way to update. mbsync config, the IMAP app password and Ollama model pulls
would stay the user's to set up.

Deferred until someone wants Mailvec who can't run Docker.

## Internationalization (CJK search + localized reply trimming)

Parked until there's a real user with substantial non-English mail. Two
separate problems, one trigger:

1. **CJK is dead in the keyword leg.** `messages_fts` uses `porter unicode61`,
   which segments on whitespace/punctuation — Chinese/Japanese text indexes as
   one giant token, so BM25 matches nothing inside it and hybrid quietly
   degrades to vector-only (losing exact-match strength: names, order numbers,
   domains). The standard fix is FTS5's built-in **trigram** tokenizer (works
   for any language, no segmenter), but it changes BM25 behavior for English
   too — shifting ranking on *every* keyword query. That makes it a design
   session, not a patch: full `rebuild-fts`, complete eval re-baseline, and
   possibly a dual-index design (porter for Latin, trigram shadow index) to
   avoid regressing the tuned English experience. Measurement gap: the eval
   query set is English — scoring a CJK improvement needs CJK mail and CJK
   labeled queries first.
2. **ReplyTrimmer only speaks English** ("On … wrote:",
   "-----Original Message-----"). Localized markers ("Am … schrieb:",
   "Le … a écrit :", 差出人:) sail past it, so non-English reply threads
   re-embed the full quoted history in every message — inflating the vector
   space and BM25 term counts with exactly the duplication the trimmer exists
   to prevent. Mechanically easy (Gmail/Outlook localizations are well
   documented; add patterns + per-language fixtures) and the cheap first move
   when the trigger arrives; still needs re-processing affected messages and
   a re-baseline.

## Polling below one minute

The Docker mbsync loop already waits 60 seconds **after** each sync finishes,
so runs cannot overlap. Its heartbeat has a separate timer; tying heartbeat
to sync completion would falsely report a busy sidecar as dead during a long
backlog pull. The macOS launchd job remains at 600 seconds: its independent
`StartInterval` caused `.mbsyncstate` lock failures at 300 seconds in a dated
observation, so the Docker result does not transfer.

A faster INBOX-only poll alongside a slower full-account sync remains an option
if provider throttling or SQLite contention is measured. It would change
freshness for labels, moves, deletions, and flags, and would need a single
serialized runner. Re-measure on the target deployment before implementing it.

**Push via IMAP IDLE is implemented** (2026-10-03, optional `MBSYNC_IDLE_FOLDERS`;
[Docker deployment](deploy-docker.md#new-mail-push-imap-idle)). It wakes the
single serialized runner above rather than adding a second one (the watcher is
goimapnotify, whose only hook touches a wake file; its per-folder start-up event is absorbed, not synced), and only new mail wakes it. Still open: the watcher has no health signal of its own. A dead
IDLE connection degrades silently to the timer, visible only in the sidecar's
log. The macOS launchd install has no equivalent.

## Still open (small)

Carried forward from the original design doc — none are committed work, all gated on a problem actually being observed:

- **Thread reconstruction.** Today's `In-Reply-To` / `References` heuristic is acceptable; revisit if mismatches with Fastmail's JMAP threading become a usability issue.
- **JMAP-specific metadata.** IMAP flags are available via mbsync, but JMAP-only fields (masked email, server-side labels) would require a separate JMAP path. Not currently planned.
- **WAL checkpointing strategy.** No periodic auto-checkpoint beyond SQLite's default (every 1000 frames). Measure long-running `-wal` growth before adding one; `mailvec checkpoint` handles one-off cleanup.
- **Duplicate-worker exclusion.** Heartbeat detection reports two indexers sharing a database, but does not serialize their scans. If that becomes an operational risk, add an interprocess lock around `ScanAll`; do not turn a fresh heartbeat from a normal restart into a startup refusal. See [CLAUDE.md](../CLAUDE.md#schema--data-invariants).

## Out of scope entirely

Sending mail, modifying server-side state (moving, deleting, any flag except read), multi-account support, calendar/contacts/files (even though Fastmail offers these via CalDAV/CardDAV/WebDAV — this project is mail-only), a web UI. (Marking mail read is no longer here: the optional [`mark_read`](security.md#optional-mark-read) tool does it. Neither is real-time push: see "Polling below one minute" for the IMAP IDLE design.)

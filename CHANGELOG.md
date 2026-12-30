# Changelog

Built in phases. Each phase has a hard exit criterion and shipped standalone value before the next began.

## ✅ Phase 0 — Repo scaffold

Solution, projects, central package management, shared MSBuild settings, ops + schema folders, gitignore, README.

## ✅ Phase 1 — Ingest pipeline

A searchable local archive. **Exit criterion met:** point the indexer at a Maildir and `mailvec search "<query>"` returns BM25-ranked hits with snippets.

- Schema migration runner (`Mailvec.Core.Data.SchemaMigrator`) over an embedded `001_initial.sql`.
- MimeKit-based parser with fixture-driven tests (plain text, multipart, html-only, unicode headers, attachments).
- `MaildirScanner` — recursive full scan, soft-delete reconciliation, mbsync `new/`→`cur/` rename detection.
- `MaildirWatcher` — debounced `FileSystemWatcher` with `tmp/` filtering.
- `MessageIngestService` — `BackgroundService` that runs an initial scan, then reacts to watcher pulses + a periodic safety-net rescan.
- FTS5 with BM25 ordering and bracketed snippets.
- `mailvec status | search | rebuild-fts` CLI.

## ✅ Phase 2 — Semantic layer

Adds locally-generated embeddings and hybrid (FTS + vector) search. **Exit criterion met:** semantic + hybrid search return chunk-level results from sqlite-vec; behaviour validated against hand-injected vectors in tests. Real-world quality validation is on you once you have an embedded archive.

- `OllamaClient` — typed `HttpClient` against `POST /api/embed` with `Microsoft.Extensions.Http.Resilience` retry/circuit-breaker.
- `ChunkingService` — paragraph-aware splitter (~4 chars/token heuristic) with configurable size + overlap; hard-splits unbroken blocks.
- `ChunkRepository` — atomic chunk + vector writes (so a message is never half-embedded).
- `EmbeddingWorker` — `BackgroundService` that polls `messages WHERE embedded_at IS NULL`, prepends subject to body, batches Ollama calls, and refuses to start if `metadata.embedding_model` disagrees with config.
- `VectorSearchService` — sqlite-vec `MATCH/k` query, returns one row per message (best-matching chunk), filters soft-deleted.
- `HybridSearchService` — Reciprocal Rank Fusion (k=60) over BM25 + vector legs.
- CLI: `search --semantic`, `search --hybrid`, `reindex --all | --folder=NAME`. `status` now surfaces embedding coverage, chunk count, and schema/config model mismatches.

## ✅ Phase 3 — MCP exposure

Wires the archive up to Claude. **Exit criterion met.**

- `Mailvec.Mcp` runs in two transports sharing the same Core wiring:
  - **HTTP** (default) on `127.0.0.1:3333` for Claude Code and the smoke tests.
  - **stdio** (`--stdio` flag) for Claude Desktop, packaged as an `.mcpb` bundle (see [docs/clients/claude-desktop.md](docs/clients/claude-desktop.md)).
- Tools: `search_emails` (keyword / semantic / hybrid with folder/date/sender filters), `get_email`, `get_thread`, `list_folders`, `get_attachment` *(later renamed `view_attachment` — the name [docs/attachments.md](docs/attachments.md) documents it under)*. The original 6-tool design merged to 4 search/fetch tools — `recent_emails` is `search_emails` with `query` omitted, and `find_by_sender` is `search_emails` with `fromExact` — plus `get_attachment` added later for attachment delivery.
- Hybrid search reused from Phase 2.
- Attachment **filename** indexing: filenames are stored in the `attachments` table and surfaced through FTS5 (so a query like `"mortgage statement"` matches an email whose only mention is in `mortgage_statement_2024.pdf`). Per-attachment metadata (filename, content type, size, partIndex) is returned by `get_email`. Attachment **content** indexing landed in Phase 4.5 below.

## ✅ Phase 4 — Operationalization

Makes the system survive reboots unattended. **Exit criterion met:** rebooted, all four agents (mbsync + indexer + embedder + MCP) came back without intervention; `/health` returns 200 and `mailvec status` shows the pipeline still progressing.

- ✅ launchd plist templates in [`ops/launchd/`](ops/launchd/) for mbsync + indexer + embedder + MCP HTTP server, with placeholders that `install.sh` substitutes at install time. *(Historical note: the config-as-`EnvironmentVariables` scheme described here — `__DB_PATH__`, `__MAILDIR_ROOT__`, `__OLLAMA_URL__`, `__FASTMAIL_ACCOUNT_ID__` in the plists — was superseded by the shared `~/Library/Application Support/Mailvec/appsettings.Local.json`; the current templates carry only `__DOTNET__`, `__INSTALL_PREFIX__`, `__LOG_DIR__` and the mbsync paths. See "Configuration" in CLAUDE.md.)*
- ✅ [`ops/install.sh`](ops/install.sh) — preflights `dotnet`/`mbsync`/`vec0.dylib`, prompts for the site-specific values, `dotnet publish`-es indexer/embedder/mcp into per-service subdirs under `~/.local/share/mailvec/`, boots out any existing agents (idempotent), renders the plists, `launchctl bootstrap`s them, and polls `/health` for up to 15 s. `--uninstall` reverses all of that while preserving the published binaries, the database, and the logs.
- ✅ `/health` endpoint on the MCP server — `GET /health` returns DB / embedding / Ollama status (200 healthy, 503 degraded). HTTP-mode only; stdio sees failures via the MCP `initialize` handshake.
- ✅ Log rotation — handled in-process by Serilog. The three .NET services write rolling daily files to `~/Library/Logs/Mailvec/mailvec-<service>-<YYYYMMDD>.log` (10 MB per-file cap, 14 files retained). Wiring lives in [src/Mailvec.Core/Logging/SerilogSetup.cs](src/Mailvec.Core/Logging/SerilogSetup.cs); the launchd plist sets `MAILVEC_LAUNCHD=1` to suppress the Console sink in production. mbsync (the only non-.NET service) writes to small launchd-captured files that don't need rotation.
- ✅ `mailvec status` surfaces message count, embedding coverage, schema/config model match.

**Exit criterion:** reboot the Mac mini; everything comes back without intervention.

## ✅ Phase 4.5 — Attachment content indexing

Extends keyword + semantic + hybrid search to the *contents* of attached documents, not just their filenames. **Exit criterion met:** a query that only appears in the body of an attached PDF / DOCX returns the parent email, and the result identifies which attachment drove the hit.

- Schema v4: `attachments.extracted_text` / `extracted_at` / `extraction_status` hold the recovered plain text; `chunks.source` ('body' | 'attachment') + `chunks.attachment_id` let search results trace back to a specific document. In-place migrations live in [`schema/migrations/004_attachment_text.sql`](schema/migrations/004_attachment_text.sql) and [`schema/migrations/005_attachment_text_fts.sql`](schema/migrations/005_attachment_text_fts.sql); v3→v4 backfill via `mailvec extract-attachments` (re-walks `.eml` files, populates `extracted_text` in place, clears chunks for affected messages so the embedder regenerates with attachment content).
- Pure-managed extractors: PDF via `PdfPig`, DOCX via `DocumentFormat.OpenXml`, plain text inline. No native deps, no shell-out, no OCR. Scanned PDFs come back as `extraction_status='no_text'` and are intentionally not retried.
- The embedder stitches body + per-attachment chunks into one chunk stream per message; vector search dedups to one row per message and surfaces `matchedAttachment { partIndex, fileName }` when the winning chunk came from a document — exactly the inputs `get_attachment` needs.
- FTS5 column `attachment_text` carries the extracted text alongside `body_text`, so keyword and hybrid searches surface document-content hits without any extra wiring.
- Read-side delivery beyond `get_attachment`'s file-on-disk: `get_attachment_text` returns the stored `extracted_text` inline (pure DB read — works over a remote connection, the universal "what does this say" path), and `get_attachment_page_image` renders a PDF page to JPEG via PDFtoImage/PDFium (the one binary type every client renders; covers tables/forms/signatures and scanned PDFs that have no text layer). The renderer caps the long edge at ~1536px and encodes JPEG q85. PDFium is the only native dep in the read path besides sqlite-vec, referenced at this point solely by `Mailvec.Mcp` (the embedder's OCR pass later added a second reference) — see [`ops/UPGRADING.md`](ops/UPGRADING.md).

## ✅ Deployment — homelab containers + public OAuth-gated MCP

Moves the pipeline off the Mac and onto a Proxmox homelab Docker VM, then exposes MCP to the internet so non-local clients (the driver: **Claude iOS**) can reach it. **Exit criterion met:** every Claude surface — Code, Desktop, iOS, claude.ai — searches the archive through one OAuth-gated remote connector, with nothing depending on the Mac being online.

- **One image, four binaries** ([`Dockerfile`](Dockerfile)) + a compose stack ([`compose.yml`](compose.yml)) with Ollama external on a GPU VM. `TARGETARCH`→RID mapping builds the amd64 image from Apple Silicon; `vec0.so` is fetched inside the build. Prebuilt images publish to GHCR on green-main and on `v*` tags; production pins a `v*` tag (never pruned, unlike `sha-`). See [`docs/deploy-docker.md`](docs/deploy-docker.md).
- **Seeded by snapshot, not rebuild.** A checkpointed `ops/export-db.sh` copy of the Mac archive dropped at the bind mount — bit-identical embedding model/dimensions, so nothing re-embedded. `MAILVEC_REQUIRE_SEEDED_DB=1` makes the entrypoint refuse to start against a missing/empty archive, since `SchemaMigrator` would otherwise silently create a healthy-looking empty one. Eval parity against the baseline confirmed no ranking drift from the .NET-on-Linux swap.
- **Public access: Cloudflare Tunnel → Cloudflare Access self-hosted app with Managed OAuth.** Forced by a hard constraint — connectors are called from *Anthropic's cloud* (`160.79.104.0/21`, IPv4-only), not the phone, so Tailscale/LAN/loopback could never serve iOS. No inbound ports; the sidecar dials out. See [`docs/remote-access-cloudflare.md`](docs/remote-access-cloudflare.md).
- **The unblocker was a redirect-URI allowlist.** Zero Trust rejected claude.ai's dynamic client registration with `400 invalid_client_metadata` until `https://claude.ai/api/mcp/auth_callback` was allowlisted. This had previously read as a discovery-metadata problem and stalled the whole plan. The MCP Server Portal and the Worker + `workers-oauth-provider` fallback both turned out to be unnecessary — and skipping the portal also sidestepped its Code Mode default, which would have collapsed the locked tool surface into one code-execution tool.
- **`Mcp:DisabledTools`** ([`ToolSurface.Resolve`](src/Mailvec.Mcp/)) lands as a per-deployment tool-surface trim — unknown names fail startup rather than silently leaving a tool exposed. Currently **unused** in the homelab: the native-parser tools stay exposed as a documented accepted risk with explicit invalidating conditions ([`docs/security.md`](docs/security.md)).
- **`TrayExposureGuard` makes one combination unrepresentable.** `Mcp:EnableTrayEndpoints` defaults true (right for the launchd/loopback install) and the container image bakes it false — but a default only protects until something overrides it, and this failure is silent in the worst way: an `appsettings.Local.json`, a compose `environment:` line, a hand-rolled image or a stray env var re-enables `/tray/*` and the server starts and serves perfectly happily, publishing full message bodies, the folder map, full-text search and the IMAP account with no authentication, plus mutating POSTs. So the server now **refuses to start** when the tray is enabled on anything but a loopback-only deployment, naming the knob to change. Same reasoning as `Mcp:DisabledTools` rejecting an unknown tool name rather than silently leaving it exposed. The trigger is a non-loopback **bind address** (or a non-loopback `AllowedHosts` entry), deliberately *not* "is a public hostname configured" — HostGuard always admits the loopback Host names, so a `0.0.0.0` bind with an empty AllowedHosts is still reachable by anything that can route to the port, which is the shape a hostname check would miss.
- **The security model changed shape**, from "single-user, single-Mac; unreachable from outside" to a two-layer boundary (Access identity gate outside, compose network inside). `docs/security.md` was rewritten rather than patched — several accepted risks had rested on "everything is local."
- **`HostGuard`** becomes load-bearing for the tunnel: cloudflared forwards the public `Host` header, so `MCP_PUBLIC_HOSTNAME` must be allowlisted or every tunnelled request 403s. It is *not* an auth boundary.
- **The Mac pipeline was decommissioned** (2026-07-16) once parity held — agents and plists removed via `ops/install.sh --uninstall`, mbsync included, so nothing re-bootstraps at login. The Mac becomes the dev machine and its archive a **frozen corpus** (~80k messages, fully embedded) against which the ~70 labeled eval queries still resolve — which is the whole point: ranking work needs a corpus that doesn't move under the baseline. See [`docs/contributing/local-dev-dataset.md`](docs/contributing/local-dev-dataset.md).

## ✅ Security audit follow-up — hostile-content framing, response bounds, supply-chain pins

A security review of the deployed stack produced a fix list; this covers the tranche that stands on its own without a product-shape decision. Roughly half the review's weight assumed a **public multi-user** service and was set aside rather than actioned — Mailvec is single-owner by design and `docs/security.md` already records multi-tenant isolation as out of scope, so a tenant-aware schema retrofit is a product change, not a fix.

- **Mail is framed as untrusted data on the wire.** `ServerInstructions` plus every mail-bearing tool description (`ToolText.UntrustedContent`) classify returned mail as sender-controlled and never instruction — including text read off rendered PDF pages and inlined images, where the payload is pixels. The load-bearing sentence is the one no tool description could carry: **read-only bounds Mailvec, not the agent**, so outward actions whose target or justification came out of the mailbox need explicit confirmation. Previously the only framing was "the surface is read-only", which describes Mailvec's own reach and says nothing about the Slack/browser/filesystem tools sharing the session. Free text, so `McpSurfaceTests` pins it at the wire. It is **framing, not enforcement** — see `docs/security.md` on why regex "injection detection" isn't a substitute.
- **Tool annotations** (`ReadOnly = true`, `OpenWorld = false` on all seven) give clients the machine-readable form. The test exists mainly to fire the day a mutating tool is added and the annotation isn't reconsidered.
- **`get_thread` is bounded.** Every other mail-bearing tool takes its bound as an argument (`SearchMaxLimit`, `maxChars`); a thread's size is chosen by whoever replied to it. Now capped by `Mcp:ThreadMaxMessages` (100) and an aggregate `Mcp:ThreadMaxBodyChars` (200k) budget under `includeBodies`. Truncation is **reported** (`truncated`, `totalCount`, per-entry `bodyTruncated`) — silent truncation is the worse failure, since the model summarises half a thread as if it saw all of it. `count` keeps meaning "entries in `messages`".
- **PDF render failures no longer echo the parser's message.** PDFium's exception text is derived from attacker-chosen bytes; returning it gave a remote caller an oracle on how their input landed in the native parser while telling a legitimate caller nothing actionable. Stable text out, detail to the log.
- **Executable supply-chain inputs are pinned.** sqlite-vec by SHA-256 per version+RID, verified before `tar` runs and fail-closed on an unrecorded version (it's loaded into every process via SQLite's extension API — code execution by design); cloudflared by image digest, off `:latest`; GitHub Actions by full commit SHA. Dependabot gains the `docker` ecosystem so the digest pins get refreshed — **a pin with nothing bumping it just trades supply-chain risk for an unpatched CVE.**

- **The origin can validate the Access assertion itself** (`Mcp:Access`, off by default — [`AccessAuth.cs`](src/Mailvec.Mcp/AccessAuth.cs)). Signature against the team's JWKS, issuer, `exp`/`nbf`, and audience — coarse at the scheme, then narrowed per endpoint. Three things this buys that the edge gate alone doesn't: the Access policy is Cloudflare dashboard state, unversioned and untested, so this makes the origin's half checkable in CI; **it turns the `/up` monitoring split from a promise into a control** (a token minted for the path-scoped monitoring app is rejected at the origin on `/` and `/health` regardless of what the Access policy says — the very thing `docs/security.md` conceded was "a requirement to verify, never a property to assume"); and it survives the most dangerous config change in the stack, publishing the mcp `ports:` mapping, which today hands the LAN the whole mailbox.

  Explicitly **not** trusted: `Cf-Access-Authenticated-User-Email` on its own (forgeable by anything that can reach the origin), and the `Authorization` header (on a claude.ai connector request that's the connector's own OAuth token — JwtBearer's default fallback to it is suppressed, and a mutation test proves that one line is load-bearing). Loopback is exempt so the compose healthcheck and `mailvec doctor` keep working; cloudflared and every sibling arrive over the compose network with a real address and are never exempt.

  **Off by default is not the gap it looks like.** The loopback/launchd install has no Cloudflare in front of it and no assertion on any request. Fail-closed here means *once configured, never silently degrade to allowing*: a half configuration refuses to start naming the missing knob, a monitoring audience equal to the owner's refuses to start, a JWKS that yields no keys refuses to start, and a non-loopback bind with validation off warns every boot. Enabling it needs a team domain and an AUD tag that only the operator has — procedure and verification curls in [`docs/remote-access-cloudflare.md`](docs/remote-access-cloudflare.md).

  Landed with a lesson worth keeping: the first cut read `Mcp:Access` from the builder-time config snapshot and shipped **completely inert**, with every negative test passing because nothing was enforcing anything. The repo already documented that hazard for `EnableTrayEndpoints`; it now has a CLAUDE.md rule of its own.

  **And then it shipped broken a second time, the same way.** v0.2.0 derived the signing-key URL as an OIDC discovery document, `<team-domain>/cdn-cgi/access/.well-known/openid-configuration` — a path Cloudflare Access does not serve, 404 on every team domain. Enabling the feature took the deployment fully dark: seven monitors and every Claude surface at once. Nothing said so. `JsonWebTokenHandler` catches a metadata-retrieval failure, logs IDX10261 to `IdentityModelEventSource` (an EventSource, so Serilog never sees it), and proceeds with zero keys, so the origin logged "validation ENABLED", passed its healthcheck (loopback is exempt), and 401'd every real request with `IDX10500` having logged no retrieval attempt at all. All 17 negative tests passed throughout — **a server that authenticates nobody refuses bad tokens perfectly.** Fixed by fetching the JWKS directly (`AccessCertsRetriever`, keeping `ConfigurationManager`'s caching/refresh/backoff) and by fetching it **at startup**: the URL and the obtained `kid`s are logged, and no keys is a refusal to boot. The blind spot was structural — `AccessAuthTests` injects keys via `StaticConfigurationManager` on the reasoning that the fetch is "the framework's job", but the *URL* is our configuration and it was wrong. `AccessSigningKeyTests` covers the retrieval path; reverting the URL fails four of them.

- **`/health` is loopback-only** (`Mcp:RestrictHealthToLoopback`, default true). It discloses the archive path, corpus counts, embedding model identity and the internal Ollama LAN address — `/up` exists precisely so nothing external needs any of that, which only held while `/health` wasn't forwarded. Every documented consumer is already loopback (compose healthcheck, `mailvec doctor`, the tray), so the restriction costs nothing. 404 rather than 403, matching how the tunnel treats `/tray/`; an endpoint filter rather than a check in the handler, so a refused caller can't use it to make Ollama pings. The matching tunnel rule is documented in `docs/remote-access-cloudflare.md` as a **pending operator action** — it's dashboard state, so no commit can apply it, and the origin restriction is the load-bearing half anyway.
- **Supply chain, second pass.** Dockerfile bases pinned by digest; CI now **fails** on any known-vulnerable NuGet package (transitive included — that's where they land), closing the window between Dependabot's weekly runs; published images carry SLSA provenance and an SBOM. Recorded alongside them, in `docs/security.md`, is the standing condition the pins depend on: **if Dependabot's `docker` ecosystem is ever removed, revert the bases to tags** — a digest pin with nothing bumping it trades a supply-chain risk for an unpatched-CVE one, and `dotnet/aspnet`'s moving tag is how .NET servicing patches arrive.

Deliberately **not** done, and now recorded as decisions rather than open TODOs: container image scanning and publish-approval gates (compliance artifacts with no reader on a single-owner homelab); retention / deletion / consent / breach-response policy and per-tenant encryption (presuppose data subjects other than the operator); an external penetration test (disproportionate for one mailbox behind Access — it would report what's already known). Genuinely still open: rate limiting and per-principal concurrency limits; parser/OCR isolation into a non-root sandboxed worker; non-root UIDs and network segmentation in compose; and — the one worth flagging — **an adversarial test of the prompt-injection framing against a real model.** `McpSurfaceTests` asserts the framing text reaches the client; nothing yet tests whether a model *acts* on it, so a crafted message that chained into another connector would pass every test in this repo. Tracked with its design and un-defer triggers in [`docs/future-ideas.md`](docs/future-ideas.md#adversarial-testing-of-the-prompt-injection-framing).

## ✅ Tray retirement — the GUI and its REST surface removed

The SwiftUI menu-bar app and the plain-REST `/tray/*` surface it polled are gone. Entries above this line describe them in the present tense; they are history now, not live state.

**Why.** The container became the only deployment in use and the author stopped using the tray. Its last functional change was 2026-07-09, when the Docker migration landed — every commit touching it since had been a version bump. It was ~5.0k lines of Swift plus ~3.4k of C# glue and tests, a dedicated `macos-latest` CI job on every PR (XcodeGen + xcodebuild, billing at 10× Linux), a third version carrier in `ops/release.sh`, and a standing "your mailbox is on the internet" failure mode that `TrayExposureGuard` existed solely to make unrepresentable — all serving zero users.

- **The mail-bearing surface is now the MCP endpoint alone**, gated by Cloudflare Access. `Mcp:EnableTrayEndpoints` and `TrayExposureGuard` are deleted, not merely defaulted off: the routes don't exist in any build, so there's no configuration that can publish them. The tunnel's `/tray/` 404 ingress rule is unversioned dashboard state and may still be present — it is vestigial, and `docs/remote-access-cloudflare.md` says so rather than counting it as a barrier.
- **`HostGuard` keeps its job and gained `IsLoopbackBind`** (moved off the deleted guard, still used by the origin-authentication warning). Its rationale is re-pointed at the real remaining prize: stateless Streamable HTTP takes a bare POST with no handshake, so one rebound-browser request runs `search_emails` and reads mail out of the response.
- **`MbsyncErrorTail` was salvaged** into `Mailvec.Core.Health` — `mailvec doctor` uses it, and it long predated being surfaced in a tray tile.
- **Two rationales were re-anchored rather than deleted**, because the bounds they justify are still correct: the 5 s Ollama ping and the 5 s doctor probe were both documented as "the tray polls /health every 5 s". The live constraint is the compose healthcheck's **10 s timeout** — a stricter and more consequential one, since exceeding it marks the container unhealthy instead of merely overlapping a poll.
- **One capability was genuinely lost:** `POST /tray/warm` pre-pulled the vector cache on search-pane open, so the first search after idle landed warm. Nothing in the MCP path has the "user is about to search" signal that made it work. `docs/contributing/search-performance.md` records the ~1 s cold penalty as unmitigated rather than quietly dropping the section.

Recoverable from git history. `docs/future-ideas.md` notes what recovery actually costs — the Swift app is self-contained and comes back cleanly; the C# glue was wired into Core/Mcp APIs that will have moved.

## ✅ Pluggable embedding providers, phases 0–3 (2026-08-07..08)

Embeddings are now pluggable across two protocols (local Ollama, unchanged and still the default; an
OpenAI-compatible hosted transport with Fireworks/OpenAI/Baseten as
config-only profiles), and the database can prove which vector space it
holds. Schema v11 added the embedding-space identity (`embedding_space_id` +
canonical config hash over all four text transforms), enforced at every
write, per-poll in the embedder, transactionally mid-batch, and — after the
phase 0–2 review — at query time (`EmbeddingSpaceGuard` refuses semantic
search on any identity disagreement rather than serving plausible, invalid
rankings). Stability against a provider changing weights behind a stable
name is the decided hybrid: exact-tag artifact digests for Ollama, measured
behavioral sentinel fingerprints for hosted (threshold 0.999 against an
observed bit-stable baseline), with detected drift persisting a marker that
blocks reads AND writes until `switch-model --force`. Every landing was
gated on a bit-identical eval against the committed subset baseline
(`baselines/subset-ocr/`, corpus + binary provenance in its README).
Phases 4–6 followed on 2026-08-08: monitoring neutrality
(`embeddingProvider.ready` beside the alias), secret wiring
(`secrets/embedding_api_key`, the fastmail pattern), and the Fireworks
experiment itself — run on a database copy and REJECTED at the
pre-registered quality gate (semantic improved, hybrid regressed; the
archive stays on local mxbai, with the full hosted capability dormant
behind config and the negative result recorded in
`baselines/subset-ocr/README.md`). No release cut — the v11 migration
makes the eventual one a minor bump.

## ✅ Date-ordering index (schema v12, 2026-08-10)

`idx_messages_date_sort` — an expression index over `(date_sent IS NULL, datetime(date_sent) DESC)`, which is the shape the date-ordered queries actually need. `date_sent` mixes UTC `Z` and `+HH:mm` offsets, so those queries wrap it in `datetime()` for correct ordering, and no plain-column index can serve an expression: query-less browse, `dateFrom`/`dateTo` filters and `reocr` candidate selection were all full-scanning `messages`.

Measured on the 81,732-message dev corpus through the app's own SQLite build, browse of the newest 50 went from **215 ms to under a millisecond** (the plan loses its sort step entirely), and the date-filtered variant likewise. Write cost is ~24 µs per inserted row — 0.04% of a real `Upsert`, below noise — and nothing at all for the bulk re-queue paths, which don't assign `date_sent`. Index size 2.25 MiB.

Two shapes were measured and rejected, both of which look right: indexing `datetime(date_sent)` alone is **never used** by the planner (the `ORDER BY` leads with `date_sent IS NULL`), and omitting `DESC` is **43× worse than having no index at all** (SQLite adopts it and still sorts). Because both failures are silent — latency only, every test green — the clause lives in one place (`MessageRepository.BrowseOrderBy`) and `SchemaMigratorTests` asserts the *query plan* for that const rather than the index's existence; both mutations were verified to fail it. Accepted trade-offs, both measured: folder-filtered browse is ~36% slower, and `list_folders` (~490 ms, a membership-CTE cost) is unaffected by design. Full numbers and rationale: [`docs/contributing/search-performance.md`](docs/contributing/search-performance.md#date-ordering-index-measurement-2026-08-10).

## ✅ Archive-stats index (schema v13, 2026-08-10)

`idx_messages_archive_dates` — a **partial** expression index over `datetime(date_sent)` for the archive-wide oldest/latest bounds that `search_emails` returns in `archiveStats` on **every response**. Those read as single-key `ORDER BY datetime(date_sent) <dir> LIMIT 1` subqueries, which neither `idx_messages_date_sent` (plain column) nor v12's `idx_messages_date_sort` (leads with `date_sent IS NULL`) can serve, so the call was three full scans of `messages` plus two sorts: **176 ms → ~61 ms** measured on the 81,732-message corpus.

Found by a review of the v12 commit, which noticed the method's own doc comment asserting those bounds "use `idx_messages_date_sent` so they're cheap" — true of a literal `MIN/MAX` implementation replaced long before, and wrong ever since. The comment also recommended a partial index on `deleted_at` if it ever got hot; **measured, that recommendation makes the call slower** (~129 ms), because the planner then takes it for the date legs too and re-introduces the sorts. Both the stale claim and the bad advice are corrected in place.

The remaining `COUNT(*)` scan is left deliberately, for that reason — a short-TTL cache is the option that doesn't involve the planner. As with v12, the query lives in one place (`MessageRepository.ArchiveStatsSql`) and the test asserts the **plan**, here counting **exactly two** index uses so that widening the predicate fails just as narrowing it does; both directions were verified by mutation. Neighbouring plans (browse, `get_thread`, `FolderStats`) confirmed unchanged with both indexes present.

## ✅ Idle-scan write elimination (no schema change, 2026-08-26)

An idle indexer was writing **467 GB/day**. Every scan re-`Upsert`ed all 82,219 `sync_state` rows — one SQLite page per message, ~324 MB per cycle, once a minute — purely to restamp `last_seen_at` so the deletion pass wouldn't read live files as stale. That kept the WAL churning at 5.41 MB/s (measured from the indexer container's cgroup `io.stat`, two reads 600 s apart) and the checkpointer writing the 4.5 GB main file ~47 times a second. A no-change scan now writes **zero bytes**.

**The reported symptom was a red herring, and the counter caused it.** `upserted=82219` on every cycle did not mean the corpus was being re-parsed — `MaildirScanner.TryIngest`'s mtime+size fast path was working correctly and returned before `MessageParser` on every file, but it returned `IngestOutcome.Ok`, which the log line counted as an upsert. The quantity actually proportional to the corpus was the write volume, and the counter pointed away from it. `ScanResult` now separates `Upserted` (genuinely parsed and written) from `Unchanged` (fast-path skips), and the log line reports both.

**The fix is to stop expressing "still here" as a row write.** Liveness is a property of the walk, so the walk now records it: `MaildirScanner` collects the paths it enumerated into a set, and reconciliation asks `SyncStateRepository.EntriesNotObserved` for tracked paths that aren't in it — semantically identical to the `last_seen_at < scanStart` query it replaces ("tracked but not walked"), at no write cost. No new column, so no migration; `last_seen_at` keeps its name and now means *when the row was last written*, documented in the schema.

**The dangerous part was everything else reading that column.** Rename/duplicate-copy survival was `last_seen_at >= scanStart` (`FreshMessageIds` + `FreshPathForMessageId`); left alone, the first scan after this change would have read every renamed and every multi-folder message as absent and soft-deleted live mail. Both are replaced by `PathsForMessageId` intersected with the observed set. The fast path still writes in exactly two cases, both one-time convergence after a schema upgrade rather than per-scan work: a NULL file identity (pre-v9, which otherwise sits on the legacy `mtime <= last_seen_at` fallback forever now that `last_seen_at` is frozen) and a NULL or stale `folder` (pre-v8 — `sync_state` **is** the folder-membership table search reads).

Verified by measurement, not inspection: 3,000 messages, WAL truncated between scans, **1,141,272 bytes → 0**. Seven tests pin it, including an exact-zero WAL assertion (a budget is not safe when the multiplier is corpus-size × 1440 scans/day) and four covering deletion, rename and duplicate-copy detection *after several unchanged scans* — the state in which a naive version of this fix destroys mail. All three faithful mutations (restore the unconditional write; survivorship not established by the walk; stale set ignores the walk) were verified to fail them.

**Removing the write also removed what bounded the writer lock, which review caught before it shipped.** `ScanContext.Transaction` BEGINs on first touch, and Microsoft.Data.Sqlite issues `BEGIN IMMEDIATE` — so `TryIngest`'s per-file `sync_state` *read* was taking SQLite's single writer slot. Under the old code that was bounded by the fast path's own `NoteWrite`, which committed the batch every 1,000 rows; with unchanged files no longer writing, nothing committed and an idle scan held the writer lock across the entire walk while writing zero bytes — the embedder, OCR write-back, maintenance commands and MCP's startup migration all queued behind a scan that had nothing to say. Reads now go through a non-creating `CurrentTransaction`, and the fast path flushes on any file that needs no write so a run of convergence writes can't outlive itself. Both failure modes reproduce as tests (the probe took a minute to go red before the fix, 78 ms after), plus a third assertion — `LastScanTransactionsBegun` must be 0 on an unchanged scan — because prompt flushing hides a per-file BEGIN/COMMIT from both the lock probe and the WAL.

**Also explains the two scan schedules**, which are not what their names suggest. `Indexer:ScanIntervalSeconds` defaults to **300**, and its `PeriodicTimer` is anchored at process start — that is the 5-minute tick at a fixed `:11` past. The ~61 s cycle is mbsync: `ops/mbsyncrc.container.example` sets `SyncState *`, putting isync's `.mbsyncstate` **inside each Maildir folder**, i.e. inside the `FileSystemWatcher` root, so every `mbsync -a` rewrites a watched file and pulses a scan whether or not any mail moved — at `MBSYNC_INTERVAL_SECONDS` (default **60**, delay-after-completion, hence drifting rather than phase-locked). Both are left alone: neither is a load-bearing knob now that an unchanged scan is free.

## ✅ Parser isolation, phase 1 — the parser seam (no schema change, 2026-09-13)

Groundwork for moving every mail-content parser into a data-less `parse` container. Behaviour is unchanged; the project boundaries are not.

- **`Mailvec.Parsing.Contracts`** (new): `IMailParser` — `ParseMessage`, `ExtractAttachmentText`, `DescribePart`, `DecodePart`, `RenderPdfPages`, `NormalizeImage`, `BodyTextFromHtml` — every operation takes raw `.eml` bytes (plus a `part_index`) and returns plain data. Holds the records that cross the seam (`ParsedMessage`, `ExtractionResult` + the `ExtractionStatus` constants, `DecodedPart`, `NormalizedImage`, `AttachmentTooLargeException`, `AttachmentNaming`). No package references.
- **`Mailvec.Parsing`** (new, absorbs `Mailvec.Pdf`): `MessageParser`, `MessageBodyHasher`, `MessageParts`, `HtmlToText` and its helpers, `AttachmentTextExtractor`, `PdfRenderer`, `ImageRenderer`, plus `MimePartDecoder` (the decode half of the old `MaildirAttachmentReader`) and `InProcessParser`. Never references Core. Moved types keep their namespaces.
- **`Mailvec.Core`** drops MimeKit, AngleSharp, PdfPig and OpenXml entirely and references only the Contracts. `MaildirAttachmentReader` keeps path resolution, the containment guard and `ReadEml`; `AttachmentExtractor` becomes the Core-side facade over reader + parser. `ParserRegistration.AddMailvecParser` (the `VisionRegistration` rule) is the one place a process's parser is chosen; `Parser:Mode` is `inprocess` (default) or `remote` (refused until phase 2 — never a silent fallback).
- The indexer, embedder, MCP server and CLI all resolve `IMailParser`. The OCR pass renders a whole document in one `RenderPdfPages` call instead of one PDFium call per page, and its vision-health probe image is an embedded resource, so the embedder no longer links SkiaSharp directly.
- Phase 0 measurements (`tools/Mailvec.ParserBench`): PDFium is cgroup-OOM-killed by a 100 KB PDF and kept rendering a 958-byte shading PDF past 180 s, uncancellably, on a document PdfPig had already filed as an OCR candidate; PdfPig's memory bombs are caught by the runtime's container heap limit. That is what phases 2–3 exist to contain.
- Tests: every existing suite runs against `InProcessParser`; new `ParserRegistrationTests` and `ParserBoundaryTests` (the assembly graph: Core references no parser, Parsing references no Core).

## ✅ Parser isolation, phase 2 — the `parse` service (no schema change, 2026-09-13)

The seam from phase 1 now crosses a container boundary. In the container deployment, **exactly one process parses attacker-chosen bytes, and it holds nothing.**

- **`Mailvec.Parse`** (new host): a minimal Kestrel app exposing `IMailParser` over HTTP (`ParserWire` in the Contracts — routes and JSON shape compiled into both ends). References `Mailvec.Parsing` only. Every parse runs under a request timeout; on overrun it answers 504 **and exits**, because the parsers take no cancellation token and an abandoned parse thread can only be reclaimed by ending the process. Exits cleanly after N requests too, bounding a compromised process's lifetime. Every parser exception is mapped to a status + `ParseError` body.
- **`RemoteParser`** (Core): the client. Genuinely synchronous `HttpClient.Send`. Reconstructs the SAME exception types the in-process parser throws where callers branch on them (`ArgumentOutOfRangeException`, `AttachmentTooLargeException`) and classifies everything else as `ParseException` — `Unavailable` (nobody answered: never a strike), `DocumentRejected` (422, oversize message), `Crashed` (5xx, 504, connection died mid-request). Unclassified → `Crashed`, never `DocumentRejected`.
- **`ParserRegistration`** resolves `Parser:Mode=remote` to it; remote without an absolute http(s) `Parser:Endpoint` is fatal, never a fallback.
- **The image enforces the boundary.** The Dockerfile publishes the fifth binary and then deletes MimeKit, PdfPig, OpenXml, AngleSharp, PDFium, SkiaSharp and LibTiff from `/app/{indexer,embedder,mcp,cli}`, asserting a sentinel before each delete (a renamed assembly fails the build) and their presence in `/app/parse` after. The image defaults to `Parser__Mode=remote`; `inprocess` in a container fails at the first parse with `FileNotFoundException` — verified.
- **compose:** the `parse` service (no volumes, no secrets, internal `parse` network only, `user: 65534`, 2 GB), the callers attached to that network, the indexer down to 1 GB. `.env.example` gains the three parser knobs.
- **Health / doctor:** `/health` gains a `parser` section (mode, endpoint, reachable via a bounded `/up`); `mailvec doctor` gains a `Parser` check. Informational only — a parse service outage never turns `/health` 503.
- **Tests:** `Mailvec.Parse.Tests` (24) runs a real Kestrel host on a random port: every operation compared byte-for-byte / JSON-for-JSON against the in-process parser over the repo's PDF fixtures, the error mapping, the timeout-then-exit and the request budget. Plus remote-mode registration and `/health` parser tests. Verified end to end on the built image: an indexer with no parser library on disk indexed a message through the parse service.

## ✅ Parser isolation, phase 3 — failure handling in the callers (no schema change, 2026-09-15)

Phase 2 made every parse in the container cross to the `parse` service; phase 3 teaches the callers that a parse can now fail for reasons that have nothing to do with the document. Until this landed, remote mode was correct only while the service was up: **while it restarted (which it does on purpose, after a timeout or its request budget), the OCR pass and the CLI backfills stamped documents `failed` — permanently, since nothing re-selects a failed row.** Every caller now branches on `ParseException.Kind`; only the remote parser throws it, so the in-process path is unchanged.

- **OCR pass** (`AttachmentOcrService`): `Unavailable` aborts the batch and counts nothing (the vision `Backpressure` branch); `Crashed` is a strike on the shared ledger, counted only with parser health evidence — a parser call that returned this cycle, or a passing `IMailParser.ProbeAsync` — and retires with `OcrProvenance.PreProvider`; `DocumentRejected` and every non-`ParseException` keep the immediate pipeline-provenance retirement. The outcome record names parser causes (`ocr.last_failure_kind` = `ParserUnavailable` / `ParserCrashed`).
- **Scanner** (`MaildirScanner`): `Unavailable` abandons the walk on the first file, writes no retry markers, logs once and returns `ScanResult.Incomplete` **without reconciling deletions or repairing renames** — a partial `observedPaths` would have soft-deleted every message the walk never reached. The mtime fast path never calls the parser, so an unchanged corpus scans to completion during an outage and the cost is exactly the mail that arrived during it. `Crashed` counts in memory per `(path, mtime, size)`; after `Parser:MaxCrashesPerFile` (3) the file is parsed metadata-only and indexed with its attachments at `failed`, so the 958-byte shading PDF stops restarting the service once a minute while its message becomes searchable.
- **CLI backfills**: `extract-attachments`, `backfill-inline-images` and `rebuild-bodies` stop on `Unavailable` (exit 1, a `STOPPED` line; everything before it is committed) instead of stamping or logging one error per remaining candidate; the first two skip a `Crashed` message untouched and report `PARSER n` beside `MISSING` / `REFUSED`.
- **MCP viewers**: `view_attachment` and `get_attachment_page_image` answer "Attachment parsing is temporarily unavailable; retry in a moment, or call get_attachment_text" on `Unavailable` instead of "encrypted or corrupt". Message text only — no tool name, parameter or response field changed.
- New: `Parser:MaxCrashesPerFile`. Tests: 18 across the four callers (fault-injecting `IMailParser` fakes; the OCR ones mirror the vision taxonomy tests).

**Phase 4 (docs, same day)**: `docs/security.md`'s container-hardening section and the native-parser acceptance are rewritten around the boundary that now exists — one data-less, non-root process parses attacker-chosen bytes, and the accepted residual is attacker-chosen *output* for in-flight requests, nothing more; `docs/monitoring-uptime-kuma.md` explains why `parse` has no `/up` field and how to watch it without paging on its routine restarts. This closes the parser isolation work; no release cut.

## ✅ Non-root containers (no schema change, 2026-09-17)

Every service now runs as a non-root uid: mcp, indexer, embedder and mbsync as `MAILVEC_UID:MAILVEC_GID` (default `10001:10001`, a fixed high number that collides with no real host account), `parse` as `nobody` as before. The uid has no passwd entry in the image; `HOME=/tmp` (the compose tmpfs) is baked in. mbsync's config moves to `/etc/mbsyncrc` and the loop passes `mbsync -c`.

- **A missed chown is a loud refusal, not a silent degradation.** Both entrypoints check every mounted path for the running uid before exec — `/data` and the archive file, the log directory, the Maildir root, each `/run/secrets/*` — and print the exact `sudo chown -R 10001:10001 …` to run. Before this the same mistakes surfaced as a bare SQLite `unable to open database file`, a Serilog that silently wrote nothing, or an API key that read as empty.
- **Migration is one chown** (`docs/deploy-docker.md` "Moving to non-root"); the Docker quickstart and seeding steps say `10001:10001` where they said `0:0`, and the log directories are now to be created and chowned rather than left for Docker to create root-owned.
- **Validated on named volumes rather than a Linux host.** The item had been deferred because Docker Desktop virtualises bind-mount ownership, hiding the failure; named volumes have real ownership semantics, so a data / logs / mail / secrets set populated by the old root-running image reproduced every refusal, and after the chown all four services ran under the full hardening posture. `docs/security.md` moves the item from "not yet done" to the hardening table.

## ✅ Parser isolation — review fixes (no schema change, 2026-09-18)

An independent review of the branch found six things the suite did not cover. All six are fixed here.

- **A large message is `DocumentRejected`, not a strike; a disconnect is not an outage; the host admits a bounded number of parses.** A subsequent review reproduced that the host's 413 for an over-cap message arrives mid-upload, so the client's send failed first and a merely-large message classified as `Crashed` — a strike, then a degraded index with every attachment `failed`. The caller now mirrors the cap (`Parser:MaxRequestBodyBytes`) and refuses before sending, and every send carries `Expect: 100-continue` as the backstop. A caller disconnecting mid-parse no longer exits the host (the parse finishes within its own timeout; only an overrun exits). `Parser:MaxConcurrentParses` (4) gates admission — a request that cannot get a slot within `Parser:SlotWaitSeconds` (10) is 503 → `Unavailable`, never a strike. And a file that crashes the metadata-only parse as often as the full one is given up on in-process rather than restarting the service every scan interval.
- **A response that is not a parse result is refused, however well-formed.** Follow-up findings from the same review: `{}` deserialized to records with null members under web defaults — an `HtmlResponse` with null `Text` that `rebuild-bodies` wrote over a real body — so `ParserWire.Json` now enforces required constructor parameters and nullable annotations (an explicit null on a nullable member stays valid). And the byte ceiling bounds the wire, not the graph: 300 KB of empty attachment objects deserializes to ~15 MB, so `ResponseShape` pre-scans the buffered bytes with `Utf8JsonReader` before deserialization (no array over 10,000 elements, no document over 1,000,000 tokens) and the test asserts the refusal itself allocates nothing. Nullability enforcement stops at members, so the client also refuses a null *element* in `pages`, `attachments`, `toAddresses` or `ccAddresses`. `NetworkGuard` reads resolved options, per the rule in `Mailvec.Mcp/CLAUDE.md`; a `PostConfigure` test pins it.
- **The parse service cannot call mcp back.** mcp joins the compose `parse` network to call the service; Docker networks are symmetric, mcp binds `0.0.0.0`, `Host: mcp` is allowlisted and origin validation is off by default — the review reproduced a container on that network calling `list_folders`. The network's subnet is now pinned (`MAILVEC_PARSE_SUBNET`) and mcp refuses it before any route (`Mcp:DeniedNetworks`, `NetworkGuard`), loopback never denied, a malformed CIDR fatal at startup. `Mcp:Access` stays the stronger layer where a tunnel exists; this holds without one. `docs/security.md`'s residual now says so, and the first `up -d` recreates the `parse` network (seconds of parse outage the callers ride out).

- **The parser client is built in one place, `ParserHttp`, with redirects and proxy off and a response ceiling.** `HttpClient`'s default follows a 307/308 by resending the POST body — the whole `.eml` — to whatever `Location` the parse service names, and the embedder and mcp have the LAN egress the parse container was denied. `Parser:MaxResponseBytes` (64 MB) is enforced by the client while it reads, so a compromised service cannot allocate gigabytes in the process that holds the archive. Both were reproducible with a rogue endpoint; both now have tests against real Kestrel rogue servers, the redirect one verified by mutation.
- **Every protocol failure is a classified `Crashed`.** A 200 whose body is not JSON escaped as `JsonException` and an undefined 4xx as `InvalidOperationException`; every phase 3 caller reads a non-`ParseException` as a document verdict, so a proxy's HTML error page would have retired a healthy attachment permanently.
- **`backfill-inline-images` counts its rows again.** The increments were dropped in the phase 1 refactor and no test asserted the summary, so every run reported zero rows added. Two tests now do.
- **The CLI backfills ride out the parse host's routine recycle instead of stopping.** The host exits on purpose every `MaxRequestsBeforeExit` (500) requests and is back in seconds; phase 3's stop-on-`Unavailable` turned an 82k-message `extract-attachments` into ~160 reruns and made `rebuild-bodies` — which re-selects every row each run — unfinishable. `RetryOnUnavailable` now decorates the parser for the three commands: probe `/up` every 2 s for up to `Parser:UnavailableWaitSeconds` (60), retry, and rethrow only if the service stays down, so the `STOPPED` path is unchanged for a real outage. `Crashed` is never retried. Six decorator tests with injected sleeps, plus one recycle-spanning run per command.

## ✅ Sync freshness on search responses (no schema change, 2026-10-03)

Sessions often search for mail sent seconds earlier — a test message on an SMTP path, a DMARC probe — and an empty result could not distinguish "never arrived" from "not pulled yet". `archiveStats.latestDate` looked like an answer and wasn't: it is the newest message's `Date:` header, the sender's clock.

- **`search_emails` responses carry `mailSync`** (`lastSyncAt`, `ageSeconds`, `intervalSeconds`, `stale`), read from the mbsync sidecar's existing last-successful-sync marker (`MbsyncSyncFile`, the fact `/up` already reports as `mail.syncStale`). The tool description tells clients to wait about one interval and search again before concluding mail never arrived, to do so with `mode=keyword` or `hybrid` (semantic results lag the embedder's next pass, so the freshness promise holds only for the keyword leg), and to report a stale sync instead of retrying. The tool-call log's result summary records the `mailSync` the client was shown. Additive MCP surface change, released in the **minor** bump v0.9.0.
- **`lastSyncAt` is when the last successful sync finished**, so mail that reached the server mid-sync may not be in it — hence "retry after an interval", not a hard cut-off. `ageSeconds` is computed server-side and clamped at zero.
- **Omitted, never guessed, when the marker is unknown** (macOS launchd installs, a deployment that has never synced). The MCP test fixture now points `Ingest:MaildirRoot` at its own temp directory so a developer's leftover marker can't leak into `/health` or `mailSync` assertions.

## ✅ New-mail push via IMAP IDLE (no schema change, 2026-10-03)

Optional and off by default. `MBSYNC_IDLE_FOLDERS` (comma-separated) makes the mbsync sidecar run [goimapnotify](https://gitlab.com/shackra/goimapnotify) (Alpine's `goimapnotify` package, 2.5.4 in 3.24), holding one read-only IMAP IDLE connection per folder; new mail in one starts the next sync within seconds instead of at the end of `MBSYNC_INTERVAL_SECONDS`. Motivated by Claude sessions waiting on just-sent test mail (SMTP paths, DMARC work), with `mailSync` above telling them when to retry.

- **The watcher wakes the loop; it never runs mbsync.** Its only hook, `onNewMail`, touches a wake file; the loop's sleep becomes one-second steps that end once a wake is pending and 5 s have passed since the last sync. The loop stays the single serialized runner, so `.mbsyncstate` never sees two writers, and the success marker still means a full `mbsync -a` succeeded. With the variable unset the loop sleeps exactly as before.
- **Config is generated from `mbsyncrc`** (first `IMAPAccount`: Host, Port, User, Pass/PassCmd, AuthMechs) at startup, mode 0600. Implicit TLS with certificate verification only; anything else leaves IDLE off with a one-line reason. At most 10 folders. `AuthMechs XOAUTH2` becomes goimapnotify's `xoAuth2: true` (otherwise the token went out as a LOGIN password and the watcher exited at every backoff), and a `+`-prefixed PassCmd loses the `+` after unquoting, as isync strips it.
- **goimapnotify's own start-up event is not a wake.** It runs `onNewMail` once per folder on every start; taken as new mail, every container start and watcher restart was followed by a pointless `mbsync -a`. The supervisor drops one token per folder before each start and the hook claims one (atomic `rm`) instead of touching the wake file; unused tokens expire after 30 s.
- **Every failure degrades to the timer, with backoff.** goimapnotify 2.5 exits on a rejected login, an unknown folder or an unreachable server, taking every folder's watch with it; the supervisor restarts it after 30 s, doubling to 15 min, reset after a 10-minute run.
- **Why goimapnotify rather than a script of our own.** An earlier commit on the same branch used a stdlib Python watcher (~300 lines of hand-written IMAP, plus `python3` in the image). goimapnotify is the standard mbsync companion, a ~13 MB binary, and leaves no protocol code to maintain. It was verified against a fake TLS IMAP server: the generated config connects, EXAMINEs, runs `passwordCMD`, and wakes the real loop.
- **Tests run in CI for the first time for this sidecar**: `ops/tests/test_mbsync_idle.py` runs the Dockerfile's loop heredoc under `/bin/sh` with stand-in `mbsync`/`goimapnotify` binaries, covering the wake path, the start-up events, the mid-sync wake, config generation and quoting (XOAUTH2, the `+` prefix), refusal of non-IMAPS and of too many folders, and the backoff. Timing assertions are bounded at half the 60 s interval rather than a few seconds, so a loaded runner doesn't fail them. The image was first built on 2026-10-03 on a Mac with Docker Desktop, not in the authoring session (which had no daemon): the suite passed inside it under busybox, and the real goimapnotify was then run live against Fastmail from that image (authentication, the absorbed start-up event, one wake per arrival — the record is the test file's docstring).

## ✅ Read state in search (schema v14, released in v0.10.0, 2026-10-24)

Agents could not tell read mail from unread. Design: [docs/proposals/read-state.md](docs/proposals/read-state.md), part 1.

- **`sync_state.seen` (v14)** records the Maildir `S` flag per copy. It is derived from the path in `SyncStateRepository.Upsert`, not passed in; a flag change is always a rename, so an unchanged scan still writes nothing. The migration backfills it in SQL from the stored path, and a test pins that expression to `MaildirFlags.IsSeen`. Measured on a clone of the frozen corpus: v13→v14 in ~2.4 s over 80,559 rows, matching an independent recomputation exactly.
- **`search_emails` takes `unread`**, applied through `SearchFilterSql`, so keyword, vector and browse agree. Search hits, `get_email` and each `get_thread` entry carry `isRead`. A message is unread while any copy is unseen. With no tracked copy, `isRead` is omitted and the message matches neither filter value; unknown is never reported as read. Additive MCP surface change plus a migration, released as the **minor** bump v0.10.0.

## ✅ Optional `mark_read` (no schema change, released in v0.10.0, 2026-10-24)

The first tool that changes anything, and it changes only the seen flag. Off unless `compose.mark-read.yml` is added; without it the tool list, annotations and server instructions are unchanged. Design: [docs/proposals/read-state.md](docs/proposals/read-state.md), part 2. Setup: [deploy-docker.md](docs/deploy-docker.md#optional-mark-read). Risk: [security.md](docs/security.md#optional-mark-read).

- **mcp queues; the mbsync sidecar applies.** mcp writes request files into `./mark-read` and nothing else: its Maildir mount stays `:ro` and it holds no credential. The new `mbsync-mark-read` script applies requests from the sync loop before each `mbsync -a`. It re-validates every line against its own `MBSYNC_MARK_READ_FOLDERS`, changes only `S`, and expires requests after 15 minutes. `Sync Pull PushFlags` carries the change upstream, and a queued request wakes the loop.
- **The allowlist covers every copy**, since read state is per email on Fastmail-like providers. mcp queues nothing while the sidecar's `.applier` marker is missing or stale. The sidecar refuses to start the component without a `Sync` line that pushes flags.
- **Evaluated in the built image** (Alpine BusyBox, isync 1.5.1). The ops tests pass there. A round trip against Dovecot 2.4.5 pushes and clears `\Seen`, survives later pulls, and lands through the real loop in 4 s. That run found isync delivering unseen mail as `new/<base>:2,`, which the first version of the sidecar reported as `not_found`; fixed and pinned by a test. Then run live against Fastmail on 2026-10-24, with the full stack from the working tree (indexer, mcp, sidecar container) syncing only two folders into scratch storage. `unread=true` returned the morning's 11 unread alerts. `mark_read` was picked up in about 3 s and pushed one flag (`Far: *1`); an independent pull-only store confirmed `\Seen` on the server, and `read: false` cleared it. Not tested: label propagation, because the account is in folder mode.
- Tool-surface change, released in v0.10.0 and deployed to the homelab the same day, with the component enabled for one folder. It is also the trigger for the deferred [prompt-injection testing](docs/future-ideas.md#adversarial-testing-of-the-prompt-injection-framing).

## ✅ `toContains` recipient filter (no schema change, released in v0.11.0, 2026-10-24)

`search_emails` takes `toContains`, a case-insensitive substring match on any To or Cc recipient's address or display name. It finds mail by the address it was sent **to**, whoever sent it. The motivating case is the daily triage agent, which finds high-priority alerts by `dan+alert@hactar.com`: a two-step `fromContains` + `get_email` workaround would have silently missed any alert from a third sender. All 9 alerts on the live server carry that address in `To:`.

- **Matched through SQLite's JSON functions, never with `LIKE` on the raw column.** Recipients are stored as System.Text.Json output with the default encoder, which writes `+` as `\u002B` (and `'`, `<`, `>`, `&`, non-ASCII escaped too). A raw-column `LIKE '%dan+alert%'` therefore matches none of the alerts. Mutation-checked: swapping the raw `LIKE` in fails the plus-address and apostrophe cases. Malformed recipient JSON reads as no recipients instead of failing the query.
- Applied through the shared `SearchFilterSql`, so keyword, vector and browse agree. `appliedFilters.toContains` echoes it.
- Measured on the 80k frozen corpus: worst case (the filter alone, no matches, browse) 163 ms warm, against 110 ms for `fromContains` on the same scan. Combined with a folder and a recent date window it is under 1 ms.
- Additive tool-surface change, released as the **minor** bump v0.11.0.

## ✅ String-encoded booleans bind (no schema change, released in v0.11.0, 2026-10-24)

`hasAttachments: "false"`, `unread: "true"`, `includeHtml: "true"` and `mark_read`'s `read: "false"` used to fail inside argument binding. The client saw only "An error occurred invoking 'search_emails'". The SDK reads numbers from strings but System.Text.Json has no equivalent for booleans. It surfaced on the v0.10.0 deploy, when a connector session holding the pre-release schema didn't know `unread`'s type.

- **`BooleanArgumentCoercion`, a call-tool filter**, rewrites a string `"true"`/`"false"` (case-insensitive, trimmed) to a JSON boolean before binding. It acts only where that tool's own advertised schema declares the parameter `boolean`, and not where the schema also allows `string`. Anything else (`"yes"`, `"1"`) is still refused.
- **Not a JSON converter.** A lenient `bool` converter passed to `WithTools` was tried first and made the schema exporter drop `"type": "boolean"` from every boolean parameter. Advertising "anything" would have been worse than the bug. With the filter, every advertised schema is byte-identical to v0.10.0's (diffed), pinned by `McpSurfaceTests.Boolean_parameters_still_advertise_type_boolean`.
- Mutation-checked both ways: without the filter registration the wire tests fail, and with the converter instead the schema guard fails. The existing pinned-limitation test for an unbindable argument now uses `"yes"`, since `"true"` binds.

## ✅ Gmail-shaped testing (no schema change, released in v0.11.1, 2026-10-24)

The author's deployment is Fastmail in folder mode, so nothing in daily use exercises multi-label mail. Two test tools now do. Neither changes shipped code. Guide: [docs/contributing/provider-traces.md](docs/contributing/provider-traces.md).

- **`--layout gmail` for the dev corpus** writes every message once per label (`[Gmail]/All Mail`, `Sent Mail`, `Important`, `Starred`, `Trash`, nested user labels). Every scenario's expectations are remapped and re-checked, and `GmailLayoutTests` adds the multi-copy checks.
- **Provider traces** (`tests/Mailvec.Indexer.Tests/ProviderTraces`) replay sequences of Maildir states through the real scanner. Each step is checked against what the files imply and, when settled, against what the server holds. Four hand-written Gmail traces cover the label lifecycle, an All Mail–excluded config, `mark_read` propagation, and a label rename (a pinned known divergence: the old folder lingers). Mutation-checked against reconciliation's survivor test and rename repair.
- Observed: inbox mail on the Gmail layout is attributed to `[Gmail]/All Mail` when that copy is walked first (first-seen-wins), so its displayed folder says nothing. Not changed here.
- Recording real traces from a throwaway Gmail account is designed but not built.

## ✅ Gmail trace recorder (no schema change, released in v0.11.1, 2026-10-25)

`ops/record-provider-trace.py` records a provider trace from a Gmail test account. Per step it performs one IMAP operation, runs real mbsync until the Maildir settles, and records the files and the server's own view. `gmail/label-lifecycle` is now a recording, not a belief. Guide: [docs/contributing/provider-traces.md](docs/contributing/provider-traces.md#recording-a-trace).

- **The hand-written belief held at every step.** Newly observed: a server-side `\Seen` moves both copies from `new/` to `cur/` in one run. Gmail added no headers and no Important copy to `APPEND`ed mail.
- **Credentials:** two environment variables, set however you like. The docs show `op run` and `read -rs`. The password reaches mbsync through its environment, never a file or an argument. The maintainer's account isn't shared: contributors need no account to run the replay, and record with their own.
- **No hostnames:** isync puts the machine's hostname in every file name, and the recorder replaces it with `host` before writing.
- **Safety:** it refuses an account holding real mail, and records only seeded Message-IDs. It refuses to write any blob but the seeded bytes, apart from isync's `X-TUID` header. It fails if Sent Mail changes during a run.
- **Tests:** offline in `ops/tests/test_record_provider_trace.py`. Re-checked by mutation: the recorded trace catches a broken survivor test.
- **Corrected:** yesterday's doc claimed `all-mail-excluded` catches that mutation. It can't, because without All Mail it never has two copies of a message.
- **Not built yet:** re-recording in CI.

## ✅ Weekly Gmail re-recording in CI (no schema change, released in v0.11.1, 2026-10-25)

`.github/workflows/gmail-traces.yml` re-records the recordable traces from the live test account, every Monday and on demand. Two checks per trace:

- **Shape.** The recorder's new `--compare` flag compares the recording with the committed trace, ignoring file and blob names. A difference fails the job; it means Gmail or isync changed behaviour.
- **Replay.** The fresh recording is replayed through `TraceReplayTests`, so the job says whether Mailvec still handles what Gmail does now.

Recordings are uploaded as an artifact and never committed.

- **Same isync as the deployment.** Runs in the mbsync sidecar's pinned Alpine image (isync 1.5.1, checked locally with the same command).
- **Guardrails:**
  - `schedule` and `workflow_dispatch` only.
  - Secrets in a `gmail-recorder` Environment restricted to `main`, passed to the container by name only.
  - A concurrency group, because runs share the account.
- **First live run 2026-10-25: green.** The recording had the same shape as the committed trace, and the replay passed 5/5.
- **Fixed after the 2026-10-26 failure.**
  - *What failed:* mbsync timed out connecting to Gmail. The failure path then tried to upload the scratch directory, which holds the generated mbsyncrc (it names the account) and the synced Maildir. Only a permission error stopped it, and nothing was uploaded.
  - *Fix:* recordings and scratch now live in separate directories, scratch is deleted on every exit path, and only recordings are uploaded (pinned by tests). mbsync and IMAP time out at 60 s, and network failures are retried 3 times. A refused login never is.

## ✅ Security review follow-ups (no schema change, released in v0.11.1, 2026-10-25)

Four fixes from the 2026-10-24 review. Each new test was checked by reverting its fix and watching it fail.

- **No PDF-derived text in mcp's log.** When `get_attachment_page_image` fails to render, it now logs only the exception type, plus the parser's classification for a `ParseException`. It used to attach the whole exception. That put sender-chosen text into the log of the internet-facing container on a path any caller can trigger, even with `Mcp:LogToolCalls` off. In the container that text is the parse service's 422 body. Test: `GetAttachmentPageImageToolTests.A_render_failure_logs_the_exception_type_never_its_document_derived_text`.
- **Owner-only modes for the remaining PII writers.** These now create their files at 0600, from the first byte (new `OwnerOnlyFile` helper):
  - mark-read request files;
  - the sidecar's `done/` records and `.applier` marker (`umask 077` in `mbsync-mark-read`, plus `chmod 700` to tighten an existing `done/`);
  - attachments saved by `mailvec extract-attachments`.

  A download directory Mailvec creates is 0700. An existing one keeps its mode, since it may be `~/Downloads` itself. The runbooks create `./mark-read` with `-m 700`. mcp and the sidecar run as the same uid, so the handoff is unaffected. Tests: `MarkReadToolTests.A_request_file_is_owner_only_whatever_the_umask`, two in `AttachmentExtractorTests`, `test_outcome_records_and_the_marker_are_owner_only_whatever_the_umask`.
- **HostGuard reads resolved options.** It was the last security control built from the builder-time `McpOptions` snapshot, though it is wired after `Build()`. Test: `ProgramHttpTests.The_host_allowlist_reads_resolved_options_not_the_builder_snapshot`, which checks both directions.
- **`logs/` and `mark-read/` are kept out of the image build context.** `ops/tests/test_dockerignore.py` now derives every host path compose bind-mounts and fails on any that `.dockerignore` misses.
- **Not done:** finding 3 (move the live deployment to file secrets) and the remaining findings, which the review rated optional.

## ✅ Security review hardening batch (no schema change, released in v0.11.1, 2026-10-26)

Optional items from the same review. Each new test fails with its fix reverted.

- **The parse service's 422 no longer carries document text.** The body is now Mailvec's own text plus the exception type. It used to be `"{Type}: {Message}"`, and the message can quote the document. `RemoteParser` turns that body into the caller's `ParseException` message, which the indexer, OCR pass and CLI backfills log by default, so the fix covers all of them. The disconnect log line dropped `ex.Message` too. Callers branch on `ParseException.Kind`, never the text, so classification is unchanged. Test: `ErrorMappingTests.A_rejection_carries_the_exception_type_never_its_document_derived_message`.
- **The Ollama endpoint is out of the default log.** On an embedding outage, `search_emails` now logs a Warning with the failure kind and the wrapper's Mailvec-authored message, and no exception attached, since every sink renders the inner host:port. The endpoint and the full exception chain are at Debug. Test: `SearchEmailsToolTests.An_embedding_outage_keeps_the_internal_endpoint_out_of_the_default_log`. Two sibling sites the review named were left as they are:
  - the Mistral probe, which logs a public hosted endpoint, not a LAN address;
  - `OllamaReachabilityCheck`, which only ever logs a loopback URL.
- **`umask 077` in `export-db.sh` and `import-db.sh`.** This closes the window where a full archive copy sat at 0644 between `cp` and `chmod 600`. Test: `ops/tests/test_snapshot_scripts.py`, which checks the scripts' text rather than running them, because they stop and start services.
- **`tmpfs: /tmp` on the mbsync service.** `/tmp` is its HOME and holds the IMAP IDLE config, which contains the IMAP password itself when `mbsyncrc` uses a literal `Pass`. That file now stays in memory instead of on the container's writable layer. Mounted `noexec,nosuid`, since nothing runs from `/tmp`. This is not the untested `read_only` posture, which stays off. Checked with `docker compose config`, not with a live sync. Test: `ops/tests/test_compose_hardening.py`.

## ✅ Dependency security refresh (no schema change, released in v0.11.2, 2026-10-31)

No code change. Cut for the mbsync sidecar: v0.11.1's image was built on Alpine 3.24.2, and reading its `/lib/apk/db/installed` from GHCR showed it predates 3.24.3's fixes.

- **`ca-certificates` 20260909 → 20261020** distrusts the compromised eMudhra intermediate. Without it, a network attacker holding a certificate from that intermediate could impersonate the IMAP server to mbsync and read the app password and mail. The `mailvec` image (Ubuntu 24.04) already had Ubuntu's fix, `20260816ubuntu0.24.04.1`, which distrusts "emSign ECC Root CA - G3".
- **OpenSSL 3.5.8 → 3.5.9, musl r2 → r3, zlib r0 → r1.** The OpenSSL advisory's High finding is DTLS-only and its Moderate one needs concurrent use, so neither reaches isync's single-threaded TLS-over-TCP.
- **Also carried:** .NET 10.0.14 runtime and packages, AngleSharp 1.9.0, cloudflared 2026.10.5 (in `compose.yml`, so it deploys on a compose pull, not with the image).
  - .NET 10.0.14 fixes a Brotli decoder flaw (CVE-2026-111497). Nothing in Mailvec decompresses Brotli: no `AutomaticDecompression`, no request decompression, no `BrotliStream`.
  - AngleSharp 1.9.0 fixes quadratic parse time on hostile markup. `rebuild-bodies` (dry run) over the 76,297-message frozen corpus changes the same 1 body with and without it, so no re-embed.

## ✅ `get_email_headers` (no schema change, released in v0.12.0, 2026-11-01)

A new read-only tool returning a message's raw header block, for DMARC/SPF/DKIM and spam debugging without copying "show original" out of webmail.

- **Read from the `.eml`, not the database.** `MaildirAttachmentReader.ReadHeaderBlock` scans the file up to the first blank line, through the same containment guard as the attachment reads, at most 256 KB. There's no MIME parse, so order, folding and line endings come back exactly as delivered. Optional `names` filter (case-insensitive, `ARC-*` prefix match). Response: `rawHeaders`, `fieldCount`, `totalFieldCount`, `truncated`.
- **`messages.raw_headers` never held headers.** The parser stored `mime.Headers.ToString()`, which MimeKit's `HeaderList` doesn't override, so every row read `MimeKit.HeaderList`: all 81,078 in the frozen corpus. Nothing read the column. The indexer now writes NULL. Existing rows keep the old string until re-parsed, and no migration rewrites them.
- The description says which headers to trust: only the topmost `Received` and `Authentication-Results` lines that the receiving provider added. Anything a sender or intermediary wrote below them can claim a pass.
- Tool-surface change: minor bump (0.11.2 → 0.12.0).

## ✅ Security clean-up (no schema change, released in v0.13.0, 2026-11-10)

The smaller findings of a security review, each closed with a test that fails without the fix.

- **A reused Message-ID is reported.** Only one copy of a Message-ID is indexed, so a different message reusing a live one was delivered and never searchable, silently. The indexer now warns when it parses such a file, and `mailvec doctor` has a "Message-ID reuse" check. It is a warning, since a mailing-list copy of a sent message looks the same. What is indexed is unchanged.
- **`search_emails` refuses a `query` over 2,000 characters**, and `get_attachment_text` loads only the attachment it was asked for instead of every attachment's text on each paged call.
- **The scanner fails closed.** An I/O error reading an entry's link state no longer means "not a link". Empty or non-regular files (a FIFO blocked the scan for good) and files over `Indexer:MaxMessageBytes` (128 MB) are skipped with a warning and no database write.
- **`Vision:Mistral:Route` must stay on the endpoint's host.** An absolute or `//host` route sent the API key and page images elsewhere.
- **`webmailLink` text escapes `<`, `>` and backticks**, so a subject can't render a second live link. `ToolText.Label` folds every quote look-alike and drops combining marks that would attach to the server's own quotes.
- **Upstream error bodies no longer ride on exceptions** in the Ollama and Mistral clients.
- **Access assertions are accepted in RS256 only**, and the signing keys are fetched with no redirects, no proxy and a response ceiling. Access on a loopback-only listener is refused at startup.
- **`Logging:LogLevel` now takes effect**, and HTTP request logging is quiet by default. Settings are read from the binary's directory, never the working directory, and sqlite-vec loads without enabling SQL-level extension loading.
- Ignore files cover `.env.*`, compose overrides and `mbsyncrc` copies. The docs state a Docker Engine floor of 25.0.5 for the internal networks (CVE-2024-29018).
- Tool-surface change (the new `search_emails` error): minor bump (0.12.2 → 0.13.0).

## ✅ Docker everywhere: arm64 images and Docker on a Mac (no schema change, released in v0.13.1, 2026-11-14)

Docker is now the only supported deployment. The native macOS install ran every mail parser inside the processes that hold the archive and API keys; Docker isolates them in the `parse` container, and on a Mac it adds a VM around the whole stack.

- **Multi-platform images.** `publish-images.yml` builds linux/amd64 and linux/arm64 on native runners, pushes each by digest, smoke-tests the pushed bytes, and only then tags one `sha-<short>` + `latest` index covering both. `promote` copies that index to `v*` unchanged and now waits up to 60 minutes for it.
- **`ops/image-smoke.sh`**, the first test of the images themselves: the CLI creates an archive (sqlite-vec loads), mcp answers `/up`, the parse service under compose's hardening extracts a PDF's text and renders a page (PDFium, SkiaSharp), and the mbsync image's binaries run. CI runs it on both architectures for every PR. Checked by removing `libpdfium.so` and `vec0.so` from a built image; each fails it.
- **`compose.macos.yml`** for Docker Desktop: data, Maildir and logs in named volumes (handed to the service uid by a one-shot `volume-init`), Ollama at `host.docker.internal`, mcp on `127.0.0.1:3333`, and Claude Desktop over `docker exec … --stdio`. Docs cover setup and backups. The overlay needs Docker Engine 26.0 and Compose 2.26, requires `MAILVEC_UID`/`MAILVEC_GID` to be set, and refuses to start with the mark-read component, which stays Linux-only for now.
- **The native launchd install and MCPB bundle are deprecated**, with notices on their docs. `mailvec doctor` reports an in-process parser as a warning instead of ok.
- Also in v0.13.1: MimeKit 5 (a minority of messages re-hash and re-index on their next re-parse; see `ops/UPGRADING.md`), the .NET 10.0.15 servicing band, and dependency bumps. No tool-surface change: patch bump (0.13.0 → 0.13.1).

## ✅ .NET 11 (no schema change, released in v0.14.0, 2026-11-14)

The whole stack moves from .NET 10 to .NET 11: the target framework, the `Microsoft.Extensions.*` / `AspNetCore.*` / `Data.Sqlite.Core` band (11.0.0), and both images' `dotnet/sdk` and `dotnet/aspnet` bases. Upgrade notes and the breaking-change review are in `ops/UPGRADING.md`.

- **x86 hosts need an x86-64-v2 CPU.** The .NET 11 runtime refuses to start below it. Check inside the VM that runs the containers, since a hypervisor CPU model like `kvm64` hides a modern host's instruction sets. The command is in `ops/UPGRADING.md`. arm64 is unchanged.
- `Microsoft.Extensions.Options` and `Logging.Abstractions` are now part of the shared framework, so their package references are gone.
- The Claude cloud environment installs the SDK from Canonical's `ppa:dotnet/backports`, because Ubuntu 24.04's archive carries only LTS SDKs. Re-paste `ops/claude-cloud-setup.sh` into the environment settings.
- Also since v0.13.1: cloudflared 2026.11.0 in `compose.yml`, which includes the upstream Access fix VULN-170057.
- A runtime move with no tool-surface or schema change, released as a minor bump (0.13.1 → 0.14.0) so the tag name flags it.

## ✅ Attachment downloads (no schema change, released in v0.15.0, 2026-12-30)

An agent with a shell can save an attachment's original file. A new optional tool, `create_attachment_download`, returns a single-use grant, and `GET /download/{grant}` serves the bytes, so they never pass through the model. Off by default. Enabling it behind Cloudflare needs `Mcp:Access` and a Bypass rule on `/download`. New tool, route and settings, so a minor bump. Design: [`docs/proposals/attachment-downloads.md`](docs/proposals/attachment-downloads.md).

## ❌ Phase 5 — Support for non-Claude local agents (dropped 2026-08-10)

Was: per-client stdio/HTTP config for Gemini CLI (`~/.gemini/settings.json`), Codex CLI (`~/.codex/config.toml`), and ChatGPT desktop, plus snippets in `docs/clients/` — no protocol changes, just config and spawning-quirk capture.

**Dropped because the hosted server made it the wrong shape of answer.** Phase 5 was designed when reaching Mailvec meant a local process on the same machine, so every new agent needed its own launcher path, its own sanitized-env and PATH quirks, and its own doc. The container behind the Cloudflare tunnel serves one OAuth-gated HTTP endpoint that any MCP-capable client can be pointed at, so per-provider local integration buys nothing a URL doesn't already give. The local transports (MCPB stdio, loopback HTTP) still ship and still work for single-machine installs; they are simply no longer the growth path.

What this does **not** retire:

- **The MCP wire contract.** It got stricter, not looser — the connector serves every Claude surface at once, so a tool or field rename breaks all of them simultaneously. Enforcement is unchanged in [`src/Mailvec.Mcp/CLAUDE.md`](src/Mailvec.Mcp/CLAUDE.md) + `McpSurfaceTests`.
- **Cross-vendor *cloud* access** (ChatGPT Connectors, Gemini in the browser), which stays parked in [`docs/future-ideas.md`](docs/future-ideas.md) for a different reason: the tunnel and OAuth front are vendor-agnostic and already built, but nothing scopes access per-client, so a second vendor's connector would get the same unscoped read of the entire mailbox.
- **`ops/install-stdio-launcher.sh`**, which remains the supported way to point *any* local stdio client at a single-machine install.

## Out of scope

Sending mail, modifying Fastmail state, multi-account support, calendar/contacts/files, web UI, real-time push. Attachment **filenames** are indexed (FTS5), attachment content is viewable inline via `view_attachment` / `get_attachment_text` / `get_attachment_page_image` (save-to-disk is `mailvec extract-attachments`), and attachment **content** is extracted at index time — PDF / DOCX / XLSX / PPTX / iCalendar / vCard / plain text — and fed into both FTS5 and the vector index. Scanned / image-only PDFs and images are recovered out of band by the embedder's local-vision-model OCR pass (status `ocr`). Archive formats (zip/tar) remain out of scope — save one to disk via `mailvec extract-attachments` and let downstream tools (Claude Code's `Read`, a filesystem MCP, your existing PDF skills) interpret it from there.

# UPGRADING

Operator notes for bumping pinned versions. Covers NuGet packages, the .NET SDK, the sqlite-vec dylib, SQLite, and the Ollama floor.

## NuGet packages

Bump versions in `Directory.Packages.props` only — csproj files reference packages without versions (CPM is on). After a bump:

```sh
dotnet restore && dotnet build
```

`TreatWarningsAsErrors=true` means any new deprecation surfaced by a transitive will fail the build, so fix warnings rather than `<NoWarn>`-suppressing them.

**Cluster-pin invariants** (skew between members produces obscure DI/binding errors at runtime, not at build):

- The `Microsoft.Extensions.*` cluster (Hosting, Configuration.Binder, Options, Logging.*, Http) moves together.
- The Serilog cluster (Serilog + Sinks.* + Settings.Configuration + Extensions.Hosting) moves together.
- `ModelContextProtocol` and `ModelContextProtocol.AspNetCore` must stay on the same version; the SDK assumes pinned-pair semantics.
- **The MCP SDK sets a floor on the `Microsoft.Extensions.*` cluster, so the two clusters move together.** MCP 2.0.0 depends on `Microsoft.Extensions.*` / `System.*` at `10.0.10`; bumping MCP alone against a `10.0.9` cluster fails restore with `NU1109` (package downgrade) from an unrelated project — the error names `Mailvec.Cli.Tests` and a transitive `Diagnostics.Abstractions` chain, which points nowhere near the MCP bump that caused it. Bump both in the same commit.
- **MCP 2.0.0 adds `Microsoft.Extensions.AI.Abstractions` to the graph** (a transitive of `ModelContextProtocol.Core`). Nothing references it directly; it matters only because it ships inside the self-contained MCPB bundle.
- **`SkiaSharp` follows `PDFtoImage`, never its own cadence.** PDFtoImage 6.1.0 declares `SkiaSharp` 4.159.0, and CPM means the single pinned version is what *both* the renderer and the test-side PNG decoder resolve to — so pinning below the floor breaks restore, and pinning ahead runs PDFium against a SkiaSharp it wasn't built with. Bump the two together. `.github/dependabot.yml` carries an `ignore` for SkiaSharp so it can't drift ahead one minor at a time; a *group* can't express this, because groups batch whatever updates exist rather than holding a member back. Don't trust the version named in this bullet once you're bumping past it — re-derive the floor from the nuspec of the PDFtoImage you're moving to, which is authoritative and can't go stale here: `curl -s https://api.nuget.org/v3-flatcontainer/pdftoimage/<version>/pdftoimage.nuspec | grep SkiaSharp`.
- **MCP 2.4.1 began writing null members in tool results.** Ours leave them out, so both transports pass `ToolSurface.SerializerOptions` to `WithTools` (test: `McpSurfaceTests.Null_members_are_left_out_of_tool_results`).
- `MimeKit` and `AngleSharp` are independent — bump on their own cadence. **A MimeKit major is a migration, so measure it before taking it.** `content_hash` is SHA-256 of MimeKit's re-serialization of the body, so a writer or parser change moves the stored hash of every message of the affected shape. Each such message then re-indexes on its next re-parse: attachments reset (OCR verdicts included), and its chunks are re-embedded. Message-ID parsing moves identity, which is worse (CLAUDE.md, "Indexing & change detection"). Before a major, run a throwaway harness per version (outside the repo, `ManagePackageVersionsCentrally=false`; two versions can't share a process) over the live Maildir, read-only. For each file it computes the body hash and the Message-ID the way `MessageParser` does. Compare the old version's output against `sync_state.content_hash` (this must match exactly, or the harness is wrong), then against the new version's. Bring back counts only. MimeKit 5.0 (2026-11-14), measured that way: a minority of messages re-hash (multiparts with no newline after the closing boundary; CRLF-stored multiparts too, though mbsync writes LF), no Message-ID moved, and the bump was taken with those messages left to re-index on re-parse. Two other 5.0 changes are wired in: the parser ships as `MimeKit.Core` (+ `MimeKit.Cryptography`), named by `ParserBoundaryTests` and the Dockerfile's parser-strip assertion; and the new `ParserOptions.MaxHeaderLength` (16 KB default, throws past it) refused real mail that 4.x parsed, so every `MimeMessage.Load` passes `MimeParsing.Options` (1 MB). **Minors need the same measurement.** MimeKit 5.2 (2026-12-23, from 5.0) moved the hash of CRLF-stored multiparts, a shape no message in the measured mailbox had, and 5.1 stopped accepting addresses with no domain (`From: root`) by default, which dropped recipients from a few real messages with no error. `MimeParsing.Options` turns that back on through a property MimeKit plans to remove in 6.0, so that major needs a replacement. **AngleSharp still deserves a look on the way past**: it drives `HtmlToText`, so a behaviour change moves `body_text` for newly-parsed mail and for anything `rebuild-bodies` touches — which is the moment it reaches the index. Run `mailvec rebuild-bodies` (a dry run) first to see how many bodies the bump actually changes, and capture an eval baseline before the `rebuild-bodies --reembed --apply` that follows.

### Dependabot reads its SDK from `global.json`

Dependabot's NuGet updater ships a few .NET SDKs and installs another only when a `global.json` in the repo names one. From the .NET 11 move (2026-11-14) until 2026-12-23 there was none: every project failed to restore with `NETSDK1045`, the job found no packages, and it still finished green. The only NuGet PRs in that time were for `.config/dotnet-tools.json`.

So a quiet NuGet week is not evidence of being up to date. To check, list what is behind, then look in the latest job log for restore failures:

```sh
dotnet list Mailvec.slnx package --outdated
id=$(gh run list --limit 200 --json name,databaseId --jq '[.[]|select(.name|startswith("nuget in"))][0].databaseId')
gh run view "$id" --log | grep -c NETSDK1045   # want 0
```

`version` must be a full SDK version (`11.0.100`, not `11.0`). `rollForward: latestFeature` lets a machine use any newer 11.0 SDK.

### Dependabot major-update coverage (open investigation)

Check the NuGet job's **Last checked** log in GitHub's Dependency graph before
changing the groups in [`.github/dependabot.yml`](../.github/dependabot.yml).
The question is whether the `nuget-minor-patch` catch-all, declared before
`nuget-major`, can prevent major-only updates from appearing. The config's
first-match comment suggests yes; GitHub's documented `update-types` behavior
suggests otherwise. The first `nuget-major` PR appeared on 2026-11-14 (#73,
MimeKit 5.0.0; see the last observation below), so the group can fire.

Two dated observations make a config edit on inference unsafe:

- On 2026-08-22, `xunit.runner.visualstudio` 4.0.0 had been available for a
  week, but that week's run opened only #27 for PDFtoImage. The xUnit major
  was bumped by hand. Package compatibility and the normal open-PR limit did
  not explain its absence.
- On 2026-09-12, the same `Microsoft.Extensions.Http.Resilience` update appeared
  in both #33 (`dotnet-and-mcp`) and #34 (`nuget-minor-patch`); #33 was closed
  as superseded. This rules out a simple, exclusive first-match assignment,
  but does not explain the missing xUnit major. #34's body also listed a
  `System.CommandLine` bump absent from its branch, so inspect group PR diffs
  rather than relying on their descriptions.
- On 2026-11-14, .NET 11.0.0 shipped and #70 (`dotnet-and-mcp`) carried
  10.0.14 → 11.0.0 majors for most of the cluster alongside 10.0.15 patches
  — so a group whose patterns name the packages DOES propose majors. It moved
  only part of the cluster (Hosting and Logging.Console stayed on 10), and its
  description again listed two bumps its diff did not make. The same run's
  `docker-all` PR (#68) moved the `dotnet/sdk` and `dotnet/aspnet` base images
  to 11.0 under a `net10.0` TFM, which would not start: the publish is
  framework-dependent. Both were closed and the 10.0.15 band applied by hand.
  `dependabot.yml` now ignores majors for the .NET-band packages and the two
  .NET images; a TFM bump (below) is when those move, together and by hand.
  This still says nothing about the catch-all `nuget-minor-patch` question.
- Later on 2026-11-14, the run after #71 merged opened #73, the first
  `nuget-major` PR: MimeKit 4.18.2 → 5.0.0. So a major CAN reach
  `nuget-major` despite the pattern-less catch-all declared ahead of it, and
  the xUnit miss in August needs another explanation. #73 failed the pinned
  body-hash test and `ParserBoundaryTests` (the assembly is now
  `MimeKit.Core`) and was closed; `dependabot.yml` ignored MimeKit majors
  until the migration was measured and taken by hand the same day (see the
  MimeKit bullet above), which removed the rule. Both #73 and the same run's
  `nuget-minor-patch` PR (#72) again listed bumps their diffs did not make
  (System.CommandLine 3.0.0; Test.Sdk 18.12.0 and System.CommandLine 2.0.15).
  Four group PRs in one day did this, so treat it as how Dependabot behaves
  here, not as a one-off.

The job log's per-dependency skip reason and group assignment would settle the
question. If unavailable, test explicit `patterns: ["*"]` or reordered groups
in a controlled Dependabot run and observe whether a major appears. Do not
reorder preemptively.

### The VSTest adapter is on a deprecation path

`xunit.runner.visualstudio` 4.0.0 (2026-08-15) shipped with its maintainers
noting the package "will probably be entirely deprecated" eventually: its purpose
is supporting third-party VSTest runners, and the ecosystem is consolidating on
Microsoft Testing Platform (MTP), which the major runners already support.
Nothing to do today — 4.0.0 is current, still runs xUnit v1/v2/v3, and the suite
is green on it — but this pin has a finite life, and the eventual move changes how
tests are *invoked* (`dotnet test` in MTP mode), not just which version is pinned.

Two things to carry into that change:

- **The counts are the test.** A runner swap can silently discover fewer tests and
  still report success. Do an A/B of per-assembly counts across the change rather
  than trusting a green run — 4.0.0's own release notes describe a bug where
  assemblies could *appear* to pass when a foreground thread was left running,
  which is exactly what a total-count check catches and a green tick does not.

  **Observed 2026-09-08** on `xunit.runner.visualstudio` 4.0.0, SDK 10.0.401 —
  Cli 246, Core 687, Embedder 91, Indexer 51, Mcp 209, **total 1284**. Name the
  assemblies when you record this; the counts alone were once written as a bare
  ascending list, which reads as an order nothing actually produces. This is a
  measurement, not a target: the suite grows, so **re-derive it immediately
  before the swap** and A/B against that, never against the number written here.

  ```sh
  dotnet test -c Release 2>&1 | grep -E 'Passed!.*Total:'
  ```

  (The 3.1.5 -> 4.0.0 A/B that established this practice matched exactly at a
  total of 1274, on the assemblies as they stood 2026-08-15.)
- **CI is what has to keep working, not the IDE.** `.github/workflows/ci.yml` runs
  `dotnet test` on macOS and Linux; that invocation is what an MTP move rewrites.

### MCP SDK majors

A major MCP SDK bump can change wire behaviour without changing a line of our code — verify the transport, not just the build. Going 1.4.0 → 2.0.0 flipped `HttpServerTransportOptions.Stateless` to true by default (see CLAUDE.md "MCP transport quirks"); we take that default. Post-bump check, with the server running:

```sh
# Sessionless call — must return results with no initialize and no session header.
curl -s -X POST http://127.0.0.1:3333/ -H 'Content-Type: application/json' \
  -H 'Accept: application/json, text/event-stream' \
  -d '{"jsonrpc":"2.0","id":1,"method":"tools/list"}'

# Down-level handshake — must still return serverInfo + instructions.
curl -s -X POST http://127.0.0.1:3333/ -H 'Content-Type: application/json' \
  -H 'Accept: application/json, text/event-stream' \
  -d '{"jsonrpc":"2.0","id":2,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"probe","version":"1"}}}'
```

Both must pass: the first is what current-revision clients do, the second is what the older Claude surfaces still do, and the SDK serves both off one binary. A `tools/call` that exercises the hybrid (Ollama) path is worth adding — the tool surface can look healthy in `tools/list` while embedding is broken.

#### Flipping stateful → stateless breaks connections that are already open

**Every client connected at the moment of the switch keeps failing until it reconnects.** A client that handshook with the *old* stateful server was issued an `Mcp-Session-Id` and keeps sending it on every subsequent call; the stateless server rejects that header outright:

```
-32000 Bad Request: The Mcp-Session-Id header is not supported in stateless mode
```

This does **not** self-heal within the connection. The SDK returns a hard JSON-RPC error rather than a re-initialize nudge, so the client has no protocol-level signal to drop the now-invalid session and start over — it just keeps replaying the dead header. The fix is entirely client-side: reconnect the connector (reload it in the client's settings, or restart the session). Newly opened connections were never affected — they open against the stateless server, are issued no session id, and therefore send no session header.

Observed for real on the 0.1.33 → 0.1.34 deploy (2026-07-30): one Claude connector that had been connected across the upgrade failed every call with the above, while a second connector entry against the same server worked normally — which is what isolates it to a stale client session rather than a server or protocol fault.

Practical consequences when planning the deploy:

- **The server is fine.** Don't debug the deployment on this symptom. The error text names the cause exactly, and `/health` plus a fresh client will both be green while an old connection is still failing.
- **Warn anyone using a shared remote deployment**, since their connectors break at a moment they didn't choose. A single-user homelab is a "reconnect and move on"; a shared one is a support ticket per user.
- It applies to the reverse flip too (stateless → stateful): a 2026-07-28 client sending a session id to a stateful server gets `-32022 UnsupportedProtocolVersion`. Treat any transport-mode change as client-affecting, not purely server-side.

## .NET SDK / runtime

`net11.0` is declared once in `Directory.Build.props` for the solution; that's the place to change it. `tools/Mailvec.ParserBench` (outside `Mailvec.slnx`) declares its own and moves with it. The root `global.json` sets the minimum SDK and rolls forward to the newest installed one in the same major.minor. Dependabot depends on it (see "Dependabot reads its SDK from `global.json`" above).

A TFM bump (e.g. `net11.0` → `net12.0`) has fanout:

1. Install the matching SDK on the build host — `ops/build-mcpb.sh` runs `dotnet publish -c Release -r osx-arm64 --self-contained true` and ships the runtime inside the bundle.
2. Re-run `ops/install-stdio-launcher.sh` so the stdio launcher at `~/.local/bin/mailvec-mcp-stdio` (which exports `DOTNET_ROOT`) resolves to a runtime that exists. It republishes, re-signs, and rewrites the launcher — all three matter here, since the launcher is what bakes in the `DOTNET_ROOT` that a TFM bump invalidates.
3. Rebuild + reinstall the MCPB with `--bump` so end-users' Claude Desktop instances pick up the new self-contained runtime.
4. Move the Dockerfile's `dotnet/sdk` and `dotnet/aspnet` FROMs to the new major (tag **and** digest) in the same change. The container publish is framework-dependent, so the `aspnet` image must carry the TFM's runtime — a `net11.0` app will not start on `aspnet:12.0`, and the reverse fails the same way. Move the `Microsoft.Extensions.*` / `Microsoft.AspNetCore.*` / `Microsoft.Data.Sqlite.Core` band to the new major at the same time, the whole cluster at once.
5. Dependabot is told to ignore majors for those packages and both images (`.github/dependabot.yml`), so it will not propose this for you, and it won't propose the *next* major either until you revisit those ignore rules.
6. Move `dotnet-version` in every workflow that installs an SDK (`grep -rn dotnet-version .github/workflows`). On 2026-11-14 that was four places: `ci.yml` (twice), `gmail-traces.yml`, `cloud-smoke.yml`.
7. Remove package references that the new shared framework now supplies. NuGet reports each one as `NU1510` ("will not be pruned … does not need to be referenced explicitly"), and `TreatWarningsAsErrors` turns that into a build failure. Delete the `PackageReference` lines **and** the `PackageVersion` entries in `Directory.Packages.props`; don't `NoWarn` it. For `net11.0` the affected references were `Microsoft.Extensions.Options` and `Microsoft.Extensions.Logging.Abstractions`, in `Mailvec.Core`, `Mailvec.Parsing` and `Mailvec.OcrBench`. The full list for 11 is in Microsoft's breaking-change note "Some Microsoft.Extensions packages included in shared framework". Expect more of the same at 12.

8. Move the SDK the Claude cloud environment installs. The setup script's master copy is Knapper's `ops/claude-cloud-setup.sh`, which also covers Mailvec: change its `DOTNET_CHANNEL` there (it takes the latest patch of that channel from Microsoft's release metadata), then re-paste it into the environment settings.
9. Move `version` in `global.json` to the new major's first SDK. Leave it behind and Dependabot's NuGet updates stop without an error.
10. Update the SDK named in the deprecated install's prerequisite check (`ops/install.sh`, `ops/install-all.sh`, `docs/getting-started-macos.md`), and `ops/run-mcp-stdio.sh`, which runs a `bin/Debug/<tfm>/` path directly. `git grep -n 'net<old>\.0\|\.NET <old>'` finds the stragglers.

Steps 1–3 and 10 apply only to the deprecated launchd/MCPB install; skip them once it is removed.

Bundle size grows roughly with each runtime major.

**Check before a TFM bump, in this order:**

1. **Is it a support-window gain?** Look up the end-of-support dates on Microsoft's [.NET support policy](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core) page. An STS release can end on the *same day* as the LTS before it, which makes the move a cost with no runway.
2. **Does every host's CPU meet the new floor?** .NET 11 raised the x86/x64 minimum from x86-64-v1 to x86-64-v2 (CX16, POPCNT, SSE3, SSSE3, SSE4.1, SSE4.2). Below it the process refuses to start ("The current CPU is missing one or more of the baseline instruction sets"). ReadyToRun code now targets x86-64-v3 on Linux, and a v2-only CPU falls back to the JIT at startup. arm64 floors did not move. The trap is a VM: a hypervisor CPU model such as QEMU's `kvm64` presents x86-64-v1 even on a modern host. Verify inside the VM that runs the containers, not on the hypervisor:
   ```sh
   for x in cx16 popcnt pni ssse3 sse4_1 sse4_2 avx2 bmi2 fma movbe; do grep -qw "$x" /proc/cpuinfo && echo "$x ok" || echo "$x MISSING"; done
   ```
   (`pni` is how Linux names SSE3. The first six are the v2 floor, and the rest are the v3 ReadyToRun target.)
3. **Trial-build without touching the working tree.** Export `HEAD` to a scratch directory, retarget it there, and build, test and smoke-test inside the new SDK container. Nothing on the host changes, so the frozen-corpus machine is safe:
   ```sh
   git archive HEAD | tar -x -C "$SCRATCH" && cd "$SCRATCH"   # then retarget, bump the cluster, fix NU1510
   docker run --rm -v "$PWD":/src -w /src -e VSTEST_ARTIFACTS_BASE_DIRECTORY=/tmp \
     mcr.microsoft.com/dotnet/sdk:<major>.0 \
     bash -c './ops/fetch-sqlite-vec.sh && dotnet build Mailvec.slnx -c Release && dotnet test Mailvec.slnx -c Release --no-build'
   # then point the Dockerfile FROMs at the new major and run:
   docker build -t mailvec-trial --target runtime . && ops/image-smoke.sh mailvec-trial
   ```
   The `VSTEST_ARTIFACTS_BASE_DIRECTORY` variable silences a .NET 11 SDK warning: in a container the default `/run/user/<uid>` does not exist. Two `DoctorCommandHelpersTests` (`InContainer_is_false_on_a_normal_dev_machine`, `Mixed_binaries_warn_and_name_both_versions`) fail in **any** container, on 10 as well as 11. They assume a Mac, so they are not a TFM regression.

### .NET 10 → 11 (2026-11-14)

Adopted at GA (SDK 11.0.100), after first being assessed and set aside. Re-check the dates before relying on this for the next move.

- **Support:** .NET 11 (STS) and .NET 10 (LTS) both end on 2028-11-14, so the move bought no support runway; it was taken for its own sake. .NET 12, the next LTS, is expected 2027-11. Move to it before 11's end of support.
- **Trial result (before adopting):** after steps 2, 4 and 7 above, the solution built clean with warnings as errors. All tests passed apart from the two container-only failures noted above. The linux/arm64 image passed `ops/image-smoke.sh`: vec0 loaded, `/up` answered, PdfPig + MimeKit extracted text, and PDFium + SkiaSharp rendered a page. `MessageBodyHasherTests.Serialized_body_bytes_are_pinned_across_library_upgrades` passed, so stored `content_hash` values survive the runtime change. Not run: the amd64 image, or an eval baseline.
- **Adoption result:** all 1,807 tests passed on macOS arm64 (no container failures there). The checkout needed `ops/fetch-sqlite-vec.sh` first, which is unrelated to the TFM: without `vec0.dylib`, every database test fails with "sqlite-vec extension not found". The cloud environment's move to `ppa:dotnet/backports` was **not** verified from a cloud session when it landed.
- **Breaking changes reviewed against this codebase.** None required a code change beyond step 7, but re-check them at the next major:
  - *ConcurrencyLimiter middleware removed* (ASP.NET Core 11). Not used here: the `/mcp` limit is `AddRateLimiter` + `RateLimitPartition.GetConcurrencyLimiter`.
  - *Kestrel rejects connection-specific headers on HTTP/2 and HTTP/3*. The tunnel reaches mcp over HTTP/1.1. If that hop is ever switched to h2c, re-check it.
  - *Empty strings in chained configuration override earlier providers*. Applies only to `AddConfiguration(IConfiguration)` chaining. `AddMailvecSharedConfig` inserts a `JsonConfigurationSource` directly, so this is unaffected. A future refactor that chains config would change what an empty env value means.
  - *`IHost.RunAsync` throws when a `BackgroundService` fails*. Exit code becomes non-zero instead of 0. `restart: unless-stopped` restarts on either, so this changes nothing in compose and makes the failure visible.
  - *`PackagePart.GetStream()` non-seekable in ReadWrite packages*. OpenXml opens attachments read-only, which was already forward-only.

## sqlite-vec dylib

Pinned by the `VERSION="..."` default in `ops/fetch-sqlite-vec.sh` (today `0.1.9`). Bump by editing the script. For one-off testing: `SQLITE_VEC_VERSION=x.y.z ./ops/fetch-sqlite-vec.sh`.

**A version bump is also a checksum bump — the script fails closed until you do it.** Each release asset's SHA-256 is pinned in `expected_sha()`, because this library is loaded into *every* Mailvec process through SQLite's extension API: it is arbitrary code execution by design, and a GitHub release asset can be replaced after the tag exists. There is no bypass flag, deliberately. The bump loop is:

1. Set the new `VERSION` and run the script once **per RID** (`osx-arm64`, `linux-x64`, `linux-arm64` — the Docker build fetches the two Linux ones, so all three need recording or the image build breaks).
2. Each run fails with the SHA-256 it computed and prints the exact `expected_sha()` line to paste.
3. **Confirm each digest against the upstream release page before pasting it.** Pasting whatever the script printed makes the pin a record of what you downloaded, not of what upstream published — which is the one thing it exists to distinguish.

A *mismatch* against a recorded version (as opposed to a missing record) means either upstream replaced the asset or the download was tampered with. Don't paste over it to make the error go away; find out which.

After fetching, run a semantic search against the existing DB before committing — vec0's stored format has been stable across 0.1.x but a breaking change would silently corrupt similarity scores rather than fail loudly.

The dylib is also bundled into `dist/mailvec-<version>.mcpb` via `Directory.Build.props`'s `<None>` copy, so a dylib bump requires `ops/build-mcpb.sh --bump` to ship to Claude Desktop users.

**Don't switch to the NuGet wrapper** (`sqlite-vec` 0.1.7-alpha.2.1, prerelease for over a year, lags upstream).

## PDF rendering (PDFtoImage / PDFium)

The `get_attachment_page_image` MCP tool rasterises PDF pages via `PDFtoImage` (pinned in `Directory.Packages.props`), which wraps Google's PDFium plus SkiaSharp — both **native**. Unlike `vec0.dylib` these arrive through NuGet, not a fetch script: bumping `PDFtoImage` pulls matching `bblanchon.PDFium.*` and `SkiaSharp.NativeAssets.*` transitively for `osx-arm64` / `osx-x64` / `linux-x64` / `linux-arm64`.

- The `PackageReference` lives in `Mailvec.Parsing` (the one project that holds every mail-content parser; it absorbed the former `Mailvec.Pdf`), reached only through `IMailParser` by `Mailvec.Mcp` (`get_attachment_page_image`, `view_attachment` image normalisation) and `Mailvec.Embedder` (the scanned-PDF / image OCR pass). `Mailvec.Core` must stay free of every parser package — `ParserBoundaryTests` enforces it. The MCP test project also references `SkiaSharp` directly to decode rendered images.
- After a bump: `dotnet test tests/Mailvec.Mcp.Tests` — the page-image tests do a real PDFium render, so they fail loudly if the native lib doesn't load on the current RID. Then rebuild the MCPB; the natives ship inside the self-contained bundle and grow it by a few MB.
- The Linux assets come via `SkiaSharp.NativeAssets.Linux.NoDependencies` (transitive), so no system `fontconfig`/`freetype` would be needed on a headless box. (Load-bearing for the Docker/Linux deployment — `ops/fetch-sqlite-vec.sh` fetches a Linux `vec0.so` for `linux-x64`/`linux-arm64`, and `docs/deploy-docker.md` is the non-launchd service story.) Don't add the plain `SkiaSharp.NativeAssets.Linux` (it pulls those system deps) and keep its version matched to the resolved `SkiaSharp`.
- `PdfRenderer` is `[SupportedOSPlatform]`-gated to macOS/Linux/Windows; if a bump changes those annotations, the build fails with CA1416 (warnings-as-errors).

## SQLite itself

Ships inside `SQLitePCLRaw.bundle_e_sqlite3` — bump the bundle to bump SQLite. WAL mode and FTS5 syntax are stable across SQLite versions. On a major bump, verify:

- `vec0` still loads (a startup failure shows up immediately as `mailvec status` erroring on connection open).
- `PRAGMA journal_mode = WAL` via `ExecuteScalar` still flips the file: read header bytes 18-19 — `02 02` for WAL, `01 01` for journal.

## Ollama and the embedding model

- **Install the cask, not the formula.** Use `brew install --cask ollama-app` (Ollama's own prebuilt app), not `brew install ollama`. The Homebrew *formula* bottle has shipped incomplete on arm64 — bundling only the MLX runner and no `llama-server`, so GGML models like `mxbai-embed-large` fail with `llama-server binary not found`. Symptom: Ollama answers `GET /api/tags` (200) but every `/api/embed` hangs to timeout, so the embedder stalls while liveness checks look green. Mailvec's readiness probe (`OllamaClient.PingAsync` does a real embed, not a `/api/tags` ping) catches this and flips `/health` to degraded. If a `brew upgrade` ever pulls a broken formula bottle: `brew services stop ollama && brew uninstall ollama`, then install the cask. Verify a fix with `curl -s http://localhost:11434/api/embed -d '{"model":"mxbai-embed-large","input":"hi"}'` — it must return a vector, not hang.
- **Ollama floor:** ≥ 0.21.2, for `truncate: true` on batched `/api/embed`. Older versions ignore the flag and produce HTTP 400s on overflow, which is when the client-side fallback in `OllamaClient.EmbedAsync` kicks in (see Phase 2 gotchas in `CLAUDE.md`).
- **Embedding model:** schema-coupled to a fixed per-DB `FLOAT[N]` dimension (1024 with the default mxbai model — `N` is substituted from `Ollama:EmbeddingDimensions` at fresh-DB creation). **Switch it only with `mailvec switch-model --model <name> --dims <n>`** — it rebuilds the `chunk_embeddings` vec0 table at the new dimension, clears chunks, re-queues every message, and updates `metadata` in one transaction. Do **not** hand-edit the schema or manually reindex: mixing vector spaces silently corrupts similarity scores in ways that look plausible. See the embedding-model invariant in `CLAUDE.md` and `docs/contributing/embedding-experiments.md`.
- **Vision model (OCR):** `Ollama:VisionModel`, default `qwen2.5vl:7b`, used by the embedder's scanned-PDF OCR pass (`Embedder:OcrEnabled`, on by default). Pull it with `ollama pull qwen2.5vl:7b`. Unlike the embedding model it is **not** schema-coupled — swap it freely (no reindex); only newly-OCR'd PDFs use the new model, and you can re-run OCR on existing ones by resetting their `extraction_status` from `ocr` back to `no_text`. If it isn't pulled, OCR logs a warning and skips (scanned PDFs stay `no_text`); `mailvec doctor` flags it. Loaded on demand, not pinned — see the OCR design doc. There is no hard version floor today; `/api/generate` with `images` is long-standing.


## Alpine base image (the mbsync sidecar: isync, goimapnotify)

The `mbsync` image is `alpine:<minor>@<digest>` plus two packages, `isync` and `goimapnotify`, installed unpinned from that Alpine branch. Dependabot's digest bumps (`docker-all` group) can therefore move either package, and a new Alpine **minor** usually does. Check what a candidate base ships before merging the bump:

```sh
docker run --rm alpine:<minor>@<digest> sh -c 'apk add -q --no-cache isync goimapnotify && apk list -I isync goimapnotify'
```

Then run the sidecar's own tests **inside the candidate image**, not just in CI. CI runs the loop under dash with Ubuntu's awk and sed; the image runs it under busybox for all three, and busybox moves with every Alpine release. This is the only check that sees a busybox difference in the `mbsyncrc` parser or the config generation (verified 2026-10-03 against 3.24: all 13 pass):

```sh
docker build --target mbsync -t mailvec-mbsync:check .
docker run --rm --user root -v "$PWD:/src:ro" mailvec-mbsync:check \
  sh -c 'apk add -q --no-cache python3 && cd /src && python3 -m unittest discover -s ops/tests'
```

If `goimapnotify` moved, re-check by hand the behaviour the optional IDLE support (`MBSYNC_IDLE_FOLDERS`) relies on: the generated config keys (`tls`, `tlsOptions.starttls` / `rejectUnauthorized`, `passwordCMD`, `boxes[].mailbox` / `onNewMail`) are still read, folders are opened read-only, and a rejected login or unknown folder still **exits** (the supervisor's backoff is what bounds retries; a version that instead retried internally without backoff would hammer the account). The tests use a stand-in binary and cannot see any of this; [`ops/tests/test_mbsync_idle.py`](tests/test_mbsync_idle.py)'s docstring records what was verified for 2.5.4 and how. A real IMAP account with IDLE enabled is the final check: `docker compose logs mbsync` shows one `Watching mailbox` line per folder.

## Upgrading an older compose deployment across the embedding-providers change

`compose.yml` now unconditionally declares the `embedding_api_key` secret
(mounted into mcp and embedder), and compose refuses to start a service whose
file-backed secret is missing. **Before `docker compose pull && up -d` on an
existing installation, create the file** — empty is correct for Ollama-only
deployments:

```sh
umask 077
: > secrets/embedding_api_key
chmod 600 secrets/embedding_api_key
```

Skipping this fails the stack at create time with a missing-secret error —
loud, but avoidable. The rollout checklist in `docs/deploy-docker.md` applies
as usual.

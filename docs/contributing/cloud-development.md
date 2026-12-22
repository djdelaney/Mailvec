# Developing in Claude cloud sessions

Mailvec can be developed from [Claude Code cloud sessions](https://code.claude.com/docs/en/claude-code-on-the-web)
(Anthropic-hosted Linux VMs): build and the full .NET test suite. This page
covers how to set up an environment, how to check that it's sound, and what
stays on the development Mac or in CI.

Like the ops runbooks, this page describes how to VERIFY the environment
rather than asserting what it is. Anything observed is dated and has a command
to re-check it.

## Setting up the environment

The environment can serve Mailvec alone or alongside other repositories in
the same session. It is provisioned in two steps, which run at different
times:

| | Runs | Installs |
|---|---|---|
| **Setup script** (claude.ai environment settings) | As root, after the session's repositories are cloned, starting in the directory that holds the checkouts. Only when a container is built fresh; its result may be cached and reused. | The .NET 11 SDK (Microsoft's tarball, checked against the published SHA-512), pinned ripgrep, the `sqlite3` CLI, and sqlite-vec for any checkout carrying `ops/fetch-sqlite-vec.sh`. The master copy is [Knapper's `ops/claude-cloud-setup.sh`](https://github.com/djdelaney/Knapper/blob/main/ops/claude-cloud-setup.sh), which serves Knapper as well; Mailvec doesn't use the ripgrep. |
| **SessionStart hook** ([`.claude/settings.json`](../../.claude/settings.json)) | After the clone, on every startup and resume, in a session whose project is this repository | The sqlite-vec loadable into `runtimes/<rid>/native/`: [`ops/claude-session-start.sh`](../../ops/claude-session-start.sh) → [`ops/fetch-sqlite-vec.sh`](../../ops/fetch-sqlite-vec.sh) |

sqlite-vec installs into the checkout's gitignored `runtimes/` directory,
which `Directory.Build.props` copies into every `bin/`. Both steps install it,
because each misses a case. A session carrying several repositories never
loads this repo's `.claude/settings.json`, so the hook does not run there and
only setup installs it; without it about 650 tests fail with "sqlite-vec
extension not found" (observed 2026-11-23). Setup, in turn, runs only for a
fresh container, while the hook runs on every startup and resume and
otherwise just reports "already installed". Both go through
`fetch-sqlite-vec.sh`, which keeps the library's SHA-256 pin in one place.
The hook exits immediately unless `CLAUDE_CODE_REMOTE=true`, so on the dev
Mac it does nothing.

In the environment's settings (at [claude.ai/code](https://claude.ai/code), open the environment for editing; Anthropic's [cloud environments guide](https://code.claude.com/docs/en/cloud-environments#configure-your-environment) shows where):

1. **Network access.** Setup and build need the Ubuntu archive, nuget.org,
   Microsoft's `builds.dotnet.microsoft.com` (the SDK's release metadata and
   tarball), and GitHub release downloads (`release-assets.githubusercontent.com`,
   for ripgrep and sqlite-vec). A refused host fails setup at the step that
   needed it; add it under a custom allowlist.
2. **Environment variables:**
   ```
   DOTNET_NOLOGO=1
   DOTNET_CLI_TELEMETRY_OPTOUT=1
   VSTEST_ARTIFACTS_BASE_DIRECTORY=/tmp
   ```
   The last one is for `dotnet test` as root in a container: the SDK wants a
   private directory under `/run/user/0`, which does not exist here, and
   without the variable every test project prints a warning that blames an
   outdated `Microsoft.NET.Test.Sdk`.
3. **Setup script:** paste the whole of
   [Knapper's `ops/claude-cloud-setup.sh`](https://github.com/djdelaney/Knapper/blob/main/ops/claude-cloud-setup.sh).
4. **API credential (optional, for hosted embeddings):** under **API
   credentials**, add a **Bearer** credential: allowed website
   `api.fireworks.ai`, header `Authorization`, prefix `Bearer`, and as the
   value a Fireworks key **dedicated to this environment** with a low spend
   limit, never the production key. The proxy attaches it to requests for
   that host after they leave the VM, so it never reaches the session, and
   the host needs no allowlist entry. It applies to every session in the
   environment until deleted. API credentials exist on Pro and Max plans
   only. Used by the dev corpus's `--embedding fireworks`
   ([dev-corpus.md](dev-corpus.md#embeddings)).

**The file in Knapper is the master copy; the settings field holds a
paste.** This repo keeps no copy, so the two cannot drift apart. Change the script through a PR there, then re-paste it. Re-pasting also
rebuilds the environment cache. Knapper's CI checks that the script parses
and that its ripgrep pin matches Knapper's, but nothing can check that the
pasted copy matches the file. This repo's CI runs the hook after its own
sqlite-vec fetch and requires it to report the install as current (the
`dotnet-linux` job in `ci.yml`).

Setup output is written live and also to `/var/log/dotnet-env-setup.log`,
which a session can read afterwards.

## Checking a new environment

You can't run commands on the VM yourself; the session's agent does. After
creating the environment or re-pasting the setup script, start a session on
this repo **with the Mailvec connector off** and send it the prompt below.
The prompt only asks for a report. To record the result, send "update the
table in docs/contributing/cloud-development.md with these observations and
open a PR" as a follow-up.

````text
This is a verification run of this cloud environment for Mailvec. Report
what you find; do not fix anything, edit files, commit, or push. Do not use
any Mailvec or mail connector. Run each step even if an earlier one fails.

0. Which code. Run `git fetch origin`, then report `git rev-parse --short HEAD`,
   `git branch --show-current`, and `git branch -r --points-at HEAD`.
   The session may work on its own `claude/...` branch created from the
   branch it was started on, or directly on that branch, so comparing
   against the current branch proves nothing. The last command is what names
   the code under test. If no remote branch other than a session-created
   `claude/...` one points at HEAD, say so at the top of your report: the
   results describe an older commit. (The hook's "already installed" no
   longer distinguishes a continued session from a fresh one: the setup
   script installs sqlite-vec before the hook runs.) Test HEAD as it is; do
   not pull.

1. Setup script. Run `tail -1 /var/log/dotnet-env-setup.log` (expect
   "setup complete") and `grep -nE '^(E|W):|WARNING' /var/log/dotnet-env-setup.log`
   (expect no output). If the log is missing, say so. That means the setup
   script in the environment settings is not the current shared one (the
   master copy is Knapper's ops/claude-cloud-setup.sh).

2. SessionStart hook. Quote the "Claude cloud session: sqlite-vec …" line
   from your starting context, or say it is absent. It is absent in a session
   carrying several repositories, where the hook does not run and the setup
   script installed the library instead. Then run
   `CLAUDE_CODE_REMOTE=true ops/claude-session-start.sh` and quote its
   output (expect "already installed"), plus
   `ls -l runtimes/linux-x64/native/` and `cat runtimes/linux-x64/native/VERSION`.

3. Build and test, as CI's Linux job does:
   `dotnet build --configuration Release`, then
   `dotnet test --configuration Release --no-build`.
   Report `dotnet --list-sdks`, then the passed/failed/skipped totals per
   test project. The pass is 0 failed. For each failure, give the test name
   and the first lines of its error. An error loading the vec0 extension
   means step 2 failed, so say so rather than diagnosing further. Four
   tests return early as root, by design, and report as passed: see
   "Running as root" in docs/contributing/cloud-development.md. Any other
   test whose failure comes from chmod not stopping root is a finding;
   name it.

4. Machine facts, one value per line with the command's raw output:
   `cat /etc/os-release` (PRETTY_NAME), `uname -a`, `id -u`, `nproc`,
   `free -g`, `df -hT .`, `docker info --format '{{.ServerVersion}}'`.

5. Docker image build (the Dockerfile has never been built in this
   environment). If `docker info` cannot reach the daemon, start one with
   `nohup dockerd > /tmp/dockerd.log 2>&1 &` and poll `docker info` for up
   to 60 s. If it never answers, report the last ~20 lines of
   /tmp/dockerd.log and stop this step. Once the daemon answers, run
   `docker build -t mailvec-cloud-check .` with a 30-minute limit. Report
   whether it succeeded and how long it took. On failure, report the
   failing step and its last ~20 lines, and don't try to fix it. A
   `curl: (60) SSL certificate problem` at `fetch-sqlite-vec.sh` is the
   known result (see "What the machine is"): report it as "known" and
   say whether anything about it has changed.
   Afterwards, `docker image rm mailvec-cloud-check`.

6. Hosted embeddings over a synthetic corpus. Run `dotnet build` once, then
   `dotnet run --no-build --project tools/Mailvec.DevCorpus -- /tmp/mvdev --embedding fireworks`,
   then, in ONE shell that has sourced /tmp/mvdev/env.sh, start each service
   with `dotnet run --no-build --project …` in the background and stop it with
   `kill` (SIGTERM: a background job started from a script ignores SIGINT).
   Run src/Mailvec.Indexer until it logs "MaildirScanner: seen=…" and stop it;
   run src/Mailvec.Embedder until `dotnet run --no-build --project src/Mailvec.Cli -- status`
   shows every message embedded (stop it after 10 minutes regardless), then
   stop it. Messages under Embedder:MinBodyCharsForVector (100) are stamped
   with zero chunks by design, so "embedded" and "has chunks" differ. Report: the scanner line; the status output's Messages,
   Embeddings, Embed model and Embed space lines; any embedder log line at
   Warning or above (first occurrence of each, verbatim); the top 3 results
   of `dotnet run --project src/Mailvec.Cli -- search --hybrid "greenhouse sensors"`;
   and the summary table of
   `dotnet run --project src/Mailvec.Cli -- eval --queries "$MAILVEC_DEV_EVAL_QUERIES"`.
   A 401 from api.fireworks.ai means the proxy attached no working
   credential; a 403 "Host not in allowlist" means the request bypassed the
   agent proxy. Say which, and stop this step. Never print, search for, or try to
   recover a key: there is none in this VM, by design.

End with a summary table: step, result (pass / fail / not run), and one
line of evidence each.
````

**What passing looks like:** steps 1–3 pass with 0 failed tests. Step 5 is
informational until it has succeeded once (it can't yet; see below). When it has, image changes can be
checked in a session, not only by `publish-images.yml`, and this page should
say so.

**Start a new session for every run**, from the branch under test, and
copy the prompt from that branch. A resumed session never pulls.

**Egress is an explicit proxy** (observed 2026-09-25, run 6 on `dev-corpus`).
A request that ignores `HTTPS_PROXY` gets a 403 "Host not in allowlist" for any
host outside the environment's network list. API credentials are attached only
on the proxied path. So a client that bypasses the proxy can neither reach a
credential's host nor receive the credential. Mailvec's hosted client bypasses
it by design (`HostedHttp`); the dev profile opts back in with
`Proxy=environment`, which is refused for any profile holding a key. The same
run's 401 through the proxy was a bad key in the credential, since replaced.

**Hosted embeddings verified 2026-09-25** at e07f3eb (`dev-corpus`), step 6
with the Fireworks API credential: 22 of 22 calls returned 200, all 284
messages embedded (278 chunks; the deliberately short scenarios get none) in
about 12 s, no embedder warning, the space identity and config hash matched,
and hybrid search for "greenhouse sensors" put the DOCX/XLSX/PPTX message
first on both legs while the vector leg alone surfaced two more receipts.
The dev eval scored 1.000 in all three modes. That shows the plumbing works;
it is not a quality number, because its queries share words with their
targets.

**Verified 2026-09-25** at eea92b9 (the merge of PR #41), from a new
session started on `main`: steps 0–4 pass, 1,470 passed, 0 failed,
0 skipped. Step 5 fails as described below. Getting there took five runs,
and their failure signatures are worth recognising:

- **Hook missing** (run 1, a `main` without `.claude/settings.json`): a
  clean build, then 654 of 1,470 tests failing with "sqlite-vec extension
  not found".
- **A root-sensitive test without a guard** (run 2): one `SetUnixFileMode`
  test failing because root read the file anyway. See "Running as root".
- **Stale code** (runs 3 and 4 on `claude-cloud-env`, and again on
  `dev-corpus`): HEAD behind the pushed branch, re-reporting a failure
  already fixed. The `dev-corpus` case was a continued session: its
  starting line said sqlite-vec was "already installed", which a fresh clone
  never said. Step 0 reported both signs until the setup script began
  installing sqlite-vec (2026-11), which makes the hook say "already
  installed" in fresh sessions too; the branch check is the sign that
  remains. In a continued session,
  `git pull --ff-only` and re-running the affected step is quicker than a
  new session.

## What the machine is

Observed 2026-09-25 by a session's agent, using the prompt above. Re-check
with the commands in the right-hand column:

| Property | Observed | Re-check |
|---|---|---|
| OS | Ubuntu 24.04.4 LTS, x86_64 | `cat /etc/os-release`; `uname -a` |
| Kernel | 6.18.44 Firecracker microVM (`-fc-` build) | `uname -a` |
| User | root (uid 0) | `id -u` |
| Resources | 4 CPUs, 15 GB RAM, no swap. ext4 on `/dev/vda`, 30 GB free for the session. | `nproc`; `free -g`; `df -hT .` |
| .NET SDK | 10.0.112 (Ubuntu's archive build, `/usr/lib/dotnet`) | `dotnet --list-sdks` |
| Docker | `docker` and `dockerd` installed in `/usr/bin`, **daemon not running**: no `/var/run/docker.sock`. `nohup dockerd &` brings one up in ~4 s (server 29.3.1). | `docker info` |
| Outbound HTTPS | Re-signed by the session's egress proxy. The host trusts the proxy's CA (the agent reported `/root/.ccr/ca-bundle.crt`); containers don't. | `curl -sv https://github.com 2>&1 \| grep issuer` |

Anthropic's [cloud environment docs](https://code.claude.com/docs/en/cloud-environments)
list Docker as preinstalled. The binaries are there, but nothing starts the
daemon. **The image doesn't build here yet.** Base images pull fine (the
daemon trusts the proxy), but the first network call inside a build step
fails: `fetch-sqlite-vec.sh` at `build 4/4` gets `curl: (60) self-signed
certificate in certificate chain`, because the build container has only
the base image's CA store. The Dockerfile itself was never reached, so this
says nothing about it.

Making it build means getting the proxy CA into every stage that fetches
over HTTPS: the SDK stage (curl, NuGet) and the mbsync stage (`apk`). The
runtime stage's `apt-get` uses the plain-HTTP Debian archive and fetched
fine (observed 2026-09-25). That must not change the image the release path
produces. The unexplored option that needs no Dockerfile edit is to
override each `FROM` with a local CA-augmented copy through BuildKit's
`--build-context`. Until someone does that, open a PR to verify a Dockerfile
change: `ci.yml`'s `image` job builds both images on amd64 and arm64 and runs
`ops/image-smoke.sh` against them. If Docker does become usable, starting
`dockerd` belongs in the SessionStart hook, not the setup script: the
environment cache keeps files, not running processes.

## Running as root

Root reads through file mode `000`, so four tests that remove read
permission to simulate an unreadable file `return` early when
`Environment.IsPrivilegedProcess` is true. In a cloud session they report
**passed**, not skipped. They are:

- `MaildirScannerTests.Unreadable_folder_is_skipped_and_deletion_reconciliation_deferred`
- `MaildirScannerTests.Unreadable_cur_subdir_is_skipped_and_deletion_reconciliation_deferred`
- `MaildirScannerTests.Transient_ingest_failure_on_a_changed_file_does_not_mask_the_change`.
  This one was missed until the 2026-09-25 cloud run failed it.
- `AttachmentOcrServiceTests.A_permission_denied_eml_backs_off_instead_of_retiring`

CI is unprivileged and runs them for real, so CI remains the authority for
these four tests. A new test that simulates a failure with
`SetUnixFileMode` needs the same guard, or it fails in every cloud
session. The tests that check key-file mode *bits*
(`EmbeddingRegistrationTests`, `VisionRegistrationTests`,
`ConnectionFactoryTests`) inspect modes rather than attempting a read, so root
doesn't change their outcome.

## There is no mail here

A cloud VM has no archive, no Maildir and no Ollama. The unit and integration
tests build their own fixtures and fakes, so none of that matters for
`dotnet test`. It matters for running a service by hand:

- **Generate a synthetic mailbox** with
  `dotnet run --project tools/Mailvec.DevCorpus -- /tmp/mvdev`, then
  `. /tmp/mvdev/env.sh` and run the indexer, CLI or MCP server from that
  shell. See [dev-corpus.md](dev-corpus.md). The vec0 path resolves to
  `runtimes/<rid>/native/` automatically.
- **Without an embedding backend**, keyword search, `get_email`, `get_thread`
  and the attachment tools work. `hybrid` (the default search mode) and
  `semantic` answer with a "retry with mode=keyword" error, and the embedder
  cannot run.

The **frozen-corpus block** at the top of `CLAUDE.md` / `AGENTS.md` describes
the development Mac. Nothing it guards exists on a cloud VM, and the launchd
scripts it forbids are macOS-only anyway.

## Keep dev sessions away from the live mailbox

A cloud session can have claude.ai connectors enabled, including the
production Mailvec connector. That connector serves your real mail, whose
every byte is sender-controlled text, to an agent that in a dev session can
also push branches and run arbitrary commands. **Leave it off in development
sessions.** Development doesn't need it: the test suite builds its own data.

## What stays on the Mac or in CI

| Task | Where | Why not from a cloud session |
|---|---|---|
| Eval runs and `baselines/` | Dev Mac | They measure the frozen real corpus. Numbers from any other corpus aren't comparable. See [local-dev-dataset.md](local-dev-dataset.md). |
| `ops/install*.sh`, `redeploy.sh`, `stop.sh`, MCPB build and signing | Dev Mac (and refused there while frozen) | launchd and codesign are macOS-only. |
| `tests/Mailvec.CloudSmoke.Tests` | CI (`cloud-smoke.yml`) | They need a key the test process itself holds (`Auth:Scheme=bearer`), and that doesn't belong in a cloud environment's variables. Setup step 4's API credential is different: the proxy attaches it and no process ever holds it. |
| Releases (`ops/release.sh`, `v*` tags) | Dev Mac, on explicit approval | Cloud sessions should push only to their own working branch and open a PR. Don't count on the `main` ruleset to enforce that: a session acts on GitHub as the account that started it, so an admin's session can bypass it. See Merging to main and Releases in `CLAUDE.md`. |
| Deployment, the homelab, `/health` on the live stack | Dev Mac / homelab | Needs the production network and credentials, which cloud sessions don't have and shouldn't be given. |

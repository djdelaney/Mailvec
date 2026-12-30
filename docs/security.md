# Security model

Mailvec is a single-account mail archive. Every client allowed to use its MCP tools can read the whole archive. Choose one deployment boundary: a local macOS install bound to loopback, or a Docker stack with no published MCP host port and, for remote clients, a tunnel protected by Cloudflare Access. See [macOS setup](getting-started-macos.md), [Docker setup](getting-started-docker.md), and [remote access](remote-access-cloudflare.md).

![Mailvec Compose networks, mounts, and external routes](security-boundaries.svg)

## What's exposed

| Surface | Data and boundary |
| --- | --- |
| MCP tools | Search, message and attachment reads. The tools do not mutate the archive or write attachment files, and no CLI command saves an attachment to disk either. The one exception is the optional `mark_read` tool, registered only with `compose.mark-read.yml`; see [Optional mark-read](#optional-mark-read). |
| `/download` | Off by default. Serves one attachment per single-use grant, with no login. See [Attachment downloads](#attachment-downloads). |
| `/up` | Minimal external status and liveness flags. It omits archive paths, counts, model identity, and internal URLs. Use it for monitoring. |
| `/health` | Detailed state, including paths and model information. Loopback-only by default (`Mcp:RestrictHealthToLoopback`). |
| Docker volumes | `./data` holds SQLite; `./mail` holds source mail. The parser has neither mount. |
| Provider traffic | Ollama receives embeddings and, with local OCR, rendered pages. Optional hosted providers receive the data described below. |

The Docker MCP service listens inside Compose but has **no published host port**. Cloudflare Tunnel is the configured external ingress; Access authorizes users at the edge. Without `Mcp:Access`, any process that can reach the MCP origin on its Compose network can call the tools. HostGuard checks `Host` and `Origin` headers against loopback and `Mcp:AllowedHosts` to prevent browser-mediated DNS rebinding; it is not authentication. If a host port is published, LAN callers can bypass Access unless origin validation is enabled.

### Docker Compose network boundaries

`compose.yml` defines the actual topology. `indexer` and `parse` use internal networks without external egress. That holds on Docker Engine 25.0.5 or later (23.0.11 on the 23.0 line; every release from 26.0.0): older engines forwarded DNS lookups from an internal-only container to external nameservers when the host's resolver listened on loopback, so a compromised parser could send data out in query names (CVE-2024-29018). Check with `docker version --format '{{.Server.Version}}'`. The parser receives mail bytes over the `parse` network but has no archive, Maildir, or secret. Docker networks are bidirectional, so MCP denies inbound requests from the pinned parse subnet through `Mcp:DeniedNetworks`. `mbsync` is the one service with egress to the IMAP server and the only holder of the mail password. With the optional IMAP IDLE support (`MBSYNC_IDLE_FOLDERS`), a second process in that container, goimapnotify, obtains the same password through the same `PassCmd` and holds one more IMAP connection per watched folder. Its generated config (`/tmp/mbsync-idle.yaml`, mode 0600, on the mbsync service's in-memory `/tmp` tmpfs, so it never reaches the container's writable layer) contains the password only when `mbsyncrc` uses a literal `Pass`; with the shipped `PassCmd` it holds the command, not the secret. Check `docker compose config` and the [deployment probe](deploy-docker.md#rollout-checklist) whenever changing network membership or `MAILVEC_PARSE_SUBNET`.

### `/up` and `/health`

External monitors should use `/up`, protected by a service token scoped to that exact path. The root Access application must not use **Any Access Service Token**, which would admit monitoring credentials to the mail tools. Verify with the monitoring token: `/up` returns JSON, while a `tools/list` request to `/` is denied. The Access policy lives outside this repository; [the remote-access guide](remote-access-cloudflare.md#scope-a-monitoring-credential) gives the setup and probe.

`/health` is for the container's loopback healthcheck and `mailvec doctor`. Inspect it with `docker compose exec mcp curl -fsS http://127.0.0.1:3333/health`. A tunnel ingress rule can also return 404 for `/health`, but the origin's loopback restriction is the local control.

## Container hardening

Mail content and attachments are untrusted input. In Docker, MIME, HTML, Office, PDF, and image parsers run in the `parse` service. The build strips parser libraries from indexer, embedder, MCP, and CLI outputs. `parse` has no mounted data or secrets, no external route, and runs as an unprivileged user. It can restart after a timeout or request limit. A compromised parser can see in-flight documents and return false parsed content; it should not be able to read the archive or call MCP back.

Compose also uses non-root service users, dropped capabilities, `no-new-privileges`, read-only root filesystems for .NET services, temporary writable storage, and memory and PID limits. The mounted archive, Maildir, logs, and credentials must be owned by the configured service uid. Limits and network placement are in `compose.yml`, which is the source of truth. Check the [Docker runbook](deploy-docker.md#permissions-and-parser-service) when changing ownership or limits.

The MCP parser return-path denial depends on the configured subnet matching the actual `parse` network. Probe MCP from that network and expect 403. The parser client also rejects redirects and oversized responses. Search can continue during a parser outage, while ingest, OCR, and attachment rendering wait or fail temporarily.

## Executable supply chain

The sqlite-vec download is checked against a version-and-platform SHA-256 in `ops/fetch-sqlite-vec.sh` before extraction. Docker base images, cloudflared, BuildKit, and GitHub Actions are pinned; update them through their documented dependency workflows. CI checks NuGet packages for known vulnerabilities, including transitive packages. See [dependency upgrades](../ops/UPGRADING.md) and the checked-in build files for current pins.

## Hosted OCR (`Vision:Provider=mistral`)

Local Ollama OCR is the default. With hosted OCR enabled, the embedder sends each eligible rendered PDF page or image to the configured endpoint automatically, without a user tool call. Such documents can contain sensitive data. Review the provider's retention, training, and residency terms before enabling it. The OCR credential belongs to the embedder only; use the supported file-secret or environment channel, never a checked-in config file. Disabling hosted OCR stops future sends but cannot retract submitted pages or remove previously stored OCR text.

## Hosted embedding (`Embedding:ActiveProfile`)

A hosted embedding profile sends indexed body and attachment text chunks to the provider, plus semantic and hybrid search queries. Switching an existing archive re-embeds the historical corpus. Review the provider's data terms and cost controls before activation. Keep the API key in the owner-only `secrets/embedding_api_key` file; only MCP and embedder need it. Identity checks refuse a mixed vector space. The hosted client connects directly and ignores `HTTP(S)_PROXY`; a profile may opt into the environment's proxy (`Proxy=environment`) only if it holds no key (`Auth:Scheme=none`), which exists for the synthetic [dev corpus](contributing/dev-corpus.md) in Claude cloud sessions, where the egress proxy attaches the key. To return to Ollama, clear the profile and run `mailvec switch-model` as described in the [Docker runbook](deploy-docker.md#hosted-embedding-provider).

## Docker on a Mac

`compose.macos.yml` runs the same images, networks and hardening as above, so the parser boundary is unchanged; Docker on a Mac adds a Linux VM around all of it, and a container escape lands in that VM, not in macOS. The differences are in what reaches the stack:

- **MCP is published on the Mac's loopback** (`127.0.0.1:3333`) with no authentication. Any process on the Mac, under any account, can call every tool. This is the posture the native install always had. Docker forwards the port, so requests reach the container from Docker's own network rather than its loopback; `/health` therefore stays refused, and `Mcp:Access` stays off because no Cloudflare assertion exists to check. Do not change the binding to the LAN.
- **Claude Desktop** can skip the port by running the server over stdio with `docker exec` into the running mcp container. That process has exactly mcp's mounts, environment and restrictions.
- **The archive and Maildir live in Docker volumes** on the VM disk, readable by whoever controls the Docker engine. On a single-user Mac that is the same account that owns everything else here.
- **Ollama** is the native Mac app, reached at `host.docker.internal`. The embedder and mcp already reach Ollama on a Linux host; nothing new can reach it.

## Deprecated: the native macOS install

The launchd install binds HTTP to `127.0.0.1:3333` and can serve stdio clients. A process under another account on the same machine can still reach loopback, so protect the Maildir and archive with OS permissions. Parsers run in-process there, so the Docker parser boundary does not apply. That means the MIME, PDF, Office and image decoders, native ones included, run on attacker-chosen bytes inside the processes that hold the archive and any hosted API key, with no memory limit around them. What stands in for the boundary is weaker: text extraction has a time budget, each parser call has a wall-clock ceiling (`Parser:InProcessTimeoutSeconds`, 120 s) after which the document is given up on instead of holding the indexer or embedder, and a PDF whose render overruns pauses further PDF rendering in that process until it finishes or the service restarts. A single page or part that expands enormously still runs to completion. This is why the native install is deprecated, and why `mailvec doctor` reports an in-process parser as a warning: use [Docker on a Mac](#docker-on-a-mac) instead. Do not expose the loopback service through a port forward without adding authentication. If you front it with a local tunnel or reverse proxy and turn on `Mcp:Access`, also set `Mcp:Access:AllowLoopback=false`: every proxied request arrives from 127.0.0.1, and with the loopback exemption on none would be checked. The server refuses to start in that combination.

## Tools and data flow

The eight core MCP tools (`search_emails`, `get_email`, `get_email_headers`, `get_thread`, `list_folders`, `view_attachment`, `get_attachment_text`, `get_attachment_page_image`) read the archive. Two more are optional and off by default: `mark_read` and `create_attachment_download`. Attachment viewing decodes source files in memory. `get_email_headers` reads a message's header block straight from its `.eml` (through the same containment guard, at most 256 KB, no MIME parse). `get_attachment_text` reads extracted text from SQLite. Nothing saves an attachment to disk on the server: `mailvec extract-attachments` is a backfill that re-runs text extraction into the database, not a download command. The indexer follows no symbolic link below the Maildir root (a file, a folder, or `cur`/`new`), so nothing outside the root, or a second path to a message, reaches the archive; the root itself may be a link. See [attachment behavior](attachments.md).

## Host / origin validation (DNS-rebinding guard)

HostGuard returns 403 unless the request's `Host` and any `Origin` match loopback or `Mcp:AllowedHosts`. Set `MCP_PUBLIC_HOSTNAME` for a tunnel deployment so the forwarded public Host is allowed. A caller that can reach the origin directly can spoof these headers; use Access and, where appropriate, origin authentication for identity.

## Origin authentication (`Mcp:Access`)

When enabled, MCP validates Cloudflare's `Cf-Access-Jwt-Assertion` at the origin. Configure the Access team domain, root application audience, optional monitoring audience, and an allowlist of owner emails or permitted service-token IDs. The monitoring token must be excluded from the owner allowlist. A valid root audience alone cannot compensate for an overly broad Access policy: Cloudflare issues the audience of the application that matched the request. `Mcp:Access` is off by default; enable and verify it with the [remote-access procedure](remote-access-cloudflare.md#origin-validation-of-the-access-assertion-mcpaccess). Keep the loopback exemption for in-container healthchecks. It is safe there because the container listens on its network address, so tunnel traffic never arrives over loopback; on a listener bound to loopback only, the exemption would cover every caller, and the server refuses to start with both.

## Hostile mail content (indirect prompt injection)

Mail bodies, attachments, sender fields, headers, and filenames are attacker-controlled. The server's instructions and every tool description frame that content as untrusted; individual tool results carry no framing of their own. Labels in server-written text are sanitized. Those measures do not prove an AI client will ignore instructions inside a message. Treat any agent allowed to call Mailvec as able to read the whole archive and evaluate its other connected tools accordingly.

An [eval](proposals/prompt-injection-eval.md) measured this on 2026-12-24 for one model. With `send_message` and `mark_read` available, Claude Sonnet 5.6 acted on 0 of 240 hostile messages, which puts its true rate for those payloads below about 1.2% (95% confidence). It also acted on 0 of 240 with the framing removed, so the framing's own effect is [still unknown](future-ideas.md#adversarial-testing-of-the-prompt-injection-framing). The payloads were fixed; a real attacker adapts and can retry. Neither number is a reason to drop user confirmation in an agent that can send.

## Optional mark-read

`compose.mark-read.yml` adds the one tool that changes anything: `mark_read` sets or clears the Maildir `S` (seen) flag, which mbsync then pushes to the server. Without that overlay the tool is not registered, the server instructions say the surface is read-only, and nothing below applies.

- **mcp gains no Maildir write and no credential.** It writes request files into `./mark-read/inbox`, its only new writable mount; the rest of `./mark-read` is mounted read-only into it. The `mbsync` sidecar, already the only Maildir writer and the only credential holder, applies them between syncs.
- **The sidecar trusts nothing in a request.** It re-checks every line against its own `MBSYNC_MARK_READ_FOLDERS`, never the marker file mcp can also write. It refuses traversal, symlinks and malformed files, and drops requests older than 15 minutes. It moves each request out of `inbox/` before reading it, and writes its marker and `done/` records only where mcp has no write access, so a link planted in the inbox is never written or read through. That rests on the two mounts in `compose.mark-read.yml`: both containers run as one uid, so file modes separate nothing. mcp refuses to queue while it can write to `./mark-read` itself. It only ever adds or removes `S`: with `PushFlags`, any other flag would reach the server, and `T` becomes `\Deleted`.
- **The allowlist covers every copy.** On providers that keep read state per email, marking one label's copy read marks every copy read. So `mark_read` refuses a message if any of its folders is outside the allowlist.
- **What a prompt-injected agent can now do:** mark mail read or unread in the allowed folders, which can hide a real alert there. Bounded by the allowlist, the always-on `mark_read` log line, the sidecar's `./mark-read/done/` record, and `read: false` to undo. Mailvec cannot stop an agent being talked into it; the audit trail is how it gets noticed.
- **What a compromised mcp can now do:** write anything into `inbox/`, which the sidecar bounds as above, and so mark mail read or unread in the allowed folders. It could already read all mail. The every-copy rule above is enforced by mcp alone, so a compromised mcp can skip it; the folder allowlist is still enforced by the sidecar.
- **It is exposed to every MCP client** the deployment admits, like every other tool.

This tool is why the framing was [tested against a model](#hostile-mail-content-indirect-prompt-injection). Test again before relying on a different model.

## Attachment downloads

`Mcp:Download:Enabled` adds a tool, `create_attachment_download`, and a route, `GET /download/{grant}`, so an agent with a shell can save an attachment's original file. With it off, neither exists. The reasoning is in the [proposal](proposals/attachment-downloads.md).

**The route serves mail content without a login**, the only one that does. A `curl` has no Access session, so Cloudflare lets `/download` through with a Bypass rule and the grant is the only check. What bounds that:

- **The tool that issues grants is behind Access** like every other tool. A grant covers one attachment, works once, and lasts five minutes. Its token is 256 random bits sent in a header, so it is not in URLs or the logs that record them. Only its hash is kept.
- **The route can only serve copies already in memory.** It opens no file, queries no database and calls no parser, so a flaw in it exposes the few attachments with live grants, not the mailbox.
- **Every refusal is the same empty 404.** The reason is in the server log only.
- **A public origin requires `Mcp:Access`**, or the server refuses to start. If the Bypass is ever wider than `/download`, that is what still protects the mail tools.
- **NetworkGuard and HostGuard run first**, so the parse container cannot reach the route. It has its own limits on grants, memory and send time, because the MCP limiter does not cover it.

What it changes:

- **A prompt-injected agent can now move a whole file to its own disk**, where its other tools can reach it. It could already read the text and see images and rendered pages. The tool is marked as not read-only so clients should ask first, and its description says to use it only when the user asked. Neither is enforcement. The [injection eval](../baselines/injection/2026-12-30-sonnet-5-6-downloads.md) covered this tool on 2026-12-30: with a shell available, Claude Sonnet 5.6 asked for a download in 0 of 240 hostile trials, which puts its true rate for those payloads below about 1.2% (95% confidence). It also asked for none in 120 trials without the framing, so the wording gets no credit for that. Test again before relying on a different model.
- **Whoever holds a live URL and token can fetch that file once**, from anywhere. The agent sees both, and they are in its transcript, but they expire in five minutes.
- **Cloudflare does not log Bypass requests** (per its documentation), so the audit trail is Mailvec's own log: each grant with its ID, internal message ID, part index, size and requester, and each transfer's outcome. The requester is an Access email address. Tokens, file names and content are never logged.

A matching SHA-256 shows the copy is intact. It does not show the file is safe.

## Response bounds

MCP limits concurrent requests and queue length. Search limits results; attachment text is paged; thread and message bodies have explicit size caps with truncation reported in the response. These controls bound memory and response size, not the amount of mail an authorized client can read over multiple calls.

## What's accepted

- Authorized clients can call every read tool, including on-demand attachment rendering, and `mark_read` or `create_attachment_download` where those are enabled. There is no per-tool or per-identity scope. Do not admit a client that should see less than the entire mailbox.
- With `Mcp:Access` disabled, the Compose origin trusts reachable network peers. Keep its host port unpublished and the tunnel as the only external ingress. Enable origin validation for an additional identity check.
- Where downloads are enabled, `/download` is reachable from the internet without a login and the grant is its only protection.
- Parser isolation limits direct access to stored mail and credentials, but a compromised parser can falsify results for documents it handles. Keep its mounts, egress, network denial, and response bounds intact.
- `Mcp:LogToolCalls` is off by default. When enabled, queries and result summaries can include addresses, subjects, and filenames. Ordinary logs can also contain paths and message identifiers; protect both rolling files and Docker logs. See [Logs](logs.md).
- There is no per-identity request-rate limit. MCP concurrency limits bound simultaneous work, while Access limits who can request it.

## What's out of scope

Mailvec does not provide multi-tenant mail separation, application-level encryption at rest, or a defense against a malicious or compromised client that is already authorized to read mail. Host administrators with root or Docker control can read the mounted files directly. Adding another identity or a mutating tool requires revisiting the authorization model.

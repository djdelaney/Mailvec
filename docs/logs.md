# Logs

The three .NET services (indexer, embedder, MCP server) write rolling daily log files to:

```
~/Library/Logs/Mailvec/mailvec-<service>-<YYYYMMDD>.log
```

Daily rolling, 10 MB cap per file, 14 most recent files kept. Implementation is Serilog's File sink wired through [Mailvec.Core/Logging/SerilogSetup.cs](../src/Mailvec.Core/Logging/SerilogSetup.cs); rotation happens in-process so there's nothing to cron.

When you run a service via `dotnet run` in a terminal, log lines also stream to stdout for live visibility. Under launchd (production), the plists set `MAILVEC_LAUNCHD=1` to suppress that — only the rolling file gets written. To override either default during development:

```sh
export MAILVEC_LOG_DIR=/some/other/path   # change the log directory
export MAILVEC_LAUNCHD=1                  # silence stdout, even outside launchd
```

## Log levels

Every service logs at Information, with three chatty categories held at Warning: `System.Net.Http.HttpClient` (four lines per outbound request, each naming the Ollama or hosted-provider URL), `Microsoft.AspNetCore` and `Polly`. Change any of it with the standard `Logging:LogLevel` keys, as environment variables or in a service's settings file:

```sh
Logging__LogLevel__Default=Debug                              # everything of Mailvec's, in more detail
Logging__LogLevel__System.Net.Http.HttpClient=Information     # show each outbound request and its URL again
```

`Default` sets the floor and any other key is a category prefix. Debug output can include endpoint addresses and full exception chains, so turn it on for a diagnosis and back off afterwards.

## Permissions, and why a failure here is silent

Log lines carry Maildir paths and attachment filenames, and — whenever
`Mcp:LogToolCalls` is on — raw search queries, sender addresses and subjects. So
`SerilogSetup` restricts the log **directory** to `0700` and each rolling file to
`0600` as it's opened (the hook fires on every roll, not just the first).

Both chmods are **best-effort and silently swallowed**: they run during logger
construction, when there is no logger to report a failure to. The 0700 directory
is the primary control, and the swallow exists because some bind mounts and
network filesystems don't honour POSIX modes at all.

The consequence worth knowing: if the process can't chmod the log directory, it
also probably can't *write* it, and you get no file logging with nothing
anywhere saying why.

## In containers

`MAILVEC_LOG_DIR=/logs` is baked into the image, and compose bind-mounts a
separate host directory per service (`./logs/<service>:/logs`) so the files
survive `docker compose up -d` recreating a container. Without the mount they
live in the container's writable layer and are destroyed by every recreate.

**Create those host directories yourself and chown them to the container
uid** (`sudo chown -R 10001:10001 logs`, as in the compose header). The services
run as uid 10001 with `cap_drop: [ALL]`, so a directory Docker created
root-owned, or one your host user created, is one they cannot write — and per
the section above, Serilog's failure there is silent. The entrypoint now checks
the mounted log directory at startup and refuses to start with the chown to
run, so a missed directory is a loud refusal rather than a logless service. If
they already exist wrong: `sudo chown -R 10001:10001 logs`.

Because the chmod lands on the host directory, expect `./logs/<service>` to
become `0700 10001:10001`; tailing from the host needs `sudo`.

Under Docker on a Mac (`compose.macos.yml`) there are no host directories: the
three log directories are subpaths of the `mailvec_logs` named volume, created
and chowned by the overlay's `volume-init` service, so the `mkdir` and `chown`
above do not apply. Read the files through the container:
`docker compose exec <service> ls /logs`, then
`docker compose exec <service> tail -n 100 /logs/<file>`.

Note the console sink is also live in containers (`MAILVEC_LAUNCHD` is
deliberately unset), so the same lines go to `docker logs`. That copy is
governed by the Docker daemon's logging driver, not by anything Serilog does —
compose therefore sets a `logging:` block on **every** service (`json-file`,
`max-size: 10m`, `max-file: 5`, via the `x-logging` anchor).

Without it the json-file default applies and that copy is unbounded: it grows
until it fills the host disk and retains indefinitely. Both matter because
those lines carry mailbox PII — Maildir paths, Message-IDs, parser exception
text derived from hostile mail, and with `Mcp:LogToolCalls` on, queries, sender
addresses, subjects and filenames — and because malformed mail is retried, so
one bad attachment can emit entries every cycle indefinitely.

Shorter retention than the Serilog files (10MB x 14) is deliberate: the Docker
copy duplicates an already-retained file, so it exists for `docker logs` during
an incident rather than as the record. Verify what a deployment actually
applies with `docker compose --profile tunnel config`, not by reading this
line.

## `mark_read` audit trail (optional component)

Where the [mark-read component](deploy-docker.md#optional-mark-read) is enabled, every call leaves three records. They join on the request file name.

- **mcp, always on:** one line per call, `mark_read read=… queued=… file=<request>.req results=<id>:<status>,…`. It carries internal ids and statuses only. Message-IDs and folders appear only in the `Mcp:LogToolCalls` call and result lines, like every other tool's arguments.
- **mbsync, in `docker compose logs mbsync`:** `mark-read: applied <request>.req: <count> <outcome> …` per applied file. A missed setup step shows as `mark-read: OFF: <reason>` at startup and `mark-read is OFF` each cycle. That container has no Serilog file, so `docker logs` is its record, bounded by the compose logging block.
- **`./mark-read/done/<request>.req`** (written by the sidecar; mcp can read it and not change it): each request line prefixed with its outcome (`ok`, `unchanged`, `not_found`, `forbidden_folder`, `rejected` or `expired`). Kept 30 days.

## Attachment download audit trail (optional component)

Where [attachment downloads](security.md#attachment-downloads) are enabled, mcp always logs `download grant=<id> issued message=<internal id> partIndex=… bytes=… requestedBy=<Access email>`, then `download grant=<id> sent …` or `incomplete …`. The two lines join on the grant ID, which fetches nothing without its token. The token and the file name are never logged.

## Claude Desktop MCPB bundle

The bundled MCP binary runs in **stdio** mode, and in stdio mode it does **not** write the rolling `~/Library/Logs/Mailvec/mailvec-mcp-*.log` file — the file sink is disabled (`SerilogSetup.Configure(..., stdioMode: true)`) so multiple Claude Desktop-spawned children don't race on it. All of its output goes to **stderr**, which Claude Desktop captures at:

```
~/Library/Logs/Claude/mcp-server-mailvec.log
```

That's the file to tail when triaging a Claude Desktop / extension-install issue — the rolling `mailvec-mcp-*.log` only reflects the separate launchd HTTP MCP service (used by Claude Code), not the stdio bundle.

## mbsync

mbsync (the only non-.NET service) writes to small launchd-captured files in `~/Library/Logs/Mailvec/mailvec-mbsync.{out,err}.log`. These don't rotate — mbsync emits at most a few lines per 10-minute sync (`StartInterval` 600 in the plist), so size isn't a concern.

In the Docker deployment mbsync logs to stderr only, so `docker compose logs mbsync` is the record: one line per failed sync, and, with the optional IMAP IDLE support enabled, goimapnotify's `Watching mailbox` / `scheduled syncing` lines and any `IDLE watcher exited … restarting in …` from its supervisor. Compose's `json-file` limits bound it (see `x-logging` in `compose.yml`).

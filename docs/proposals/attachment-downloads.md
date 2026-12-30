# Proposal: download an attachment's original bytes

**Status:** proposed 2026-12-30. Nothing is built. Decisions wanted are [at the end](#decisions).
**Release impact:** new optional tool, HTTP route and settings, so a **minor** bump.

## Problem

An agent can find an attachment, read its text and see rendered pages, but it
cannot get the file. A 10 MB PDF as base64 is about 13.5 million characters, so
the bytes cannot travel through a tool result. They have to go from Mailvec to
the agent's disk without passing through the model.

## Recommended design

Two steps, off by default:

1. **`create_attachment_download`** (MCP, authenticated like every tool) takes
   `id` or `messageId`, plus `partIndex`. It decodes that one part, keeps the
   bytes in memory, and returns a short-lived grant.
2. **`GET /download/{grantId}`**, with the token in a header, returns those
   bytes once. The agent fetches with `curl` and checks the SHA-256.

Response fields: `downloadUrl`, `token`, `expiresAt`, `fileName`, `saveAs`,
`contentType`, `sizeBytes`, `sha256`, `fetch`. `fetch` is a fixed shell recipe
with no values filled in. It passes the token on stdin, writes to a private
temporary file, and moves it into place only if the hash matches.

- **The GET serves only the in-memory copy.** It opens no file, queries no
  database and calls no parser. A flaw in the route can expose the few
  attachments with live grants, never the mailbox.
- **The token is not in the URL**, because URLs reach edge, tunnel and proxy
  logs. The grant ID in the URL is not secret.
- **`saveAs` is a server-made name** (ASCII letters, digits, `.`, `_`, `-`).
  The sender chooses `fileName`, and an agent may paste it into a shell command.

This follows Knapper's download grants. Differences:

| Knapper | Here | Why |
| --- | --- | --- |
| 401 / 409 / 410 by cause | One identical 404 for every refusal | Required: callers must not learn which case applied. The server log records it |
| Reads the file twice to catch a torn read | One read | mbsync delivers complete files by rename and does not edit them |
| Per-person limits and folder allowlist | Neither | One owner, and every admitted client can already read all mail |
| No send deadline | 120 s | A slow reader could otherwise hold a 25 MB buffer for hours |

### Alternatives rejected

- **Embedded resource or blob.** The bytes enter the client's message, and
  Claude.ai's bridge has treated every blob as an image
  ([notes](../contributing/attachments.md)).
- **MCP resource link.** The MCP client reads it, not the agent's shell, so it
  gives no file on disk.
- **Exposing Fastmail's IDs.** Mailvec syncs over IMAP and has no JMAP blob IDs.
  Getting them would put a Fastmail credential in the internet-facing process,
  which [read-state.md](read-state.md) already rejected. It also would not work
  for Gmail.
- **Mailvec uploads to a URL the agent supplies.** That is a ready-made
  exfiltration tool and lets a caller aim requests at the LAN.
- **`curl` with the MCP connection's own credentials.** The agent's shell does
  not have them.

## The six questions

### 1. Ingress auth, and the conflict with `CLAUDE.md`

`CLAUDE.md` says not to reintroduce an unauthenticated mail-bearing HTTP surface.
A plain `curl` has no Access session, so something must change at the edge. The
three options use the same route and grant code:

| | A. Bypass on `/download` | B. Service Auth on `/download` | C. Separate hostname with Bypass |
| --- | --- | --- | --- |
| Needed to fetch | Grant | Grant **and** a download-only service token | Grant |
| Conflicts with the rule | **Yes** | **No** | **Yes**, but off the mail hostname |
| Works from any shell | Yes | Only where the token is configured | Yes |
| Edge logs | None | Yes | None |

**I recommend B.** Cloudflare says Bypass requests are not logged, says not to use
Bypass as a persistent access mechanism, and suggests
[Service Auth](https://developers.cloudflare.com/cloudflare-one/access-controls/policies/)
instead. The extra setup is small because a cloud environment must be configured
to reach the hostname anyway. On its own, the service token fetches nothing.

With A or C, the grant is the only authentication. That is a deliberate exception
to the rule, and `CLAUDE.md` would need to say so. Knapper has run A in production
since 2026-11-08.

**For any public origin, `Mcp:Access` must be on or the server refuses to start.**
If the `/download` rule were ever too broad, that origin check is what would still
protect the mail tools. With B, the origin also checks the assertion's audience.
A and C need an explicit `Mcp:Download:AllowGrantOnly=true`.

### 2. Grant scope

One attachment, one use, five minutes. The ID and token are separate 256-bit
random values. Only the token's hash is stored, and it is compared in constant
time. A restart invalidates everything. A dropped transfer means asking again.

**Not bound to the caller's identity**, because it could not be enforced: the
`curl` arrives as nobody (A, C) or as the service token (B), never as the person
who called the tool. The log records who requested each grant when Access is on.

### 3. Prompt injection

This tool gives an injected agent a new way to move whole files out of the
mailbox. Mailvec cannot prevent that; it can make it deliberate and visible.

- Off by default, and absent from `tools/list` when off.
- Annotated `ReadOnly = false, OpenWorld = true`, so clients should not
  auto-approve it. Clients decide whether to honour that.
- The description says to use it only when the user asked for the file, never
  because mail content suggested it, and not to open or run the result.
- The server instructions name it whenever it is on.
- One log line per grant and per transfer: grant ID, internal message ID, part
  index, size and outcome. Never a token, filename or subject.

The injection eval has not covered this tool. I suggest adding a case and running
it before you enable the tool. That run is billed, so it needs your go-ahead.

### 4. Memory

The existing limiter covers only the MCP endpoint, **so the new route would not
be covered**. It gets its own bounds:

- At most 4 live grants and 50 MB held in total. Space is reserved before
  decoding, at the full per-file limit, then reduced to the real size.
- One decode at a time. I estimate each briefly needs about 100 MB for a 25 MB
  file (message, parser reply and decoded bytes). I will measure it.
- Bytes count until the send finishes or hits the 120 s deadline. Sends go out in
  small chunks, so the web server does not buffer a second copy.
- A bad token costs one hash and one lookup, and refusal logging is capped.

This matters because memory pressure in the `mcp` container evicts cached vectors
and slows search.

### 5. Reachability

The connector and the agent's shell use different network paths, so Mailvec tools
can work while `curl` is blocked. Tested in a cloud session on 2026-12-30: with
`--fail`, a blocked host gives **curl exit 22, the same as a server refusal**. The
recipe therefore prints curl's `http_connect` and `http_code`, and the tool
description explains them:

| Result | Meaning | What the agent does |
| --- | --- | --- |
| `http_connect` 403, `http_code` 000 | The sandbox blocked the hostname; the grant is unused | Tell the user to allow the host |
| Exit 6 or 7 | Never connected; the grant is unused | Same; do not loop |
| 302, 401 or 403 | Cloudflare or a Mailvec network or host check refused it | Tell the user; do not loop |
| 404 | Grant refused, or the feature is off | Ask for one new grant |
| Hash mismatch or dropped connection | Incomplete file, already deleted | Ask for one new grant |

### 6. stdio mode

**The tool is not registered**, and startup logs why if the feature is on. A stdio
process has no listener. With `docker exec`, it is also a separate process from
the HTTP server, so the server would not know its grants.

## Limits and errors

- The limit is 25 MB of decoded bytes, passed explicitly and enforced during the
  decode. Startup refuses more than 32 MB, because the parser's 48 MB message cap
  would fail first.
- Files resolve only through `MaildirAttachmentReader` and decode only through
  `IMailParser`. `partIndex` keeps its current meaning. Nothing is written to disk.
- Parser `Unavailable` means "retry". Too large, missing `.eml`, out-of-range part
  and a path outside the Maildir each get a fixed message that reveals no path.
- **Attached emails (`message/rfc822`) are refused in this version.** The decoder
  re-serializes them, so the result might not match the original.
- The SHA-256 proves the transfer was intact. It does not prove the file is safe
  or that the sender is genuine.

## Configuration

| Key | Default | Meaning |
| --- | --- | --- |
| `Mcp:Download:Enabled` | `false` | Turns on the tool and the route together |
| `Mcp:Download:PublicOrigin` | empty | Origin used in URLs, never taken from request headers |
| `Mcp:Download:MaxBytes` | 25 MB | Per-file limit |
| `Mcp:Download:AllowGrantOnly` | `false` | Accept options A or C |
| `Mcp:Access:DownloadAudience` | empty | Audience of the `/download` Access application (option B) |

Startup refuses incoherent settings: a missing origin, a public origin without
HTTPS or `Mcp:Access`, neither or both of the last two keys on a public origin, a
host missing from `Mcp:AllowedHosts`, or the tool in `Mcp:DisabledTools` while the
feature is on. Docker on a Mac may use `http://127.0.0.1:3333` without Access; the
mail tools are already open to local processes there.

`NetworkGuard` and `HostGuard` stay in front of the route. One handler owns
everything under `/download` and returns 404 for anything else, including
encoded-slash paths. When the feature is off, nothing is mapped there.

## What you would change by hand

For option B:

1. Turn on `Mcp:Access` if it is off, and confirm the connector still works.
2. Create a service token used only for downloads.
3. Add an Access application for path `/download` on the Mailvec hostname, with one
   **Service Auth** policy that includes only that token. Put its audience tag in
   `.env`.
4. Check that the root application does not admit the token ("Any Access Service
   Token" would), and leave it out of `MCP_ACCESS_ALLOWED_IDENTITIES`.
5. Allow the hostname in the cloud environment and give it the token.

**Step 5 needs a trial first.** Cloudflare can read a service token from
[one header holding JSON](https://developers.cloudflare.com/cloudflare-one/access-controls/service-credentials/service-tokens/),
which may let the environment's proxy add it without the agent seeing it. I have
not tested that. The fallback is two environment variables read by the recipe. The
agent could see those, but they are useless without a grant.

For option A, replace steps 2 to 5 with a **Bypass** application on `/download`, and
allow the hostname in the cloud environment.

Afterwards, probe from outside: `/download/x` returns Mailvec's 404 with the token
and an Access refusal without it, `/` still refuses the token, and `/downloadx` and
`/download/../` still reach the root application.

## Tests and docs

All the tests in the request, plus: concurrent claims yield one success; the
download audience is refused on `/`, `/health` and `/up`; every refusal is
byte-identical; hostile filenames; the memory budget under concurrent requests;
the send deadline; each refused configuration; and the shipped recipe run with
real `bash` and `curl`.

When enabled, `view_attachment`'s "can't be shown inline" message will point to the
new tool. `McpSurfaceTests`, both `CLAUDE.md` files, and the security, remote-access,
Docker and attachment docs change in the same PR.

## Decisions

1. **Edge policy:** A, B or C? I recommend B, falling back to A if you want this to
   work from any shell without setup.
2. **Require `Mcp:Access` for public downloads?** I recommend yes. If it is off
   today, you would have to turn it on first.
3. **Refuse attached emails in this version?** I recommend yes. Supporting them
   means changing the shared decoder.

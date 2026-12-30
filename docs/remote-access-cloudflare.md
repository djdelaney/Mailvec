# Remote MCP access through Cloudflare

Cloudflare Tunnel can expose the container MCP server without publishing a host port. Put a Cloudflare Access self-hosted application with Managed OAuth in front of the tunnel hostname. The [security model](security.md) describes the trust boundary; [Docker setup](getting-started-docker.md) covers the stack itself.

## Configure the tunnel and Access

1. Create a remotely managed tunnel whose origin is `http://mcp:3333`. Keep the MCP container's host port unpublished.
2. Protect the public hostname with a self-hosted Access application. Enable Managed OAuth and allow `https://claude.ai/api/mcp/auth_callback` as a redirect URI for Claude connectors. Limit the application policy to the identities that should read the archive.
3. Set `TUNNEL_TOKEN` and `MCP_PUBLIC_HOSTNAME` in `.env`, then start the sidecar with `docker compose --profile tunnel up -d`. The public hostname must be in `Mcp:AllowedHosts`; compose maps `MCP_PUBLIC_HOSTNAME` to that setting.
4. Add the HTTPS hostname as a custom MCP connector in the client. The MCP endpoint is `/`.

Claude's hosted connector reaches the public endpoint from Anthropic's infrastructure. Ensure your Access and network rules permit that traffic; check the client's current published requirements before adding IP restrictions.

The tunnel's ingress should forward `/` to `mcp:3333` and return 404 for `/health`. Use the exact path expression `^/health$`; tunnel path patterns are regular expressions. The origin also restricts `/health` to loopback by default. External monitors use `/up`.

## Scope a monitoring credential

Create a separate Access application for the exact `/up` path and authorize only a monitoring service token there. Do not grant that token access to the root application. In particular, a root policy using **Any Access Service Token** grants every service token access to the MCP tools. Check the actual policy rule in the Cloudflare dashboard; its name is not evidence of its scope.

From outside the host, test the monitoring token against both paths: `/up` must return status JSON; a `tools/list` request to `/` must be denied. The [monitoring guide](monitoring-uptime-kuma.md) includes a probe. `/health` must not return its detailed body. Access applications and ingress rules live outside this repository, so repeat these checks after changing them.

## Origin validation of the Access assertion (`Mcp:Access`)

`Mcp:Access` lets the MCP server validate `Cf-Access-Jwt-Assertion` itself. It is off by default and recommended when using a tunnel. Supply these values in `.env`:

| Key | Value |
| --- | --- |
| `MCP_ACCESS_ENABLED` | `true` |
| `MCP_ACCESS_TEAM_DOMAIN` | Full `https://<team>.cloudflareaccess.com` URL |
| `MCP_ACCESS_AUDIENCE` | AUD tag of the root Access application |
| `MCP_ACCESS_MONITORING_AUDIENCE` | AUD tag of the separate `/up` application, if used |
| `MCP_ACCESS_ALLOWED_IDENTITIES` | Comma-separated owner emails and permitted service-token client IDs; exclude the monitoring token |

Get AUD tags from each application's Additional settings in Zero Trust. Recreate the container with `docker compose up -d mcp`; `docker compose restart` retains the old environment. The server refuses an incomplete configuration. Keep `MCP_ACCESS_ALLOW_LOOPBACK=true` so the container healthcheck and `mailvec doctor` can use loopback `/health` without a token.

The identity allowlist matters even with separate audiences: if the root Access policy admits a monitoring token, Cloudflare can issue it a root-application assertion. An allowlist at the origin can still refuse that identity.

## Attachment downloads

Optional. Read [what this exposes](security.md#attachment-downloads) first. It lets an agent's `curl` through to `/download` without a login; the MCP server checks a single-use grant instead.

1. Turn on [`Mcp:Access`](#origin-validation-of-the-access-assertion-mcpaccess) if it is off, and confirm the connector still works. The server refuses to start with downloads on a public origin and `Mcp:Access` off.
2. In `.env`, set `MCP_DOWNLOAD_ENABLED=true` and `MCP_DOWNLOAD_PUBLIC_ORIGIN=https://<your hostname>`. Run `docker compose up -d mcp`.
3. In Zero Trust, add a self-hosted Access application for the same hostname with the path `download`, and one policy: action **Bypass**, include **Everyone**. Leave the root application as it is.
4. If the agent runs in a sandbox with a network allowlist, such as a Claude cloud environment, allow the hostname there. The connector takes a different network path, so its tools working does not show that `curl` will.
5. Reconnect the connector if the new tool does not appear.

Then check from outside, without credentials:

```sh
H=https://mailvec.example.com
# Mailvec's own refusal: 404, empty body, and "cache-control: no-store, no-transform".
curl -si $H/download/x

# Everything else must still be refused by Cloudflare. The status code cannot
# show that on its own, because Mailvec also answers 401. Look for Access's own
# markers, or a plain 403, which is how an application that admits only a service
# token (such as the one for /up) refuses.
for p in / /up /health /downloadx /download/../ /download/%2e%2e/up; do
  if curl -si --path-as-is "$H$p" | grep -qiE '^HTTP/[0-9.]+ 403|cloudflareaccess\.com|resource_metadata='
  then echo "ok    $p"; else echo "WRONG $p"; fi
done
```

`WRONG` means that path got past Access, so the Bypass is wider than `/download`: set `MCP_DOWNLOAD_ENABLED=false` and fix it. Finish by asking an agent with a shell to download an attachment. `docker compose logs mcp | grep "download grant="` should show the grant issued and then sent.

To turn it off, set `MCP_DOWNLOAD_ENABLED=false`, run `docker compose up -d mcp`, and delete the Bypass application.

## Verify

Use your own hostname in these commands. For the last probe, set `CF_ID` and `CF_SECRET` to the monitoring token's credentials in your shell.

```sh
# Detailed health is available only inside the MCP container.
docker compose exec mcp curl -fsS http://127.0.0.1:3333/health

# The public minimal endpoint answers after owner authentication.
curl -i https://mailvec.example.com/up

# The public detailed endpoint must not return its body.
curl -i https://mailvec.example.com/health

# Monitoring credential can read /up.
curl -i -H "CF-Access-Client-Id: $CF_ID" \
  -H "CF-Access-Client-Secret: $CF_SECRET" \
  https://mailvec.example.com/up

# The same credential must not list MCP tools.
curl -i -X POST -H "CF-Access-Client-Id: $CF_ID" \
  -H "CF-Access-Client-Secret: $CF_SECRET" \
  -H 'Content-Type: application/json' \
  -H 'Accept: application/json, text/event-stream' \
  -d '{"jsonrpc":"2.0","id":1,"method":"tools/list"}' \
  https://mailvec.example.com/
```

A tool list in the last response means the monitoring token can read the archive. Correct the root Access policy and the origin identity allowlist. If the first public request returns a login page, authenticate as an allowed identity before interpreting the result. For connector discovery or OAuth failures, check the redirect URI, Access policy, and the client's current OAuth requirements.

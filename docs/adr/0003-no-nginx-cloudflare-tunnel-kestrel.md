# ADR 0003: No Nginx: Cloudflare tunnel in front of Kestrel

- Status: accepted (supersedes the Nginx proposal in spec §2, §3 and §16)
- Date: 2026-12-17

## Context

The spec proposed Nginx for TLS, static files and proxying, with ports 80/443 open. On the real server only SSH (22)
is open, and the owner's other site is already served through a Cloudflare tunnel. Opening ports or running a second
TLS terminator would add attack surface and certificate management for no gain.

## Decision

- Sideload has its own `cloudflared` container (`deploy/compose.yml`) with its own tunnel token. The tunnel's public
  hostname points at `http://app:8080` on the private compose network (`app` is the network alias of the
  `sideload-app` service).
- Kestrel serves everything: API, website (`wwwroot`) and the publication files, including pre-compressed `.br`/`.gz`
  variants, ETag and conditional GET (`src/IPAHub.Host/Publication/PublicationEndpoints.cs`).
- TLS terminates at Cloudflare's edge. The app trusts `X-Forwarded-For`/`-Proto` only from the compose network
  (`ForwardedHeaders:KnownNetworks`, `src/IPAHub.Host/HostSetup.cs`), so rate limits key on the real client IP.

## Consequences

- No port is published on the server; no certificates to renew; no Nginx config to maintain.
- Cloudflare is in the request path: an outage there takes the public site down, and its cache rules must not cache
  admin or authenticated responses. Static exports may be cached; takedowns then need a cache purge (runbooks).
- Traffic between cloudflared and the app is plain HTTP inside one host's Docker network.
- The origin is reachable only through the tunnel, so origin load is bounded by what Cloudflare forwards.

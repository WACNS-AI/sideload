# ADR 0014: Outbound proxies for chosen upstream hosts, and GitHub tokens

- Status: accepted
- Date: 2026-12-29
- Amends: [ADR 0009](0009-safefetcher-own-httpclient.md)

## Context

Many sources can share one upstream host with a limit per client address. GitHub's API answers 60 unauthenticated
requests an hour per address; a dozen sources on `api.github.com` use that up, the rest get 403 and turn Degraded. The
owner asked for a proxy list like the one in their other project: import, check, prune, rotation and rests.

## Decision

- The list is a table (`OutboundProxies`), managed by the Owner on the Proxies page. The login is encrypted with Data
  Protection under its own purpose. Only a proxy that passed a check is added.
- `SafeFetcher` stays the only way out. For hosts in `Proxies:Hosts` it asks `OutboundExits` for the next connection
  (the server's own, or a proxy). Each proxy has its own `HttpClient`, because a pooled connection belongs to one proxy.
- A refusal (403, 429, 451) rests that connection for that host only; a proxy failure rests it for every host. Rests are
  in memory: losing them in a restart costs one extra request each.
- `exits_resting` and `proxy_error` are local failures, like `local_queue_timeout`: they do not count against a source.
- Refusals through a proxy are never permanent, because they may be about the proxy's address.
- Link probes stay direct: they are many, go to other hosts, and must describe what a visitor's own download would do.

- GitHub tokens are one more kind of connection in `OutboundExits`: preferred for `api.github.com`, bound to that host in
  code, sent over the server's own connection. A 401 rests the token; a 403 that is not a limit tries the next
  connection without blaming the token. Only tokens without scopes and without private access are accepted.

## Consequences

- With no stored proxy, behaviour is unchanged.
- The SSRF rule holds for the proxy's address (resolve, check, connect). For the destination it is weaker: Sideload
  checks its address, but the proxy resolves the name again and connects from its own network, not ours. Therefore only
  https destinations use a proxy, and the certificate check still ties the answer to the host.
- Background runs live in the one process ([ADR 0001](0001-one-process-modular-monolith.md)); a restart ends them.
- Whether several addresses may be used against a service's limit is the owner's call; the page and the guide say so.

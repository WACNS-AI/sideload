# ADR 0018: An API key scope for changing settings

- Status: accepted
- Date: 2026-12-31

## Context

Settings could be changed only by a signed-in owner. Keys were kept out by the general rule that no key does what only an
owner may do (a leaked key must not take over the site); no reason specific to settings was recorded. The owner lets tools
work with an API key and does not want to change each setting by hand. Connection strings, passwords and tokens are not
in the settings registry, so most settings hold nothing that would help a leaked key gain more access.

## Decision

- A scope **`admin.settings`** allows saving and resetting settings, plus read access like every admin scope. An owner ticks
  it when creating a key. No other scope includes it, so existing keys gain nothing. Among users, still only an Owner
  changes settings.
- A setting with **`OwnerOnly`** refuses a key with 403. These are the settings about sign-in and API keys (`Security:*`),
  any setting marked `Sensitive`, and the three shrink rules (`Ingestion:MinRetainedShare`, `Ingestion:ShrinkAutoAccept*`),
  because loosening them does what accepting a shrink does, which no key may do. A new setting of these kinds must be marked;
  a test checks the list.
- Restarting, users, keys, notification channels, proxies, GitHub tokens and the Telegram account stay owner-only.

## Consequences

- A leaked key with this scope can disturb the service (limits, polling, retention, publication texts), within the allowed
  range of each setting. Every change is in the audit log under the key's prefix and can be reset. Shorter retention deletes
  old history for good.
- A setting that applies after a restart waits until an owner restarts Sideload or a new version is deployed.

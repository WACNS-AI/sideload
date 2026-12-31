# ADR 0015: Icons read from app files

- Status: accepted
- Date: 2026-12-30
- Amends: [ADR 0004](0004-no-binary-hosting.md)

## Context

A GitHub releases document has no icon. Sideload used the repository owner's account picture instead, so about a third of
the public apps showed a person or an organization rather than the app. The icon is in the app file, and an IPA is a zip:
its directory, `Info.plist` and one image can be read without the rest.

## Decision

- When a GitHub releases source has no `iconUrl` setting, ingestion reads the icon from its newest app file
  (`IAppIconReader`). The owner's picture is never used. An `iconUrl` setting always wins.
- A GitHub account picture is ignored as an app's icon from every source, lists and settings included
  (`AccountPicture`): the app shows another source's icon or the placeholder.
- The file is read with range requests of 256 KB through `SafeFetcher`, 48 at most (typically three). A server without
  range support is refused before its body is read, so an app file is still never downloaded whole.
- The icon is the largest PNG that `Info.plist` names. Xcode stores these in a variant of PNG that browsers cannot show, so
  the image is converted and written anew: no other content of the untrusted file is served.
- Icons are stored under `{Storage:Root}/icons` by their SHA-256 and served from `/icons/{hash}.png`. `SourceIcons`
  remembers per source which file was read, so an unchanged file is not read again.
- A missing icon never fails a fetch. An unreachable file is tried at the next fetches, five times in all. A later version
  without a readable icon keeps the one before.

## Consequences

- Sideload now hosts one kind of file taken from apps: small images, about 20 KB each. App files are still not stored
  (since changed for approved Telegram channels by [ADR 0016](0016-telegram-channels.md)).
- Taking an app down does not delete its icon file. Its address is then no longer published; to remove the file too, delete
  it from `{Storage:Root}/icons`.
- Apps that keep their icon only in Apple's compiled asset catalog (`Assets.car`; mostly tvOS and visionOS builds) show the
  neutral placeholder until an `iconUrl` is set.

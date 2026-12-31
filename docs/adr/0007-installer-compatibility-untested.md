# ADR 0007: Installer compatibility is untested

- Status: accepted (to be revisited when a device test matrix exists)
- Date: 2026-12-17

## Context

Sideload publishes editions for AltStore, SideStore, LiveContainer, Feather, ESign, KSign and Scarlet
(`src/IPAHub.Application/Publication/DefaultEditionCatalog.cs`). The exporters follow public format documentation and
fixtures, but nobody has imported these files into the real apps on real devices yet. Spec §11 and §18 require a
real-device matrix before claiming compatibility.

## Decision

- No document, UI text or API field claims that an export works in a given installer, or that an app works on a
  device, until a recorded test (installer version, iOS version, date, result) says so.
- Exports are validated only against Sideload's own schema checks and golden fixtures; that is described as such.
- Unknown fields stay unknown; exporters never fill gaps with guessed values.

## Amendment (2026-12-31)

The owner reports that the install steps were tested, and asked for the "not tested" note on the install page to be
removed. The same note was removed from the other public pages, so that they agree. No installer or iOS versions were
recorded with that report, so `docs/compatibility.md` is unchanged and the site still makes no "compatible" claim for a
specific installer.

## Consequences

- The status page and docs must not show a "compatible" badge.
- A compatibility matrix (docs) and its evidence are a prerequisite for changing this ADR.

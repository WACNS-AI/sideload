# Candidate sources

Researched on 2026-12-18 by automated research agents and checked by a separate rights reviewer. **Nothing here is added to Sideload automatically.** Each source still needs a person to review it, add it in the admin panel (**Sources → Add**), and set **Rights: Permitted** before any listing is published.

Every candidate below is the publisher's own official source and lists only the publisher's own apps. Re-check the evidence before approving: ownership, licences and URLs change.

| # | Source | URL to add | Suggested trust | Licence |
|---|---|---|---|---|
| 1 | AltStore (official AltStore Classic source) | `https://cdn.altstore.io/file/altstore/apps.json` | PublisherVerified | AltStore AGPL-3.0; Delta AGPL-3.0; Clip Unlicense (public domain) |
| 2 | UTM Repository | `https://alt.getutm.app` | PublisherVerified | Apache-2.0 (UTM) |
| 3 | SideStore Official | `https://apps.sidestore.io` | PublisherVerified | SideStore AGPL-3.0 (an AltStore fork); the apps.json host repo is Unlicense |
| 4 | LiveContainer | `https://github.com/LiveContainer/LiveContainer/releases/download/1.0/apps.json` | PublisherVerified | AGPL-3.0 |
| 5 | StikDebug Source | `https://stikdebug.xyz/index.json` | PublisherVerified | AGPL-3.0 |
| 6 | OatmealDome's AltStore Source (DolphiniOS) | `https://altstore.oatmealdome.me` | PublisherVerified | GPL-2.0-or-later (Dolphin / DolphiniOS) |
| 7 | Provenance Emulator | `https://provenance-emu.com/apps.json` | PublisherVerified | Provenance's own BSD-style terms (LICENSE.md: redistribution permitted, but name/logo not for commercial redistribution); bundled cores are GPL/LGPL/MIT/BSD |
| 8 | iSH | `https://ish.app/altstore.json` | PublisherVerified | GPL-3.0 (plus additional terms in LICENSE.IOS; later contributions also GPL-2.0) |
| 9 | iTorrent Source | `https://xitrix.github.io/iTorrent/AltStore.json` | PublisherVerified | MIT |
| 10 | qBitControl (Michael-128) | `https://raw.githubusercontent.com/Michael-128/qBitControl-releases/main/source-classic.json` | PublisherVerified | GPL-3.0 |
| 11 | crystall1ne.dev (PojavLauncher iOS / Amethyst) | `https://alt.crystall1ne.dev` | CommunityReviewed | GPL-3.0 (PojavLauncher_iOS); Amethyst-iOS is a fork of it, license file not inspected |
| 12 | Libretro (RetroArch) | `https://buildbot.libretro.com/stable/altstore.json` | CommunityReviewed | GPL-3.0 (libretro/RetroArch); individual cores have their own licenses |
| 13 | Feather Repository | `https://raw.githubusercontent.com/claration/Feather/refs/heads/main/app-repo.json` | PublisherVerified | GPL-3.0 |

## Evidence per source

### 1. AltStore (official AltStore Classic source)

- **Source URL:** `https://cdn.altstore.io/file/altstore/apps.json`
- **Format:** AltStore source JSON (name/identifier/apps[].versions[]/news)
- **Publisher:** Riley Testut / AltStore (altstore.io), identifier com.rileytestut.AltStore
- **Apps:** AltStore, AltStore (beta), Delta, Delta (beta), Clip, Clip (beta)
- **Licence:** AltStore AGPL-3.0; Delta AGPL-3.0; Clip Unlicense (public domain)
- **Evidence:** The source is hosted on AltStore's own CDN (altstore.io), with website=https://altstore.io and developerName 'Riley Testut' on every entry. The rileytestut/AltStore README says it is distributed 'under the AGPLv3 license'. The rileytestut/Clip README says 'Clip is only available to download through AltStore' and releases the code into the public domain. The AltStore README itself does not give the JSON URL. (https://github.com/rileytestut/AltStore)
- **Reviewer's check:** Fetched the JSON (123,515 bytes). It holds only Riley Testut's own apps: AltStore, Delta and Clip, plus their Beta variants. All downloads are on altstore.io's own CDN, Backblaze (Clip) or Patreon. Licences confirmed from the repo READMEs: AltStore AGPLv3, Delta AGPLv3, Clip released into the public domain (Unlicense). No modified commercial or decrypted App Store IPAs. Ownership rests on the altstore.io host, which apps.altstore.io (the AltStore default source) 301-redirects to. This URL is canonical; [12] is an alias of it. Scope: list only the non-beta entries com.rileytestut.AltStore, com.rileytestut.Delta and com.rileytestut.Clip. The .Beta entries carry www.patreon.com downloadURLs that need a login, so keep them out of the public listing.
- **Risks and notes:** The first-party docs page I fetched (faq.altstore.io root) does not spell out this URL; ownership is inferred from the altstore.io CDN host and the developer fields. The file is large (~120 KB). The separate PAL marketplace feed (https://marketplace.altstore.io, 10 entries) is EU-notarized distribution and should be handled separately.
- **Suggested settings:** Rights Permitted, Trust PublisherVerified

### 2. UTM Repository

- **Source URL:** `https://alt.getutm.app`
- **Format:** AltStore source JSON
- **Publisher:** UTM project (utmapp), identifier com.utmapp.repos.UTM
- **Apps:** UTM, UTM SE
- **Licence:** Apache-2.0 (UTM)
- **Evidence:** UTM's own docs (docs.getutm.app/installation/ios) say AltStore 'is the recommended way to sideload UTM' and tell users to add the source at https://alt.getutm.app; it is also listed on AltStore's Trusted Sources page. (https://docs.getutm.app/installation/ios/)
- **Reviewer's check:** UTM's own docs (docs.getutm.app/installation/ios) call AltStore 'the recommended way to sideload UTM' and give https://alt.getutm.app. It is also on AltStore's Trusted Sources page. The fetched JSON has only UTM (com.utmapp.UTM) and UTM SE (com.utmapp.UTM-SE), developer osy, and every download is on github.com/utmapp/UTM. utmapp/UTM LICENSE is Apache-2.0. This is the canonical UTM listing; [15] duplicates it.
- **Risks and notes:** Low. A separate PAL feed exists at https://pal.getutm.app/config.json (1 entry, UTM SE, no identifier field).
- **Suggested settings:** Rights Permitted, Trust PublisherVerified

### 3. SideStore Official

- **Source URL:** `https://apps.sidestore.io`
- **Format:** AltStore/SideStore source JSON
- **Publisher:** SideStore Team, identifier com.SideStore.SideStore
- **Apps:** SideStore
- **Licence:** SideStore AGPL-3.0 (an AltStore fork); the apps.json host repo is Unlicense
- **Evidence:** The SideStore/apps.json GitHub repo README calls itself the 'SideStore Official Source', 'Host of SideStore and other SideTeam Apps', and links https://apps.sidestore.io. (https://github.com/SideStore/apps.json)
- **Reviewer's check:** The SideStore/apps.json README is titled 'SideStore Official Source', calls itself 'Host of SideStore and other SideTeam Apps' and links https://apps.sidestore.io. The fetched JSON has a single app, SideStore (com.SideStore.SideStore, SideStore Team), with all downloads on github.com/SideStore/SideStore. SideStore LICENSE is AGPL-3.0. Do not follow the separate community-apps.sidestore.io feed, which repackages third-party builds.
- **Risks and notes:** Low. Do NOT take the sibling community-apps.sidestore.io/sidecommunity.json ('SideStore Team Picks', 23 entries): it repackages third-party builds including Flappy Bird and unc0ver, and ownership of each build is not the publisher's.
- **Suggested settings:** Rights Permitted, Trust PublisherVerified

### 4. LiveContainer

- **Source URL:** `https://github.com/LiveContainer/LiveContainer/releases/download/1.0/apps.json`
- **Format:** AltStore source JSON served as a GitHub release asset (302 redirect to release-assets.githubusercontent.com)
- **Publisher:** LiveContainer project, identifier com.livecontainer.source
- **Apps:** LiveContainer
- **Licence:** AGPL-3.0
- **Evidence:** The LiveContainer README has an 'Add AltSource' button pointing to this apps.json (stable) and to releases/download/nightly/apps_nightly.json (nightly). It requires 'AltStore 2.0+ / SideStore 0.6.0+'. The license is AGPL-3.0 per the repo LICENSE. (https://github.com/LiveContainer/LiveContainer)
- **Reviewer's check:** The LiveContainer README's 'Add AltSource' link points to releases/download/1.0/apps.json in its own repo, and its License section says AGPL-3.0. The fetched JSON has only LiveContainer (com.kdt.livecontainer, LiveContainer Team), with downloads on github.com/LiveContainer/LiveContainer. Store the github.com release URL, not the short-lived signed release-assets redirect target.
- **Risks and notes:** The URL redirects to a short-lived signed asset URL, so the fetcher must follow redirects and store the canonical URL, not the signed one. A nightly channel also exists.
- **Suggested settings:** Rights Permitted, Trust PublisherVerified

### 5. StikDebug Source

- **Source URL:** `https://stikdebug.xyz/index.json`
- **Format:** AltStore source JSON
- **Publisher:** StikDebug project (github.com/StikDebug), identifier com.stik.stikdebug
- **Apps:** StikDebug
- **Licence:** AGPL-3.0
- **Evidence:** The StikDebug/StikDebug README's 'Add AltSource' button links altdirect.app/?url=https://stikdebug.xyz/index.json&app=com.stik.stikdebug, and the README states 'StikDebug is licensed under AGPL-3.0'. (https://github.com/StikDebug/StikDebug)
- **Reviewer's check:** The StikDebug README's Add AltSource button uses https://stikdebug.xyz/index.json&app=com.stik.stikdebug and says 'StikDebug is licensed under AGPL-3.0'. The fetched JSON has only StikDebug (com.stik.stikdebug), with downloads on github.com/StikDebug/StikDebug. Use index.json; the old apps.json path is dead.
- **Risks and notes:** The older URL stikdebug.xyz/apps.json, still cited by AltStore's FAQ and the awesome-altstore list, now returns 404. Use index.json, the URL the README gives.
- **Suggested settings:** Rights Permitted, Trust PublisherVerified

### 6. OatmealDome's AltStore Source (DolphiniOS)

- **Source URL:** `https://altstore.oatmealdome.me`
- **Format:** AltStore source JSON
- **Publisher:** OatmealDome (DolphiniOS developer), identifier me.oatmealdome.altstore
- **Apps:** DolphiniOS, DolphiniOS (Public Beta)
- **Licence:** GPL-2.0-or-later (Dolphin / DolphiniOS)
- **Evidence:** The official DolphiniOS download page (dolphinios.oatmealdome.me/download) tells users to add "OatmealDome's AltStore Source" from Browse > Sources, which matches this JSON's name. It is also on AltStore's Trusted Sources page, and the host is on the developer's own domain. (https://dolphinios.oatmealdome.me/download/)
- **Reviewer's check:** The official DolphiniOS download page tells users to add "OatmealDome's AltStore Source" in AltStore Classic, matching the JSON name. AltStore's Trusted Sources page lists that name at https://altstore.oatmealdome.me, on the developer's own domain. The fetched JSON has only DolphiniOS and DolphiniOS (Public Beta), developer OatmealDome, with downloads on github.com/OatmealDome/dolphin-ios and OatmealDome/dolphin. The dolphin-ios COPYING says GPLv2+. It is an emulator only; no ROMs are in the feed. The dev page says AltStore PAL is not compatible, so do not offer it to PAL.
- **Risks and notes:** The developer's site does not print the raw URL; the link rests on the same domain plus the AltStore trusted-source listing. The site says AltStore PAL is NOT compatible. Emulator: list only the emulator, no ROMs.
- **Suggested settings:** Rights Permitted, Trust PublisherVerified

### 7. Provenance Emulator

- **Source URL:** `https://provenance-emu.com/apps.json`
- **Format:** AltStore source JSON (has sourceURL field)
- **Publisher:** Provenance-EMU team, identifier com.provenance-emu.provenance.altstore
- **Apps:** Provenance, Provenance Alpha, iFly (Dreamcast), iCube (GameCube/Wii, Dolphin-based)
- **Licence:** Provenance's own BSD-style terms (LICENSE.md: redistribution permitted, but name/logo not for commercial redistribution); bundled cores are GPL/LGPL/MIT/BSD
- **Evidence:** The official install page provenance-emu.com/install lists source URL https://provenance-emu.com/apps.json for both AltStore and SideStore. It is also on AltStore's Trusted Sources page. (https://provenance-emu.com/install/)
- **Reviewer's check:** provenance-emu.com/install gives https://provenance-emu.com/apps.json for both AltStore and SideStore, and AltStore's trusted list includes it. The fetched JSON has Provenance, Provenance Alpha, iFly and iCube, all from the Provenance team / Joseph Mattiello, with downloads on github.com/Provenance-Emu/Provenance, Provenance-Emu/iCube and JoeMatt/iFly-releases. No third-party or commercial apps. Licence: Provenance LICENSE.md is a BSD-style custom licence that permits redistribution but bars use of the name/branding in commercial redistribution. iCube is a public GPLv2+ Dolphin fork with source. Restriction: hold back iFly (com.provenance.ifly, 160 versions) until its source is confirmed. The JoeMatt/iFly-releases README says the app source is private and has no LICENSE. Meanwhile ifly-emu.com claims 'open source' and 'built on Provenance and Flycast' (GPL), so its status is contradictory. List Provenance, Provenance Alpha and iCube as Permitted, and iFly as Restricted.
- **Risks and notes:** iFly and iCube are standalone Flycast/Dolphin-derived builds (bundle id com.joemattiello.iCube). Confirm their source is published (GPL), or list only Provenance and Provenance Alpha. The license is custom, not OSI-standard, and restricts trademark use.
- **Suggested settings:** Rights Permitted, Trust PublisherVerified

### 8. iSH

- **Source URL:** `https://ish.app/altstore.json`
- **Format:** AltStore source JSON
- **Publisher:** iSH project (ish-app), identifier app.ish.iSH
- **Apps:** iSH
- **Licence:** GPL-3.0 (plus additional terms in LICENSE.IOS; later contributions also GPL-2.0)
- **Evidence:** The official site ish.app has 'Get iSH on AltStore' linking to /altstore, whose page contains altstore://source?url=https://ish.app/altstore.json. The ish-app/ish LICENSE.md says 'iSH is licensed under the GPLv3'. (https://ish.app/altstore)
- **Reviewer's check:** The official page ish.app/altstore contains altstore://source?url=https://ish.app/altstore.json. The fetched JSON has only iSH (app.ish.iSH, 'Theodore Dubois and contributors'), downloading from github.com/ish-app/ish. ish-app/ish LICENSE.md says GPLv3, with later contributions also GPLv2, plus LICENSE.IOS. LICENSE.IOS only adds a permission: the authors will not pursue conflicts between the GPL and App Store terms. It adds no restriction on redistribution.
- **Risks and notes:** Low. Check the additional LICENSE.IOS terms before listing.
- **Suggested settings:** Rights Permitted, Trust PublisherVerified

### 9. iTorrent Source

- **Source URL:** `https://xitrix.github.io/iTorrent/AltStore.json`
- **Format:** AltStore source JSON
- **Publisher:** XITRIX (Daniil Vinogradov), identifier com.xitrix.itorrent
- **Apps:** iTorrent
- **Licence:** MIT
- **Evidence:** The XITRIX/iTorrent README says 'The only officially supported methods to sideload iTorrent are AltStore and SideStore'. Its AltStore/SideStore buttons point to xitrix.github.io/iTorrent/AltStore.json, and an EU button points to AltStoreEU.json. The README includes the MIT license text. (https://github.com/XITRIX/iTorrent)
- **Reviewer's check:** The XITRIX/iTorrent README links altstore-classic:// and sidestore:// to https://xitrix.github.io/iTorrent/AltStore.json. It says 'The only officially supported methods to sideload iTorrent are AltStore and SideStore'. LICENSE.txt is MIT (Vinogradov Daniil). The fetched JSON has only iTorrent (com.xitrix.iTorrent2, XITRIX), with downloads on github.com/XITRIX/iTorrent. A BitTorrent client is a lawful general-purpose app and the feed bundles no content. Use AltStoreEU.json only for PAL.
- **Risks and notes:** It is a BitTorrent client, so it may need content-policy review even though the app itself is lawful and open source. The PAL variant AltStoreEU.json also exists (1 entry).
- **Suggested settings:** Rights Permitted, Trust PublisherVerified

### 10. qBitControl (Michael-128)

- **Source URL:** `https://raw.githubusercontent.com/Michael-128/qBitControl-releases/main/source-classic.json`
- **Format:** AltStore source JSON (Classic); PAL variant at .../source.json
- **Publisher:** Michael-128 (qBitControl author)
- **Apps:** qBitControl (remote control for qBittorrent WebUI)
- **Licence:** GPL-3.0
- **Evidence:** The Michael-128/qBitControl README lists its own AltStore Classic source (qBitControl-releases/main/source-classic.json) and AltStore PAL source (source.json), and the repo is GPL-3.0. (https://github.com/Michael-128/qBitControl)
- **Reviewer's check:** The Michael-128/qBitControl README lists the AltStore source as raw.githubusercontent.com/Michael-128/qBitControl-releases/main/source-classic.json, and the PAL one as source.json. Its LICENSE is GPL-3.0. The fetched JSON has only qBitControl (MikeMichael225.qBitControl, Michael-128), with downloads on michael-128.github.io/qBitControl-releases, the author's own Pages site. The source has no identifier field, so derive a stable key from the URL.
- **Risks and notes:** The source JSON has no identifier field, so the aggregator must derive a stable key. It is a small single-developer project.
- **Suggested settings:** Rights Permitted, Trust PublisherVerified

### 11. crystall1ne.dev (PojavLauncher iOS / Amethyst)

- **Source URL:** `https://alt.crystall1ne.dev`
- **Format:** AltStore source JSON (apps, news, featuredApps)
- **Publisher:** crystall1ne (PojavLauncher iOS maintainer), identifier dev.crystall1ne.alt
- **Apps:** PojavLauncher iOS, Angel Aura Amethyst
- **Licence:** GPL-3.0 (PojavLauncher_iOS); Amethyst-iOS is a fork of it, license file not inspected
- **Evidence:** AltStore's Trusted Sources page lists 'PojavLauncher' at https://alt.crystall1ne.dev. The PojavLauncherTeam/PojavLauncher_iOS README says to 'Add PojavLauncher Repository from the Trusted Sources menu' and states GPL-3.0. (https://faq.altstore.io/altstore-classic/trusted-sources)
- **Reviewer's check:** Ownership is now reasonably established, but not first-party-announced. AltStore's Trusted Sources lists 'PojavLauncher' at https://alt.crystall1ne.dev. The PojavLauncher_iOS README says to add the PojavLauncher Repository from Trusted Sources and credits @crystall1nedev as lead iOS port developer. The github.com/crystall1nedev profile's website is https://crystall1ne.dev, and it lists the PojavLauncherTeam and AngelAuraMC orgs. Licences: PojavLauncher_iOS and Amethyst-iOS LICENSE files are both GPL-3.0. The fetched JSON has only PojavLauncher iOS (downloads from github.com/PojavLauncherTeam) and Angel Aura Amethyst (9 builds hosted on alt.crystall1ne.dev, built by the Amethyst project manager). Caveats: the Amethyst README still says AltStore builds are 'available soon', so Amethyst entries are maintainer-hosted but unannounced. The app needs a user-owned Minecraft account and bundles no game files. Trust is CommunityReviewed rather than PublisherVerified.
- **Risks and notes:** Weakest ownership evidence in this list: neither project README prints the crystall1ne.dev URL, and the AltStore FAQ hyperlink for this entry points elsewhere, so the link rests on AltStore's trusted listing. Amethyst-iOS's README says its AltStore builds are 'available soon'. It is a Minecraft Java launcher: the app is GPL, but a Mojang account and game files are needed. Verify with the maintainer before listing. Not included: Flycast (flyinghead.github.io/flycast-builds/altstore.json, on AltStore's trusted list) now returns 404.
- **Suggested settings:** Rights Permitted, Trust CommunityReviewed

### 12. Libretro (RetroArch)

- **Source URL:** `https://buildbot.libretro.com/stable/altstore.json`
- **Format:** AltStore source JSON; name 'Libretro', identifier com.libretro.sources
- **Publisher:** Libretro (RetroArch)
- **Apps:** RetroArch (com.libretro.RetroArchiOS11) 1.22.2, 2025-11-20
- **Licence:** GPL-3.0 (libretro/RetroArch); individual cores have their own licenses
- **Evidence:** The file is on libretro's own official buildbot domain, next to the official iOS IPAs that retroarch.com/?page=platforms links for iOS. I found no page that explicitly announces this altstore.json, and libretro's iOS guide says 'RetroArch or Libretro is not affiliated with AltStore'. (https://www.retroarch.com/?page=platforms)
- **Reviewer's check:** Ownership is strong even though no page announces the feed. The JSON and its only IPA are on buildbot.libretro.com, libretro's own build server, which retroarch.com/?page=platforms links for its official iOS IPAs. No third party can place files there. The fetched JSON has a single app, RetroArch (com.libretro.RetroArchiOS11, developer Libretro). Its one download is buildbot.libretro.com/stable/1.22.2/apple/ios-arm64/RetroArch.ipa, libretro's own GPL-3.0 build. Neither retroarch.com nor docs.libretro.com/guides/install-ios mentions this altstore.json, so trust is CommunityReviewed. Some bundled cores carry non-commercial licences. Sideload is a free listing, but do not use it commercially.
- **Risks and notes:** Ownership rests on the domain alone, with no published statement that this is their AltStore source. Consider asking libretro, or mark it 'publisher-hosted, unannounced'. Some libretro cores have non-commercial licenses, but the IPA is libretro's own build.
- **Suggested settings:** Rights Permitted, Trust CommunityReviewed

### 13. Feather Repository

- **Source URL:** `https://raw.githubusercontent.com/claration/Feather/refs/heads/main/app-repo.json`
- **Format:** AltStore source JSON
- **Publisher:** claration (the Feather author; the repo moved from khcrysalis/Feather)
- **Apps:** Feather (thewonderofyou.Feather) 2.10.1, from github.com/claration/feather/releases
- **Licence:** GPL-3.0
- **Evidence:** The official README at github.com/claration/Feather has an 'Add AltSource' link to raw.githubusercontent.com/claration/Feather/refs/heads/main/app-repo.json. Its License section says the project is licensed under GPL-3.0. No statement explicitly permitting aggregators was found. (https://github.com/claration/Feather)
- **Reviewer's check:** The README at github.com/claration/Feather has an Add AltSource link to exactly this URL and says 'This project is licensed under the GPL-3.0 license'. The README credits Samara (the claration account) as the maker; github.com/khcrysalis/Feather now serves this repo. The fetched JSON has only Feather (thewonderofyou.Feather, Samara), downloading from github.com/claration/feather. This is the canonical Feather URL. Feather is a general-purpose signer/installer and bundles no third-party apps.
- **Risks and notes:** Feather is an on-device signer and installer that users point at arbitrary third-party repos. The app itself is OSS, but moderation should note what it is for. The old khcrysalis URL still redirects; store the claration URL. The source identifier is still 'kh.crysalis.feather-repo'.
- **Suggested settings:** Rights Permitted, Trust PublisherVerified

## Not recommended

- **Feather Repository** (`https://raw.githubusercontent.com/khcrysalis/Feather/main/app-repo.json`): Not a rights problem: this is an outdated alias of [14]. github.com/khcrysalis/Feather now serves the claration/Feather repo. The README's AltSource link points to raw.githubusercontent.com/claration/Feather/refs/heads/main/app-repo.json, not this khcrysalis URL. The fetched JSON is identical to [14], with downloads on github.com/claration/feather. Listing both would duplicate Feather, so use [14] as the canonical URL.
- **AltStore default source (Delta, Clip, AltStore)** (`https://apps.altstore.io`): Not a rights problem: an alias of [0]. https://apps.altstore.io 301-redirects to https://cdn.altstore.io/file/altstore/apps.json, and the fetched content is byte-identical (123,515 bytes, same apps). Same rule as [5]/[14]: keep the non-redirecting URL, [0], to avoid duplicate listings. Delta README and licence evidence (AGPLv3) is confirmed and supports [0].
- **UTM via GitHub Releases (GitHubReleases adapter)** (`https://api.github.com/repos/utmapp/UTM/releases`): Not a rights problem: utmapp/UTM is Apache-2.0 and these are the publisher's own releases. It duplicates [1]: the alt.getutm.app downloadURLs already point at github.com/utmapp/UTM releases for com.utmapp.UTM and com.utmapp.UTM-SE. Same duplicate rule as [0]/[12] and [5]/[14]: keep the publisher's curated source [1]. This adapter would also need a mandatory assetPattern (7 .ipa assets per release), would expose prereleases as beta, and hits the 60 requests/hour unauthenticated GitHub API limit. Use it at most as a fallback, deduplicated by bundle ID.

Also excluded during research: community or "team picks" feeds that repackage other people's builds (for example SideStore's community feed), and any source distributing modified App Store apps or decrypted IPAs.

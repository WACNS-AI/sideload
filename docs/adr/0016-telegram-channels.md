# ADR 0016: Telegram channels as sources, with stored files

- Status: accepted
- Date: 2026-12-31
- Amends: [ADR 0004](0004-no-binary-hosting.md)

## Context

Some developers publish their apps only as files in a public Telegram channel. Such a file has no web address: only a
signed-in Telegram client can read it. To list it, Sideload has to hand it out itself. Two places suit: a private Telegram
channel, which costs nothing but sends every download through the server, and Cloudflare R2, which charges for space but not
for downloads. The owner wants both, for all channels or for single ones. Spec §9 allows this as a "selective mirror":
explicit permission and administrator approval.

## Decision

- **Source format `Telegram`**, address `https://t.me/{name}`. Channels only, no groups. Sideload reads a public channel
  without joining it, and writes only to the private storage channel it creates.
- **A private channel** has the address `https://t.me/c/{id}`, Telegram's own form. It can be read only while the account is a
  member, so an owner picks it from the channels the account has joined. An owner can also paste an invitation link; Sideload
  looks at what it is for, then joins. One at a time and never by itself, because Telegram limits accounts that join many.
  The link is not stored, logged or audited. When the account is no longer a member, updates stop and what is stored stays
  listed. The public site shows the channel's name and files, but not its description or invitation links in its posts.
- **One sync job** (`telegram-sync`, every minute while there is something to do) reads channels through Telegram's client
  API with WTelegramClient and an account the owner signs in on the Telegram page. The Bot API is no option: a bot reads
  only channels it was added to and downloads at most 20 MB.
- The sync keeps `TelegramChannels` and `TelegramFiles`. The ordinary fetch of the source builds its document from these
  tables (`TelegramDocuments`), so ingestion, review, takedowns and publication work as for any other source.
- An app file is an uploaded `.ipa` or a direct https link to one. Bundle ID, name, version, minimum iOS and icon come from
  the file itself, read with a few range requests. Nothing is taken from the file name or the post, except the post's text
  as the version's notes. Whether an app is modified is never inferred; the source's `modification` setting states it.
- **A linked file is not copied**; its own address is listed.
- **An uploaded file is copied only while its source meets the rights rule** (`PublicationPolicy.SourceMeetsRightsRule`).
  A channel waiting for approval is read, so that its files can be judged, but nothing of it is stored except icons. A
  quarantined, blocked, disabled or retired one is not read at all.
- Files are left alone when the channel or the post protects its content. Protection added later stops new copies only.
- **Where copies are kept** is the setting `Telegram:Storage`, which a channel can override:
  - `Telegram` (default): Telegram copies the file inside Telegram into the account's private channel "Sideload storage", so
    nothing passes through the server. A download is streamed from there.
  - `Cloudflare`: an R2 bucket. Without a bucket, files are kept in Telegram.
  - `Both`: a copy in each. Before a visitor is sent to Cloudflare, Sideload asks whether the copy is there and remembers the
    answer (5 minutes, or 1 minute when it is not); otherwise it streams the one in Telegram.
- **One public address per file, wherever it is kept**: `/files/{128 random bits}/{name}.ipa`. It streams, or redirects to
  Cloudflare. Rights rule and takedowns are checked on every request, and the answer is never cached.
- After a change of place the old copy is deleted only once the new one exists. The storage channel can feed Cloudflare. The
  other way needs the original post: without it, the copy in Cloudflare is the last one and stays.
- **A copy is deleted** at the next run when the listing, app, variant or source is taken down, the source stops meeting the
  rights rule, enough newer versions replaced it, or the publisher replaced the file in the post. Its link is retired first.
  An *exclusion* hides a listing but keeps the copy. **A deleted post does not remove the app.**
- Limits (settings group Telegram): 15 minutes between looks, the 3 highest versions per app, 2 GB per file, 8 streamed downloads at once
  (one visitor at most half of them), 100 GB in Cloudflare.
- **Speed** (`Telegram:Pace`) of reading and copying. `Smart` pauses 3 seconds between two steps, takes a quarter off after 20
  steps without trouble, down to a set minimum (1 second), and doubles the pause up to 2 minutes when Telegram asks the account
  to wait. It then stays a quarter above the pause that led to the wait for 7 days. `Fixed` and `Rapid` are the owner's
  choice. Telegram does not publish its limits, so the numbers are a guess; its waits are kept at every speed.
- **Limits of the account**, at every speed: 5,000 reading steps and 300 copies a day, and a rest of 6 hours after 3 waits
  within 30 minutes, which opens an incident. Streamed downloads go on. All these numbers are settings. What was learned and
  used is kept in `TelegramPace`, one row, so a restart does not start over.
- Known posts are looked up again in parts of 2,000 per look, and only once the whole channel has been read: doing all of a
  big channel at once held up everything else. Of a channel waiting for approval only the newest 200 files are read and
  looked up again, a setting: that is what an owner judges it by.
- A look at a channel keeps its place after every page of older posts, so a wait does not make it start over.
- A channel's approval is tied to Telegram's channel ID. If its name passes to another channel, the source fails.
- The Telegram session, the storage channel and the R2 keys are stored in `IntegrationSecrets`, encrypted with Data Protection,
  write-only. The R2 address is built from the account ID, so the keys go nowhere else. These two connections are the
  exception to "outbound HTTP only through `SafeFetcher`": their hosts are fixed and never come from a source.

## Consequences

- Sideload now redistributes files, so an approval of a Telegram channel is also a decision to host. The evidence belongs in
  the source's rights evidence.
- Streaming uses the server's traffic and passes the Cloudflare tunnel. Cloudflare may limit a site that serves mostly large
  files through its network without a paid product for that, such as R2. Busy channels belong in Cloudflare R2.
- At $0.0185 per GB and month with 10 GB free, 100 GB in R2 costs about $1.70 a month (December 2026).
- The stored session gives full access to the Telegram account; use a separate one. Telegram can limit or ban accounts. Then
  streamed downloads stop; those from Cloudflare go on.
- After another account signs in, Sideload creates a new storage channel and copies the files again. A file whose original is
  gone by then and that was only in the old channel is lost.
- A copy in Cloudflare can be reached by its own address for about a minute after a takedown. A streamed one stops at once.
- Losing the database loses the list of copies: delete the storage channel and the `telegram/` folder in the bucket, and let
  the sync start over.

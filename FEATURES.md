# Transcode Guard Features

Every setting lives in one place: **Dashboard → Plugins → Transcode Guard**, with
one tab per feature. Save sends every tab at once, whichever tab you press it on.

The two nag features are on out of the box and only send messages. Everything
that can interrupt or refuse playback is off until you turn it on, and stays
off across upgrades.

## Which one do you want?

| Your problem | Feature | Default |
| --- | --- | --- |
| Users don't know their client is forcing a transcode | [Playback nag](#playback-nag) | **On** |
| You want a pre-roll before what users watch | [Pre-rolls](#pre-rolls) | Off |
| Browser users miss the nag or need a link to a better client | [Browser install warning](#browser-install-warning) | Off |
| People have MPV Shim but forget to pick it in the cast menu | [MPV Shim auto-select](#mpv-shim-auto-select) | Off |
| A few users transcode constantly and don't notice the nags | [Login nag](#login-nag) | **On** |
| Nagging isn't working and you want it to actually stop | [Transcode limit](#transcode-limit) | Off |
| One account is transcoding on several screens at once | [Simultaneous transcode limit](#simultaneous-transcode-limit) | Off |
| Paused streams hold VRAM for hours | [Paused transcode reaper](#paused-transcode-reaper) | Off |
| Big jobs OOM the GPU and take the working ones down | [GPU resource guard](#gpu-resource-guard) | Off |
| You need to tell everyone something at login | [Message of the Day](#message-of-the-day) | Off |
| You want to see who's transcoding right now | [Live session monitor](#live-session-monitor) | On |

Cross-cutting behaviour — who gets skipped, which clients count, how messages
are delivered — is in [Shared settings](#shared-settings) at the end.

---

## Playback nag

Pops up a message when someone starts a stream that Jellyfin is transcoding
for a reason you care about.

The distinction that makes this plugin worth installing: Jellyfin transcodes
both because a client *can't play the file* and because a client *asked for
less bitrate*. Only the first is worth a message. Someone capping quality on
hotel Wi-Fi gets left alone.

**How it decides.** Jellyfin reports a set of `TranscodeReasons` for each
stream. You pick which ones are worth a nag under **Playback Trigger Reasons**;
if any selected reason is active, the nag fires. A transcode with no reasons at
all is bitrate-driven and never nags.

The defaults cover the compatibility failures — unsupported container, video
and audio codec, subtitle codec, profile, level, resolution, bit depth,
framerate, ref frames, anamorphic and interlaced video, audio channels and
sample rate, video range, and direct play errors.

The bitrate reasons — container bitrate over the limit, video bitrate and audio
bitrate — are in the list but off by default. Jellyfin reports them when a user
picks a lower quality in the client, which still forces a full video re-encode.
Select them if you want those transcodes nagged, counted and limited too.

| Setting | Does | Default |
| --- | --- | --- |
| Nag Title / Nag Message | What the popup says | "Transcoding Detected", then generic "use a client that direct plays" text |
| Delay Before Check (seconds) | How long to wait after playback starts before reading transcode info — Jellyfin doesn't populate it instantly | 5 |
| Message Timeout (ms) | How long the popup stays up | 10000 |
| Playback Trigger Reasons | Which reasons nag | The compatibility set above |

Each trigger reason can also carry **its own message**, so an unsupported
subtitle codec can say something different from an unsupported video codec.
Leave an override blank and the reason falls back to the main Nag Message.
When several selected reasons are active at once, the first override in the
reason list wins.

That includes the bitrate reasons, which sit at the end of the list: a
transcode that fails on the video codec *and* is over the bitrate limit gets
the bitrate override if the codec reason has none of its own. Tick **Bitrate
Messages Only When Bitrate Is the Only Reason** (off by default) to keep the
bitrate messages for transcodes where bitrate is the only selected reason; the
rest get their own override or the main Nag Message.

**Worth knowing.** The nag fires once per video, not once per session — a user
watching three bad files gets three messages, but seeking around one file gets
one. Every nagged playback is also recorded, which is what feeds the login nag
and the transcode limit.

---

## Pre-rolls

Short videos from a folder on the server, played before a video starts, like
the pre-roll at a cinema. Point **Pre-roll Folder** at a folder
Jellyfin can read. Its videos play in file-name order, so `01-`, `02-` prefixes
set it. The folder is read on every playback, so you can add or remove files at
any time without saving anything. H.264/AAC MP4 plays on every client without a
transcode.

**Only clients with Jellyfin's cinema mode play them, and each client decides
when to ask.** Pre-rolls use Jellyfin's intro hook: the client asks for intros
before it starts a video and plays them first. Each user can turn cinema mode
off in their playback settings.

- Jellyfin Web, Desktop and Android ask before any video, except when resuming.
- The Android TV app asks only before movies, never before episodes, and not
  when resuming. That is the app's own rule, tracked upstream as
  [jellyfin-androidtv#2787](https://github.com/jellyfin/jellyfin-androidtv/issues/2787),
  so no setting here can change it.
- Clients that never ask for intros never show pre-rolls.

Only a playback that gets pre-rolls counts toward **Pre-rolls per Session**: an
episode on Android TV uses up nothing, while a pre-roll that was handed out
counts even if the viewer skips it.

| Setting | Default | What it does |
| --- | --- | --- |
| Chance of Pre-rolls (%) | 100 | How likely each playback is to get pre-rolls at all. |
| Pre-rolls per Session | 1 | How many times one session gets pre-rolls. After that, videos play straight through until the app reconnects or the user signs in again. 0 means no limit. |
| Show each pre-roll once per user | Off | A pre-roll the user has seen (started) never plays for them again. Once they have seen them all, nothing plays. |
| Play all pre-rolls in order | Off | Plays every pre-roll back to back. Off plays one: the one the user saw longest ago, so the folder is worked through in order rather than the first file repeating. |
| Random | Off | Picks the pre-roll at random. With play all, shuffles the order. |

Pre-rolls have their own excluded users and client filters, separate from the
nags'. A pre-roll is never nagged about and never counts toward the login nag.

"Seen" is Jellyfin's own per-user play count on the pre-roll, which every client
writes when the pre-roll starts. Each file becomes a hidden library item with no
parent folder, so it never shows up in a library, search or the home screen.
Replacing a file under the same name probes it again; renaming a file makes it a
new pre-roll that everyone sees again.

---

## Browser install warning

In a browser, Jellyfin Web shows the playback nag as a small toast. It drops the
title and disappears after about 3.6 seconds, whatever Message Timeout says.
This setting replaces that toast, for browser sessions only, with a proper
warning: by default a centred dialog with your title, message, the trigger reason, and an
**Install Client** button linking wherever you point it. A browser refused by
the [GPU resource guard](#gpu-resource-guard) or blocked by the
[transcode limit](#transcode-limit) or the
[simultaneous transcode limit](#simultaneous-transcode-limit) gets the same dialog, carrying that
refusal's own title and message instead; there the toast is usually lost behind
Jellyfin Web's own playback error. Since playback has already failed, that
version has a **Close** button, and its reason line reads "Your browser can't
play this directly: …" so it isn't mistaken for the cause of the refusal.

**Needs the [JavaScript Injector](https://github.com/n00bcodr/Jellyfin-JavaScript-Injector)
plugin.** Transcode Guard registers its script with it automatically. Without
the injector, nothing breaks: browsers get the normal toast.

**Only Jellyfin Web counts as a browser.** The test is the client name Jellyfin
records for the session, not the browser name, so Firefox, Chrome, LibreWolf and
anything else running Jellyfin Web all qualify. Jellyfin Media Player, MPV Shim,
Android, Android TV, Swiftfin and every other client keep the normal message,
even the ones that are the web UI inside an app.

**Nothing extra runs.** The warning rides on the nag, refusal or block Jellyfin
already sends over that session's own connection, so the browser makes no extra
requests. Only the one browser that is transcoding sees it, not the user's other
devices. Which playbacks get nagged or refused is still decided entirely by
those features' own settings, exclusions and filters.

| Setting | Does | Default |
| --- | --- | --- |
| Enable enhanced warning for Jellyfin Web browsers | Turns it on | Off |
| Install URL | Where the button goes. Must be a full `http://` or `https://` link; anything else leaves the button out | Empty (no button) |
| Title / Message | The dialog's text. The trigger reason is added underneath. GPU refusals and transcode limit blocks use their own title and message instead | "Transcoding detected" |
| Style | How insistent the warning is; see below | Standard |
| Position | Where on the screen it appears: the center, or any edge or corner | Center |
| Close automatically after (seconds) | 5-180. The countdown pauses while the pointer is over the dialog | 60 |

| Style | Looks like | While it is up |
| --- | --- | --- |
| Subtle | A small, quiet card | The page and the player stay usable |
| Friendly | A rounded green card | The page and the player stay usable |
| Standard | A dialog | The page is dimmed and blocked |
| Aggressive | A large red dialog with a pulsing edge | The page is darkened and blocked, and the warning can't be closed for the first 5 seconds |

Style and position apply to refusals and blocks too. The settings page suggests a
title and message to match each style, and leaves any you wrote yourself alone.

The viewer can close it early with **Continue** (**Close** on a refusal), or Esc
in Standard and Aggressive, and the same playback never shows it twice. Jellyfin
Web still shows its own toast briefly underneath. Browser tabs opened before you
switched this on, or before a plugin update, need a reload to pick up the script.

---

## MPV Shim auto-select

[Jellyfin MPV Shim](https://github.com/jellyfin/jellyfin-mpv-shim) direct plays
almost anything, but only once it has been picked in Jellyfin Web's cast menu.
With this on, Jellyfin Web picks it by itself when someone signs in or loads the
page, and videos then play in MPV instead of the browser. The setting is at the
bottom of the **Browser Warning** tab, and works with or without the warning.

**Needs the [JavaScript Injector](https://github.com/n00bcodr/Jellyfin-JavaScript-Injector)
plugin**, like the warning. Without it, viewers pick their shim themselves.

**Which shim is selected.** The viewer's own, signed in as the same user, and
only if Jellyfin sees the same IP address for it and the browser. Opening
Jellyfin somewhere else doesn't start a movie on the computer at home. If more
than one shim matches, none is selected.

**When it stays out of the way:**

- The viewer switched back to the browser or to another device. That lasts until they close the tab.
- The browser is already playing something, or a device is already selected.
- The viewer ticked Jellyfin Web's own auto cast for another device that is available.
- Jellyfin Web is in its mobile or TV layout, or runs inside an app such as Jellyfin Media Player.

| Setting | Does | Default |
| --- | --- | --- |
| Select the viewer's MPV Shim automatically | Turns it on | Off |

**Worth knowing.** Behind a reverse proxy, Jellyfin has to know the proxy
(**Dashboard → Networking → Known proxies**), or every client seems to have the
same address. A shim started after the page was opened is selected at the next
reload. Switch the setting off before you *disable* Transcode Guard, because
JavaScript Injector keeps serving the script until then; uninstalling removes it.

---

## Login nag

Catches the repeat offender who dismisses every playback nag. When a user signs
in — or reopens Jellyfin after being idle for 10 minutes — this checks their
recent history and, past a threshold, tells them how bad it's got.

| Setting | Does | Default |
| --- | --- | --- |
| Login Nag Threshold | Bad transcodes needed to trigger | 5 |
| Login Nag Time Window | How far back to count: Week or Month | Week |
| Login Nag Title / Login Nag Message | What the popup says. The message supports `{{transcodes}}` and `{{timewindow}}` | "Transcoding Alert", then generic text |

**Two things stop it becoming noise.**

It's rate-limited to once per time window, so a user on a weekly window hears
about it once a week regardless of how often they sign in.

And it forgives. If a user goes back to direct play after a bad transcode, they
earn an improvement credit and the nag goes quiet until they regress. Someone
who fixes their client stops hearing about it immediately, rather than serving
out the rest of the window.

History is kept for 30 days, so a Month window always has full data.

---

## Transcode limit

The login nag can count, but it can only ever ask nicely. This makes the same
count enforceable: past a second, higher threshold, the next bad transcode is
refused before FFmpeg starts.

**Set it above the login nag threshold.** Nag at 5, stop at 10 — the user gets
warned several times before anything is denied. There's deliberately no second
policy to configure: the count, the window, the trigger reasons, and every user
and client exclusion are the login nag's. One policy, two points on it.

| Setting | Does | Default |
| --- | --- | --- |
| Transcode Limit | Bad transcodes before refusing | 10 |
| Blocked Playback Clip | Choose a video file on the Jellyfin server to play when this limit refuses a request | Empty |
| Blocked Title / Blocked Message | The popup. Supports `{{transcodes}}`, `{{timewindow}}`, `{{limit}}`. Also the text of the [browser install warning](#browser-install-warning) when a browser is blocked | "Transcode limit reached" |

With a clip selected, Jellyfin replaces the blocked device's queue with that one video.
Playback ends when the clip finishes. Cinema mode is optional. If the file is in the
cinema pre-roll folder, Transcode Guard reserves it for refusals while the limit is on.
Use a clip your clients can direct play, such as an MP4 with H.264 video and AAC audio.
If the file is missing or the client cannot receive a remote play command, the guard
uses the blocked message.

**What it never refuses.** Only what the login nag counts. Direct play, direct
stream, bitrate-only transcodes (unless you selected the bitrate reasons),
audio-only streams, excluded users, filtered clients, and Live TV when it's
excluded all pass through. A user over the limit
can still watch anything their client plays properly — the limit removes the
option to make the server do the work, not the ability to watch.

**It won't cut off what someone is already watching.** Jellyfin starts a fresh
FFmpeg job every time you seek, and the event recorded for the current
playback is often what pushes its own owner over the line. Without an
exemption, the film that hit the limit would be the one killed mid-scene. It
isn't: the limit applies to the next thing a user starts.
The exemption requires a successful FFmpeg launch for the same playback session.
A client's "now playing" report does not grant it, so retries after a refusal
remain blocked even if the client reports that the video has started.

**A refusal costs nothing.** It returns HTTP 403, starts no FFmpeg process, and
records no event — so being refused can't push someone further over. Raise the
limit, reset the user or wait for the window to roll and playback works again,
with no restart.

**Current Counts** lists what each user has toward the limit. Tick users and press
**Reset selected** to start them again from zero, right away and without Save. The
login nag shares the count, so it starts over too. The list is read from the
history the login nag already keeps, and only while this tab is open with the
limit on.

**One caveat.** The count is held for a few seconds to keep a client's retry
storm off the history file, so a user sitting exactly on the limit may get one
or two more through, and an edited threshold applies within seconds rather than
instantly.

Setting the limit below 1 disables it rather than blocking everything.

---

## Simultaneous transcode limit

Caps how many videos one user can have transcoding at the same time. Once their
other devices are at the maximum, the next transcode is refused before FFmpeg
starts, with a popup saying why.

This one is about load, not nagging. A shared login, or one person with the TV,
the phone and the laptop all going, can hold several encoder sessions at once;
this makes the answer "this many, then stop".

| Setting | Does | Default |
| --- | --- | --- |
| Limit simultaneous transcodes per user | Turns it on | Off |
| Global Maximum | How many transcodes every user may run at once | Empty (no limit) |
| Per-User Maximums | One field per user. A value here wins over the global maximum, higher or lower; empty uses the global maximum | Empty |
| Blocked Title / Blocked Message | The popup. Supports `{{active}}` and `{{limit}}`. Also the text of the [browser install warning](#browser-install-warning) when a browser is blocked | "Too many transcodes at once" |

Switched on with no maximum anywhere, nothing is limited. A per-user maximum
works without a global one, so you can cap a single account and leave everyone
else alone — or set a global 2 and give one household account 4.

**What counts.** Every running video transcode, bitrate-only transcodes and Live
TV included, because they cost the server the same. Direct play, direct stream
(remux) and audio-only streams are never counted and never refused. The nag's
user exclusions, client filters and Exclude Live TV don't apply here: to give
someone more room, give them a higher per-user maximum.

**Counted per device.** A device plays one thing at a time, so its own transcode
never counts against it. A seek, an audio track change or the next episode
starts a fresh FFmpeg job on the same device, and replaces that device's
transcode rather than adding one. Only a different device can be the one that
goes over. Two tabs in one browser share a device ID, so they count once.

**Counted from the moment it's admitted.** The count comes from the FFmpeg jobs
the guard let through, not the dashboard's session list, which lags a few
seconds behind a launch. Two devices pressing play together can't both take
the last place. A transcode stops counting when its FFmpeg process exits: when
playback stops, or when Jellyfin has finished transcoding the file ahead of the
viewer. A paused transcode still holds its encoder, so it still counts — the
[paused transcode reaper](#paused-transcode-reaper) is the fix for those.

**A refusal costs nothing.** HTTP 403, no FFmpeg process. Stop another stream
and the next attempt works, with no setting change or restart.

**Lowering a maximum** doesn't stop anything already running. Until the user is
back under it, a seek in one of those streams is checked like any new start
and can be refused.

---

## Paused transcode reaper

Jellyfin never evicts a paused transcode. A paused client keeps checking in, so
its FFmpeg process holds VRAM, an encoder session, and its output files for as
long as someone leaves the pause screen up — which can be overnight.

This stops one that's been paused too long.

| Setting | Does | Default |
| --- | --- | --- |
| Stop after paused for (minutes) | The deadline | 25 |
| Warn this many minutes first | Popup before the deadline; 0 sends none | 2 |
| Warning Title / Warning Message | Supports `{{minutes}}` | "Still there?" |
| Also stop paused direct play | Widens it to every paused session | Off |

**How it stops things.** The client is asked to stop first, which leaves behind
the resume point the last progress report saved. A client that ignores that has
its FFmpeg job ended server-side. Neither path signs the user out or removes
their device — they press play and carry on from where they were.

This one applies to *every* paused transcode, including Live TV and CPU
transcodes, because all of them hold resources. It has **its own exclusion
list**, separate from the nag exclusions.

**On direct play.** Off by default and deliberately so: direct play holds an
open file handle and a stream slot rather than VRAM and an encoder session, so
it's cheaper to leave alone. It's also stop-only — there's no FFmpeg process to
end if the client ignores the request.

---

## GPU resource guard

Refuses an NVIDIA hardware transcode that isn't going to fit, before FFmpeg
launches. The alternative is worse than a refusal: when CUDA can't allocate,
Jellyfin retries, and you get a storm of doomed FFmpeg launches instead of one
clean failure.

**Not a fixed threshold.** It reads free VRAM immediately before launch and
budgets each job from its actual shape — source resolution and bit depth, CUDA
filters like tonemapping, output resolution, ref frames. A 1080p SDR job gets a
small budget and can use a gap that a "keep 2GB free" rule would waste, while a
4K HDR tonemap job is kept out when it genuinely won't fit.

| Setting | Does | Default |
| --- | --- | --- |
| GPU index | Fallback device. An explicit GPU chosen by FFmpeg wins over this | 0 |
| VRAM limit (MB) | Treats the GPU as if it had only this much memory, so transcodes are refused sooner. Blank uses all of it | blank |
| GPU check timeout (ms) | How long to wait for `nvidia-smi` before giving up and allowing | 1000 |
| nvidia-smi path | Leave blank to resolve from `PATH` | blank |
| Refusal Title / Refusal Message | The popup — keep server detail out of it. Also the text of the [browser install warning](#browser-install-warning) when a browser is refused | "Transcoding unavailable" |

**Keeping some VRAM back.** Set a VRAM limit to stop before the GPU is full. With
15000 on a 20 GB GPU, a transcode only starts if it fits in what's left of those
15 GB, counting everything that uses the GPU, not only Jellyfin. The rest stays
free for other programs. It applies to this server's GPU, not to overflow GPUs,
and never stops a transcode that's already running.

**Scope.** NVIDIA video transcodes only. Direct play, direct stream, remux,
audio-only, and CPU transcodes are never refused. QSV, VAAPI, and VideoToolbox
are never refused.

**It fails open.** If free VRAM can't be read — `nvidia-smi` missing, too slow,
not permitted — playback is allowed. A guard that can't see the GPU must not
become an outage. `nvidia-smi` has to be runnable by the Jellyfin server
process, which in Docker means the NVIDIA runtime is wired up.

**Calibration.** After launch it samples per-process memory for the FFmpeg PID
and logs the real figure next to the job shape and the budget it predicted,
which is how the estimates get tuned. If container PID namespaces block
attribution, admission still works — the temporary reservation just expires on
its timer.

A refused stream returns HTTP 403 and starts no process. Free some VRAM and the
next attempt works, with no setting change or restart.

### Overflow GPUs

Instead of refusing a transcode that doesn't fit, send it to a GPU in another
server. FFmpeg runs there through
[ffmpeg-over-ip](https://github.com/steelbrain/ffmpeg-over-ip), and the files
stay here. [Setup guide](docs/gpu-overflow.md).

| Setting | Does | Default |
| --- | --- | --- |
| Use overflow GPUs | Offers them every transcode the guard would refuse | Off |
| Client path | That GPU's own copy of the ffmpeg-over-ip client | — |
| Stats address / GPU index | Where the other server reports its GPUs, and which one this is | — |
| Maximum transcodes | How many it may run at once, whoever started them | 3 |
| MAC address | The network card that wakes this GPU's server. Blank uses the ones it reported while awake | blank |
| Wake address | Where the wake packet goes, when not to the server's own address. [Needed in a container](docs/gpu-overflow.md#waking-the-server) | blank |
| Formats it may encode | H.264, HEVC and AV1. When this server is full, a player that accepts several gets one that's ticked | H.264 and HEVC |
| Wake sleeping servers | Sends Wake-on-LAN to one that doesn't answer | On |
| Waking Title / Waking Message | The popup while one is waking, in place of the refusal's | "Almost ready" |
| Ready Title / Ready Message | The popup that follows once it's awake | "Ready to play" |
| Failed Title / Failed Message | The popup that follows when it isn't ready after three minutes | "Not available" |

**This one fails closed.** A GPU that can't be read, is at its maximum, or might
not run the job isn't used, and the transcode is refused as usual.

**Transcodes are spread out.** Each goes to the GPU running the fewest, and to the
first listed when they're equal.

**A stream stays where it started.** A seek starts a new FFmpeg job, and it goes
back to the same GPU while that has room. If the GPU is lost, the stream carries
on at another one.

**Waking only when needed.** A sleeping server is woken when a transcode doesn't
fit here, never in case it might be needed. That viewer is asked to try the video
again in a minute, for up to three minutes. After that, or when their transcode couldn't go there anyway, they
get the usual refusal.

**Told how it ended.** Everyone who got the waking message gets a second one: ready,
when a GPU has room for their video and its ffmpeg-over-ip client answers, or failed,
when that hasn't happened after three minutes. It's skipped if they've already started
something.

---

## Message of the Day

An announcement sent once per session at login. Maintenance windows, new
library, whatever.

Entirely unrelated to transcode history. It has its own title and message, its own
exclusion list, and its own client filters, none of which are shared with the
nags — so you can announce to everyone while nagging only browser users, or the
reverse.

**Sessions already signed in when you enable it get nothing** until they sign in
again. If a user is due both the MOTD and a login nag, the nag waits for the
MOTD to time out first, so clients that only show one message at a time still
display both.

---

## Live session monitor

The **Live Sessions** tab of the settings page. Shows the sessions currently
matching your rules, so you can confirm a filter does what you expected without
tailing the server log. Refreshes every 15 seconds while the tab is open, or on
demand, and looks nothing up on the other tabs. It reads your saved settings, so
save before checking a change.

---

## Shared settings

### User exclusions

Three separate lists, deliberately not shared:

| List | Tab | Covers |
| --- | --- | --- |
| **Manage Excluded Users** | Playback | Playback nags, login nags, and the transcode limit |
| **Manage Excluded Users (MOTD)** | MOTD | The MOTD only |
| **Manage Excluded Users (Paused Transcodes)** | Paused Reaper | The reaper only |

Excluding someone from nags also excludes them from the transcode limit — the
limit enforces the nag's count, so it inherits the nag's exemptions.

The simultaneous transcode limit has no exclusion list. It's a resource cap, and
a higher per-user maximum is how you give someone more room.

### Client filters

On the Playback tab. Case-insensitive substring matching against the client
name, one per line or comma-separated. `browser` matches "Jellyfin Web
(browser)".

- Empty include list means every client is eligible.
- A non-empty include list means only matching clients are.
- **Exclude always wins** over include.

A filtered client is skipped for nags *and* its history doesn't count toward
the login nag or the transcode limit. The MOTD keeps its own separate pair.

### Exclude Live TV

Off by default. When on, Live TV channel streams don't trigger playback nags,
don't count toward the login nag, and aren't refused by the transcode limit.

It does **not** apply to the paused transcode reaper or the simultaneous
transcode limit — a Live TV transcode holds the same resources as any other, so
it is still reaped when paused and still counted when running.

### Sticky messages

Some clients dismiss Jellyfin popups almost instantly. Sticky mode sends the
message three times, 3 seconds apart, with a 4-second timeout per send.

It's a separate toggle on each feature, so you can make refusals sticky while
leaving routine nags alone. Non-sticky messages use the configured Message
Timeout.

### Message placeholders

| Placeholder | Available in | Is |
| --- | --- | --- |
| `{{transcodes}}` | Login nag, Blocked message | Their count in the window |
| `{{timewindow}}` | Login nag, Blocked message | "week" or "month" |
| `{{limit}}` | Blocked messages | The configured limit, or the user's simultaneous maximum |
| `{{active}}` | Simultaneous blocked message | How many of their other devices are transcoding |
| `{{minutes}}` | Paused transcode warning | Minutes until the stream is stopped |

Placeholders work in messages, not titles. A title left blank falls back to its default.

### Logging

**Enable Logging** is on by default and adds per-decision detail — which
sessions were skipped and why, which messages were delivered. Refusals and
guard warnings are logged regardless. Turn it on before reporting a bug.

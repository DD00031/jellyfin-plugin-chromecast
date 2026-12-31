# CLAUDE.md

Context for future work on this repo. Read this before making architectural changes - a lot of
the design here is the result of protocol-level research, not guesswork, and re-deriving it from
scratch would waste time (or reintroduce bugs already understood and avoided).

## What this is

A Jellyfin **server plugin** that adds Google Cast (Chromecast) devices to Jellyfin's built-in
"Play On" cast interface, on every client - critically including the iOS/iPadOS/macOS apps, which
have no Google Cast SDK of their own (Safari/WKWebView doesn't support Chrome's `chrome.cast` API
at all). The user's household is almost entirely Apple devices via the official apps, so a
solution that only works from Chrome (i.e. relying on jellyfin-web's existing cast button and
Google's Cast Sender SDK) doesn't solve their actual problem.

Secondary requirement: content that a Chromecast can't decode - specifically H.265/HEVC, which the
user confirmed 3rd-gen Chromecast hardware chokes on - must get transcoded automatically.

Target: **Jellyfin 12.x** (12.0 was released September 2026; built against 12.0.0, tested through 12.4). Not maintaining 10.x/11.x compatibility;
12.0's plugin ABI is a breaking change from 10.11.x anyway (EF Core rewrite, .NET 10, `Jellyfin.Api`
namespace reorg), so there's no realistic way to support both from one build.

## Why not just use Google's Cast Sender SDK?

That's what jellyfin-web already does for Chrome/Android users, and it already works fine for
them - nothing to build there. It's irrelevant for this user's clients because Safari/WKWebView
(which the iOS/iPadOS/macOS apps use for their web-based UI) has no Cast Sender SDK support at
all. A server-side plugin sidesteps this entirely: it speaks the CastV2 protocol directly from the
.NET server process over the LAN, so it doesn't matter what client (or client platform) initiated
the "cast" - the plugin only needs Jellyfin's own client-agnostic session/remote-control
mechanism (the same one DLNA "Play To" uses) to receive the command.

## History: the first attempt (`jellycast`, built for 10.11.x)

There's a previous prototype at <https://github.com/DD00031/jellycast> (also in this session's
memory as the starting point) that got the core idea half right and half wrong:

**Right:** registering each discovered Chromecast as a Jellyfin `SessionInfo` with a custom
`ISessionController`, exactly mirroring how DLNA PlayTo works. This is *why* it shows up in the
cast menu identically on every client - that menu lists `ISessionManager.Sessions`, not anything
Google-Cast-SDK-specific. This repo keeps that part of the design essentially unchanged
(`Discovery/ChromecastDiscoveryManager.cs`, `Discovery/ChromecastHost.cs`).

**Wrong:** it launched Google's generic **Default Media Receiver** (app ID `CC1AD845`) and
hand-built raw stream URLs (direct MP4 or HLS `master.m3u8`) for it to load via the standard
CastV2 `MediaChannel`. The user reported this was unreliable - "worked sometimes, mostly didn't."
The generic Default Media Receiver's HLS support is known in the wider Chromecast dev community to
be inconsistent, especially against older Chromecast firmware; reinventing codec negotiation and
stream URL construction outside of Jellyfin's own PlaybackInfo pipeline is also just a lot of
surface area for subtle bugs (see the receiver protocol section below for what this repo does
instead, and why it avoids that whole class of problem).

## The actual design: hand off to Jellyfin's own receiver

Jellyfin already ships a full cast receiver app - <https://github.com/jellyfin/jellyfin-chromecast>
- bundled with every Jellyfin server, and it's what Chrome/Android users already cast to today,
successfully, every day. Registered Cast Application IDs:

- **Stable**: `F007D354`
- **Unstable**: `6F511C87`

This receiver is a real Jellyfin client: it runs Google's CAF (Cast Application Framework) player
(far more mature HLS support than the generic Default Media Receiver), calls Jellyfin's own
`PlaybackInfo` API to decide transcode vs. direct-play using **its own accurate, per-device-model
codec support detection** (`components/codecSupportHelper.ts` in that repo probes real hardware
decode support at runtime) - which is exactly the mechanism that already correctly excludes HEVC
for hardware that can't decode it - and reports playback progress straight back to the server via
its own authenticated API calls.

So instead of reimplementing all of that (stream URLs, HLS, codec negotiation, subtitle handling),
**this plugin launches that same receiver and speaks the same protocol jellyfin-web's Chrome
sender already speaks to it.** The plugin's own code is deliberately thin: discover devices,
appear in the cast menu, launch the receiver, hand off a "play this" command, relay minimal status
back for the "Play On" UI. All the hard, previously-buggy parts are inherited from code that
already works correctly for Chrome/Android users.

### The `connectsdk` protocol

Everything beyond bare media transport goes over a custom CastV2 namespace, exactly:

```
urn:x-cast:com.connectsdk
```

(confirmed from the receiver's own source: `src/helpers.ts` `broadcastToMessageBus`,
`src/components/maincontroller.ts` line ~526).

**Sender → receiver** message shape (`Cast/ConnectSdkChannel.cs` `SendCommandAsync`):

```json
{
  "command": "PlayNow",
  "userId": "<guid>",
  "accessToken": "<jellyfin access token>",
  "serverAddress": "http://192.168.x.x:8096",
  "receiverName": "Living Room TV",
  "options": { }
}
```

`serverAddress` and `accessToken` are required on every message - the receiver calls
`JellyfinApi.setServerInfo(...)` on the *first* message it receives (regardless of which command),
which is also when it reports its device capabilities back to the server. There's no separate
handshake step needed; the first real command (typically `PlayNow`) does double duty.

Commands the receiver's `CommandHandler` supports (from `src/components/commandHandler.ts`):
`PlayNow`, `PlayNext`, `PlayLast`, `Shuffle`, `InstantMix`, `DisplayContent`, `NextTrack`,
`PreviousTrack`, `SetAudioStreamIndex`, `SetSubtitleStreamIndex`, `Identify`, `Seek`, `Stop`,
`PlayPause`, `Pause`, `Unpause`, `SetRepeatMode`. Volume/mute (`VolumeUp`/`VolumeDown`/
`Mute`/`Unmute`/`ToggleMute`/`SetVolume`) are explicitly **not** implemented receiver-side - the
receiver's own source says "handled on the sender" - so this plugin sends those over the
*standard* CastV2 receiver channel (`ReceiverChannel.SetVolume`/`SetMute`) instead, matching what
the Chrome sender does.

`PlayNow`/`PlayNext`/`PlayLast` options shape (`Cast/ConnectSdkMessages.cs` `PlayNowOptions`,
matching the receiver's `PlayRequest` interface):

```json
{
  "items": [ /* Id, ServerId, Name, Type, MediaType, IsFolder of each; the receiver fetches the rest */ ],
  "startPositionTicks": 0,
  "mediaSourceId": "...",
  "audioStreamIndex": 1,
  "subtitleStreamIndex": null
}
```

The receiver keeps its **own** internal play queue from the full `items` list (see
`translateItems` in `maincontroller.ts`), so `NextTrack`/`PreviousTrack` are just forwarded
commands - this plugin does not track queue position itself.

**Receiver → sender** status broadcasts (`Cast/ConnectSdkMessages.cs` `ConnectSdkStatusMessage`,
matching the receiver's `BusMessage` type in `src/types/global.d.ts`):

```json
{ "type": "playbackstart" | "playbackprogress" | "playbackstop" | "playstatechange" | "error" | "connectionerror",
  "message": "...",
  "data": "<JSON-encoded PlaybackProgressInfo, itself a string, not a nested object>" }
```

Important: the receiver already calls Jellyfin's `reportPlaybackStart/Progress/Stopped` REST
endpoints **itself**, using its own access token, as a real authenticated client
(`components/jellyfinActions.ts`). It broadcasts the same data back over `connectsdk` purely so a
sender's own UI can mirror state - **this plugin does not need to, and does not, treat these
broadcasts as the source of truth for playback history/resume points.** It only uses them to keep
its synthetic `SessionInfo`'s displayed state (play/pause, position) in sync for the "Play On"
remote-control UI. This is a meaningful robustness improvement over the previous prototype: even
if this plugin's `ChromecastSessionController` crashes or reconnects mid-cast, the actual playback
record is unaffected because the receiver reports it independently.

### Access tokens

The receiver needs its own valid Jellyfin access token to make those API calls (it's a real
client, not a proxy). This plugin mints one server-side, scoped to the controlling user, via:

```csharp
ISessionManager.AuthenticateDirect(new AuthenticationRequest { UserId = ..., ... })
```

Confirmed by reading the actual server source
(`Emby.Server.Implementations/Session/SessionManager.cs`): `AuthenticateDirect` calls
`AuthenticateNewSessionInternal(request, enforcePassword: false)` - i.e. it looks the user up by
ID and skips password validation entirely. This is the same category of trusted, in-process
mechanism used elsewhere in Jellyfin for "phantom" devices; a server-side plugin runs with full
server trust, so this is the intended pattern, not a workaround. The token is reused for as long
as the receiver stays open (minting another for the same device id logs the previous one out) and
revoked (`ISessionManager.Logout(token)`) when the receiver is closed or the CastV2 connection
drops. There is no expiry fallback: the old `AccessTokenLifetimeMinutes` setting was never read
and was removed in 0.1.4.0. Every mint counts against the user's "max simultaneous sessions"
limit (`SessionManager` refuses when the user's existing session count already reaches it); the
plugin logs a specific error for that and the settings page and README warn about it.

## Vendored SharpCaster

`external/Sharpcaster/` is a trimmed, lightly patched copy of
<https://github.com/Tapanila/SharpCaster> (MIT license) used for the CastV2 protocol, mDNS
discovery (`ChromecastLocator`, via the `Zeroconf` package), and low-level media control.

**Why vendored instead of a plain NuGet package reference:** `ChromeCastClient` only wires up a
fixed, hardcoded set of built-in channels in its constructor (Connection, Heartbeat, Receiver,
Media, MultiZone, Spotify) with no public API to register an additional channel for a custom
namespace - and reaching the `connectsdk` namespace is required for everything described above.
The patch adds exactly one method (`AddChannel`); see `external/Sharpcaster/PATCH.md` for the full
rationale and the option of upstreaming it later to drop the vendoring.

Note for future reference: this is a *different* reason than what the previous `jellycast`
prototype's vendoring comment suggested (it cited a RID-specific runtime-asset conflict). That
issue is real too and is handled the same way here (`CopyLocalRuntimeTargetAssets=false` in the
plugin `.csproj`, plus a post-publish target stripping `Microsoft.Extensions.*` assemblies that
Jellyfin's host already provides - see the comments in `Jellyfin.Plugin.Chromecast.csproj` for
why; a mismatched copy of those breaks the plugin loader's reflection-based `GetTypes()` scan with
a `TypeLoadException` and silently disables the whole plugin). Both problems are handled; they're
independent of each other.

## Project layout

```
Jellyfin.Plugin.Chromecast/
  Plugin.cs, PluginServiceRegistrator.cs      - plugin entry points
  Configuration/                              - PluginConfiguration.cs, configPage.html (dashboard settings UI)
  Discovery/
    ChromecastHost.cs                         - IHostedService owning the discovery manager's lifetime
    ChromecastDiscoveryManager.cs             - mDNS scan loop, registers/retires SessionInfo per device
    ManualDevices.cs                          - looks up Chromecasts by the addresses in the settings (unit-tested)
  Cast/
    ConnectSdkChannel.cs                      - custom CastV2 channel for urn:x-cast:com.connectsdk
    ConnectSdkMessages.cs                     - DTOs for the connectsdk message shapes above
  Api/
    ChromecastController.cs                   - admin API for the settings page (device list, test)
  Cast/CastTimeout.cs                         - timeout wrapper for every call to the device
  Api/RemoteScreenController.cs               - the web client scripts, and the play queue for the remote control
  Api/CastAsController.cs                     - who an administrator casts as (behind Web/castas.js)
  Web/
    remote.js                                 - the plugin's own remote control screen (runs in the web client)
    castas.js                                 - "Cast as" in the cast menu (runs in the web client)
    RemoteScreen.cs, RemoteScreenFilter.cs    - adds those scripts to index.html; WebScript.cs, ResponseRewriter.cs
  Session/
    RemoteSubscriptions.cs                    - connect/disconnect detection logic (pure, unit-tested)
    QueueBatches.cs                           - splits a long play queue over several messages (pure, unit-tested)
    PlayRequestGate.cs                        - one PlayNow in flight at a time (pure, unit-tested)
    TrackCarryOver.cs                         - matching audio/subtitle tracks for the next item (pure, unit-tested)
    SegmentSkip.cs                            - when to skip an intro or credits (pure, unit-tested)
    CastAsUserController.cs                   - extra cast menu entry per user ("Eettafel TV (Mom)")
    SubtitleTiming.cs, SubtitleTimingFilter.cs - timing choices in the subtitle menu; shifts the .vtt served
    ReceiverReports.cs, ReceiverReportFilter.cs - drops the receiver's position-0 reports for items not playing
    ReadyScreenFilter.cs                      - keeps chosen libraries off the ready screen
    ReadyScreenHold.cs                        - keeps the ready screen off a video being replaced (pure, unit-tested)
    SubtitlePrefetcher.cs                     - has the server extract embedded subtitles early; PlayQueue
    ChromecastSessionController.cs            - ISessionController: Jellyfin commands -> connectsdk commands,
                                                 connectsdk status -> Jellyfin session state
    RemoteControlListener.cs                  - IWebSocketListener: detects clients connecting to /
                                                 disconnecting from a remote player
  VerboseGatedLogger.cs                       - ties routine/debug log output to the "Verbose logging" setting
external/Sharpcaster/                         - vendored + patched SharpCaster (see PATCH.md)
tests/Jellyfin.Plugin.Chromecast.Tests/       - unit tests (dotnet test tests/Jellyfin.Plugin.Chromecast.Tests)
```

## Current status (as of this writing)

**The plugin builds successfully** against real Jellyfin.Controller/Model/Data 12.0.0 packages
(`dotnet build Jellyfin.Plugin.Chromecast/Jellyfin.Plugin.Chromecast.csproj`). Several API surfaces
changed from what the pre-EF-Core-rewrite `jellycast` prototype assumed - resolved by decompiling
the actual 12.0 NuGet packages rather than guessing (see git log for specifics): `MediaType` moved
to `Jellyfin.Data.Enums`; `User.HasPermission`/`IsAdministrator` is no longer a direct member but
an extension method (`Jellyfin.Data.UserEntityExtensions.HasPermission`) against
`Jellyfin.Database.Implementations.Enums.PermissionKind`; `ISessionManager.ReportCapabilities`
gained a second (controlling) session id parameter.

**Casting is confirmed working end-to-end against real hardware**, including the core goal of this
whole project: an H.265/HEVC source correctly transcodes to H.264 server-side and plays back
successfully on a real 2015-era Chromecast. Verified by casting to two real devices ("Woonkamer
TV", "Eettafel TV") from the local (now 12.0) test Jellyfin server on the user's Mac. Both a plain
H.264 item and an HEVC item were cast, watched playing on the actual TV, and confirmed via the
`/Sessions` API (`PlayMethod: Transcode`, advancing `PositionTicks`, correct ffmpeg
`-codec:v:0 libx264` invocation for the HEVC source - visible in the server log).

### Bugs found only by testing against a real device (not catchable by compiling alone)

1. **CastV2 messages must target the launched app's transport id, not "receiver-0".** The default
   CastV2 destination (`Sharpcaster.DefaultIdentifiers.DESTINATION_ID = "receiver-0"`) is the
   platform-level channel; a message meant for the *running app* (our launched receiver) is
   silently dropped unless addressed to that app's own `TransportId` from the launch/status
   response. SharpCaster's own `MediaChannel` always does this; the connectsdk channel didn't.
   Fixed by threading `transportId` through `ConnectSdkChannel.SendCommandAsync` and
   `ChromecastSessionController` (captured from `LaunchApplicationAsync`'s response, stored in
   `_appTransportId`, cleared on disconnect/invalidate).
2. **Mixed JSON casing requirement.** The outer connectsdk envelope and `PlayRequest`-shaped
   options (`command`, `userId`, `startPositionTicks`, `mediaSourceId`, ...) are camelCase (plain
   JS/TS convention), but the nested `items` array must stay in Jellyfin's native PascalCase - the
   receiver reads each one as a genuine `BaseItemDto`, identical to a real `GET /Items` response.
   Serializing everything through one camelCase `JsonSerializerOptions` silently renamed every
   field on every item, and the receiver just never got usable metadata (no error, no crash - it
   would have failed some `item.Name`/`item.Id`-style property access client-side with nothing
   reported back over connectsdk). Fixed by pre-serializing each item to a `JsonElement` with
   default (PascalCase) options before it goes into the outer camelCase envelope - a `JsonElement`
   already embedded in the object tree is written out verbatim, bypassing the outer naming policy.
3. **Uncaught exceptions inside `SendPlayCommand`/`SendPlaystateCommand` vanish silently.**
   Jellyfin's `SessionManager` does not appear to await/observe the `Task` an `ISessionController`
   returns (commands are presumably broadcast to every session controller without waiting on each
   one individually) - a fault thrown from either method disappears with **no log output
   whatsoever**, which is exactly what turned a real, later-confirmed exception (a write to a dead
   `SslStream`) into what looked for a long time like a total, unexplainable silent hang. Both
   methods now wrap their core logic in try/catch and log any exception explicitly. **Any
   `ISessionController` method that does real I/O should assume its return value is never
   observed by the caller and must handle/log its own failures.**
4. **No timeout on SharpCaster's request/response matching.** `WaitingTasks` (keyed by CastV2
   `requestId`) has no built-in timeout - if a response never arrives, the awaiting call hangs
   forever with no exception. `LaunchApplicationAsync` is now wrapped with an explicit 10s
   `Task.WhenAny`-based timeout.
5. **A failed send should invalidate the cached connection, not just log and move on** - otherwise
   every subsequent command keeps failing against the same known-dead `ChromecastClient`. Added
   `InvalidateConnection()` (nulls `_client`/`_connectSdkChannel`/`_appTransportId`), called from
   every catch block that touches the network. A fresh `SendPlayCommand` afterwards correctly
   reconnects and relaunches from scratch (confirmed).
6. **Class library projects don't copy-local their full transitive dependency closure by
   default** - only apps do. A plain `dotnet build` of this plugin was silently missing
   `Zeroconf.dll`/`Google.Protobuf.dll`/`System.Reactive.dll` (Sharpcaster's own dependencies,
   pulled in via the vendored `ProjectReference`) from the output folder, discovered only by
   actually deploying and checking the plugin folder contents against the server log's "Loaded
   assembly" lines. Fixed with `<CopyLocalLockFileAssemblies>true</CopyLocalLockFileAssemblies>`
   in the plugin `.csproj`.

### RESOLVED: the CastV2 control connection didn't reliably survive between commands

Confirmed fixed by testing: cast → wait 38s (well past the previous ~20-30s failure window) →
`Pause` → **actually paused on the TV** → `Unpause` → `Stop` → **actually stopped on the TV**,
with the minted access token correctly revoked (`Logging out access token` in the server log) on
`Stop`. Also confirmed: the "Play On" session's live `PlayState` (position, pause state, ...) now
populates correctly during playback, which it never reliably did before either - same root cause.

The actual root cause turned out to be completely different from what the symptom ("dead SslStream
write error" a while after casting) suggested, and had nothing to do with heartbeat timing as
such. Real Chromecast hardware sends unsolicited `MEDIA_STATUS` broadcasts (CAF's own internal
media session status - the receiver uses `cast.framework.PlayerManager` internally, so this
happens regardless of anything this plugin's own connectsdk protocol does). One such broadcast had
a `"requestId"` value that didn't fit `System.Text.Json`'s deserialization target
(`MessageWithId.RequestId` is a plain `System.Int32`), throwing a `JsonException` **outside** the
one per-message try/catch that existed in SharpCaster's receive loop. That exception propagated
all the way out to the try/catch wrapping the *entire* `while(true)` receive loop, whose `catch`
just logs and lets the loop end - silently, permanently. Every subsequent inbound message was lost
from that point on, including this same client's own heartbeat PONG replies. The "heartbeat
timeout" disconnect actually observed ~20-30s later wasn't a real heartbeat failure - it was this
client finally noticing, on its own 10s+10s timer, a symptom of the receive loop having already
died seconds after the cast started.

This was hard to see for a long time because `new ChromecastClient()` (the parameterless
constructor, which is what this plugin was using) passes a **null logger** through to every
built-in SharpCaster channel, silencing all of its own diagnostics - heartbeat ping/pong, and
critically, the receive-loop error itself. Debugging only became tractable after (a) passing a
real `ILogger<ChromecastClient>` in `EnsureConnectedAsync`, and (b) temporarily raising the
`Sharpcaster`/`Jellyfin.Plugin.Chromecast` log categories to `Debug` in
`config/logging.default.json` (reverted afterward - don't leave verbose logging on by default).

Fixes (see `external/Sharpcaster/PATCH.md` patch 4 for the main one, patch 3 for a secondary real
bug found along the way that didn't turn out to be the cause):
- **The actual fix**: wrap each message's processing in the receive loop in its own try/catch
  instead of one try/catch around the whole loop, so a single malformed/unexpected message can
  never take the entire connection down.
- `HeartbeatChannel.TimerElapsed` now restarts its own timer after sending an outbound ping
  (`AutoReset = false` meant the "did we get a response" check could otherwise never run - a real,
  separate, confirmed bug, just not the one causing this particular symptom).
- `HeartbeatChannel` gained a settable `AdditionalDestinationId` so heartbeat traffic can also
  target a launched app's own transport id, not just `"receiver-0"` - speculative hardening, not
  confirmed necessary once the real fix was in, but cheap and plausible for other devices/firmware.
- The plugin now passes a real logger into `new ChromecastClient(...)`, and keeps a periodic
  lightweight keep-alive (`ConnectionChannel.ConnectAsync` + `ReceiverChannel.GetChromecastStatusAsync`
  every 5s) to the app's transport while a cast is active, on top of the heartbeat fixes - belt and
  suspenders, not the load-bearing fix, but reasonable to keep.
- `ConnectSdkStatusMessage.Data` was modeled as a JSON-encoded *string*; a live wire capture showed
  it's actually a nested JSON *object* shaped like the receiver's `getSenderReportingData()` output
  (`{ ItemId, PlayState: {...}, QueueableMediaTypes, NowPlayingItem }`), where `PlayState` - not
  `Data` itself - is what maps onto `PlaybackProgressInfo`. Every status broadcast was silently
  failing to parse ("malformed connectsdk message") until this was fixed, independent of the
  receive-loop issue - this is why session `PlayState` visibility didn't work even in the brief
  windows where the connection happened to still be alive.

### macOS-specific testing gotchas (irrelevant to real deployment, but costly if hit again)

- **`/System/Restart` (the REST API and Dashboard "Restart" button) is an in-process soft restart
  on this platform/build, not a real process restart.** The `jellyfin` OS process keeps the same
  PID across it. This matters enormously for plugin development: swapping the plugin `.dll` in the
  filesystem and hitting "Restart" does *not* replace already-instantiated long-lived objects like
  an existing `ChromecastSessionController` for an already-known device - `ISessionManager`'s
  session list is not cleared by a soft restart, so an old session just gets `UpdateReceiver`
  called on it forever, keeping the code and captured state from whenever it was first created.
  This produced a very confusing multi-hour debugging detour that looked like a mysterious silent
  hang with no explanation, when the actual code was fine and just wasn't running. **To actually
  test a new build, kill the real OS process and relaunch the app - don't rely on `/System/Restart`:**
  ```bash
  CURPID=$(ps aux | grep "jellyfin --webdir" | grep -v grep | awk '{print $2}')
  kill "$CURPID"   # if this leaves an orphaned "Jellyfin Server" wrapper process, `pkill -f Jellyfin` instead
  open -a "/Applications/Jellyfin.app"
  ```
- Chromecast **discovery** specifically (mDNS/Zeroconf, and even a bare `TcpClient` connect) does
  *not* work from an ad-hoc-signed standalone `dotnet run`/`dotnet build` console binary on this
  Mac, even though native tools (`dns-sd`) and - critically - **the real, properly-installed
  `Jellyfin.app` process itself** can reach the same devices without issue. If you need a
  standalone repro outside the actual plugin, this will waste your time; it did here (a long
  detour through macOS Local Network/TCC permissions and Info.plist `NSBonjourServices` theories
  that were ultimately irrelevant - the real Jellyfin server was never actually affected). Test
  inside the real plugin/server instead of a scratch console app.
- Binary string-searching a compiled `.dll` to verify what code shipped (`strings -a`, or a raw
  UTF-16LE decode) is **not reliable** for confirming build content one way or the other on this
  toolchain/version - several genuinely-present, plainly-literal strings didn't turn up under
  either method for reasons never fully explained (not an encoding issue - a proper UTF-16LE
  decode was tried too). Use a real behavioral signal instead - a raw `File.AppendAllText` probe
  actually invoked at runtime (as a last resort; remove it once done) is far more trustworthy than
  inspecting the assembly's bytes.
- Also worth knowing: `dotnet build-server shutdown` exists and stops the persistent Roslyn/MSBuild
  compiler server process, in case of *actual* stale-incremental-build suspicions (this was tried
  during the same debugging detour above; it turned out not to be the cause that time, but is a
  reasonable thing to reach for if a rebuild seems to not be taking effect).

### An API key was used for local testing - do not commit it

An API key for the local test instance (`http://192.168.2.14:8096`) was used during this session
for diagnostics and for driving test casts via the REST API directly. It is not stored in this
repo and must never be committed - treat any such key as a local secret only.

### RESOLVED: status broadcasts silently failed to parse (dashless Guid format)

Found via real-world testing from the actual iOS app (not just direct REST API calls): the user
reported (a) the "Play On" remote-control screen showed playback controls that worked (play,
pause, volume) but no title/artwork for what was casting, and (b) seeking always reset to 0:00
instead of landing on the target position, and the skip buttons did nothing.

Root cause for (a): **every single incoming connectsdk status broadcast was silently failing to
deserialize**, logged only at Debug level ("Could not parse playback status") so invisible by
default. `System.Text.Json`'s built-in `Guid` converter only accepts the canonical dashed format -
the receiver's own reporting writes item ids in Jellyfin's dashless "N" format (e.g.
`"b565cf7176b943ceb165fece9b26181f"`), which it rejects outright, unlike the more permissive
`Guid.Parse(string)`. Added `FlexibleGuidConverter` (delegates to `Guid.Parse`) and
`JsonStringEnumConverter` (needed for `"PlayMethod":"Transcode"`-style string enums, the next
thing that would have failed) to `ApiJsonOptions`. This session's own `OnPlaybackStart`/`Progress`
had never successfully fired even once before this fix - `NowPlayingItem`/`PlayState` stayed
empty on *this* session the entire time, even though the receiver's own separate,
directly-authenticated session (see "two sessions per cast" below) kept reporting real state
correctly under its own identity throughout. Confirmed fixed: casting now populates
`NowPlayingItem`/`PlayState` on this plugin's own session correctly.

(b) turned out to be the *same* bug, not a separate one: `SendPlaystateCommand`'s `Seek` case
was always correctly implemented, but the whole session's state was invisible/untrusted before
this fix, and earlier ad-hoc curl testing had also been unknowingly hitting a second, dead/stale
session for the same device (see below) rather than a real seek failure. Confirmed fixed against
real hardware post-fix: seeking a ~592s video to 3:00 landed correctly at 3:00, not 0:00. The skip
forward/back buttons route through the same `Seek` command, so should be fixed too, though not yet
explicitly re-tested with real button presses (only via direct `SeekPositionTicks` API calls).

### Two Jellyfin sessions exist per cast (not a bug - documented for context)

Every cast currently creates **two** separate Jellyfin sessions for the same physical device:
1. This plugin's own synthetic `SessionInfo` (`DeviceId: chromecast-<hash>`,
   `SupportsMediaControl: true`) - what shows up in the "Play On" cast menu and receives
   Play/Playstate commands.
2. The receiver's **own** session, created automatically the moment it authenticates with the
   token this plugin mints for it (`DeviceId: base64(receiverName)` - confirmed:
   `JellyfinApi.setServerInfo` in jellyfin-chromecast's own source sets
   `this.deviceId = btoa(receiverName)` when a `receiverName` is provided, which this plugin
   always does). This session is not attached to any `ISessionController` and doesn't support
   media control (`SupportsMediaControl: false`) - it exists purely because the receiver is a
   real, independently-authenticated Jellyfin client making its own API calls (which is
   deliberate - see "The actual design" above for why).

Architecturally inherent, not a bug to fix outright - Chrome's own official casting flow has
exactly the same duality (the receiver has always created its own session there too), it's just
invisible normally because Chrome's cast icon never relied on Jellyfin's own session list at all.
Both sessions now correctly show live, matching `NowPlayingItem`/`PlayState` after the parsing fix
above (confirmed side by side in the `/Sessions` API during testing).

### RESOLVED: "pick up an in-progress cast from a second client" didn't work

This was the same root cause as the parsing bug above, confirmed by a real multi-device test: cast
something from the phone, confirm via `/Sessions` that this plugin's own session (`#1` above) has
correct live state, then open the Mac's Jellyfin app and select the same Chromecast - **it now
correctly shows the remote-control screen with the in-progress item already loaded**, instead of
prompting to start something new. Before the parsing fix, session #1 (the one any client actually
queries/joins) had no live state to show at all, which looked indistinguishable from "nothing is
playing here" to a client trying to join. No code changes were needed beyond the parsing fix
already committed.

### RESOLVED: adding to the queue crashed the whole stream

`SendPlayCommandCoreAsync` always launched a fresh receiver app instance and sent "PlayNow"
regardless of what `PlayRequest.PlayCommand` actually asked for - so `PlayNext`/`PlayLast` (how
Jellyfin represents "add to queue") relaunched and restarted the whole session exactly like a
brand new cast, destroying whatever was already playing. Fixed: `PlayNext`/`PlayLast` now go
through a new `SendQueueCommandAsync` that reuses the existing connection/app instance (no
relaunch) and sends the matching `"PlayNext"`/`"PlayLast"` receiver command, only when something
is already actively casting (otherwise logs a warning and no-ops). Confirmed by testing: adding an
item to the queue while something else plays no longer interrupts playback.

### RESOLVED: the receiver's "ready to cast" screen stopped appearing

The receiver only shows its own branded waiting/idle screen
(`DocumentManager.setAppStatus(Waiting)` in its source) in response to an explicit `"Identify"`
command - this plugin never sent one, so a fresh launch went straight from blank to loading media
with no visible "connected" moment. This wasn't a real regression from earlier working behavior;
what the user recalled seeing was residual receiver state left over from a *previous* test's
natural idle transition during the heavy back-to-back testing earlier in this session - once the
device was rebooted to a clean state, the gap became visible. Fixed: `"Identify"` is now sent
right after launch, before `"PlayNow"`. Confirmed by testing: the ready screen now flashes briefly
before playback starts.

### Investigated, not fixable from this plugin: "(Google Cast Unsupported)" text in the cast menu

Confirmed via jellyfin-web's own source (`src/components/playback/playerSelectionMenu.js`): this
text is shown whenever `pluginManager.plugins` (a purely client-side JS registry) has no entry
with `id === 'chromecast'` - which is the *built-in*, Chrome-only `chromecastPlayer` JS plugin
(`src/plugins/chromecastPlayer/plugin.js`, `this.id = 'chromecast'`), which only ever registers
itself when `window.chrome.cast` (Google's own Cast Sender SDK) is present. This check is
completely independent of whether any actual cast targets are available - it will show this text
in Safari/WKWebView (and therefore the iOS/macOS apps) regardless of what this plugin does
(**corrected 2026-12-23: a plugin can change it, by injecting a script into the web client's
index.html - see "0.1.9.0" below**),
because there is no bridge for a server-side C# plugin to register anything in that client-side
registry. A real fix would mean patching jellyfin-web itself (e.g. changing that condition to also
check for available cast-type targets) and rebuilding/distributing a patched jellyfin-web - a
legitimately separate project, out of scope here. Purely cosmetic otherwise: casting itself is
unaffected.

### RESOLVED: NextTrack broke playback entirely instead of advancing to the queued item

Found immediately while re-testing queue navigation after the queue-add fix above: cast an item,
add a second via `PlayLast`, send `NextTrack` - it correctly advanced server-side (session state
showed the new item) but playback actually **stopped** on the device, with the receiver
broadcasting an empty `"connectionerror"`.

Root cause: `OnConnectSdkStatusReceived`'s `"playbackstop"` case unconditionally called
`RevokeAccessTokenAsync()`. A `"playbackstop"` broadcast fires for the *current item* stopping -
which also happens for a perfectly normal mid-queue transition (item N finishing right before item
N+1 starts), not only when the whole cast session ends. Revoking the token there killed it between
queue items; the receiver's own follow-up API call for the next item then failed with "Invalid
token" (confirmed in the server log), and the receiver gave up instead of advancing. Fixed by
removing that revocation call - token revocation now only happens on an explicit user Stop
command, a CastV2 disconnect, or this controller being disposed. Confirmed fixed: `NextTrack` now
correctly advances to and plays the queued item.

### RESOLVED: subtitles never worked after the very first cast

**Confirmed working on real hardware** (Eettafel TV, test instance, user watched the subtitle text
on screen) after fixing *three* independent problems - the first attempt below (forwarding
`SetSubtitleStreamIndex`) was real but not sufficient; see "What actually fixed it" at the end.

Reported after real-world testing on the user's **main** server post-0.1.0.0: subtitles worked
exactly once and never again, across many format/codec/container combinations. An attached ffmpeg
transcode log was the first clue but turned out to be a red herring in itself - `-map -0:s` (no
subtitle stream mapped into the HLS output) and `subtitle:0KiB` in the muxer summary are **correct,
expected** behavior for this item's subtitle: an external `.srt` (`IsTextSubtitleStream: true`,
`IsExternal: true`). Jellyfin never burns text subtitles into the transcoded video - it converts
them to WebVTT on demand and the *client* (here, the receiver) side-loads them separately. So the
right place to look was never ffmpeg; it was whether the receiver ever requests/attaches that VTT
sidecar at all.

Cloned `jellyfin/jellyfin-chromecast` fresh to read the actual current receiver source (not just
rely on the summary in "The actual design" above) and traced the full subtitle path:
`PlayRequest.subtitleStreamIndex` → receiver's `getPlaybackInfo(..., subtitleStreamIndex, ...)` →
server's `PlaybackInfo` response negotiates that specific stream's `DeliveryMethod`/`DeliveryUrl` →
`createStreamInfo` (`helpers.ts`) builds a CAF `Track` from it → attached as a text track on load.
That confirmed the *initial* PlayNow subtitle selection genuinely depends on whatever
`SubtitleStreamIndex` the casting client happens to put in its original `PlayRequest` (client
behavior this plugin has no control over, same as DLNA PlayTo) - but also surfaced a real,
plugin-side bug for *changing* the subtitle (or audio) track after a cast has already started,
which is presumably what "tried lots of different formats/combinations" actually was in practice
(switching tracks from the remote-control UI, not re-encoding the file):

`ChromecastSessionController.SendGeneralCommand` never had a case for
`GeneralCommandType.SetSubtitleStreamIndex`/`SetAudioStreamIndex` - both fell through to the
`default: return Task.CompletedTask` branch and were silently dropped. Every Jellyfin sender
(confirmed against jellyfin-web's `sessionPlayer/plugin.js`) sends these as a `GeneralCommand` with
`Arguments["Index"]`, exactly like the already-handled `SetVolume`/`Arguments["Volume"]` - and the
receiver's own `CommandHandler` does support `SetAudioStreamIndex`/`SetSubtitleStreamIndex`
(`commandHandler.ts`), but expects the options payload shaped as `{ index: <int> }` (its
`SetIndexRequest` type) - lowercase, and *not* the PascalCase-that-gets-camelCased convention the
rest of this protocol uses for `PlayNowOptions`. Fixed: `SendGeneralCommand` now forwards both as
the matching receiver command via the existing `SendReceiverCommandAsync` helper, with a new
`SetIndexOptions` DTO (`Cast/ConnectSdkMessages.cs`, explicit `[JsonPropertyName("index")]`) for
that payload shape. (Later confirmed live: `{"index":-1}` / `{"index":0}` flip the receiver's
reported `SubtitleStreamIndex` within a second.)

**What actually fixed it** - found by live testing with HTTP request logging turned on
(temporary `config/logging.json` overriding `Microsoft.AspNetCore.Hosting.Diagnostics` to
`Information` logs every request with its status, which is how "did the Chromecast ever fetch the
`.vtt`?" became answerable) and by replaying the receiver's own `PlaybackInfo` call with the device
profile it reported (visible under the receiver's own session's `Capabilities.DeviceProfile` in
`/Sessions`):

1. **The session never advertised track-selection support.** `ChromecastDiscoveryManager`
   reported only volume/mute `SupportedCommands`. jellyfin-web's item details page
   (`apps/legacy/controllers/itemDetails/index.js` `renderTrackSelections`) hides the entire
   version/audio/subtitle block unless the active player's supported commands include
   `PlayMediaSource` - and for a remote session that list is literally the session's
   `Capabilities.SupportedCommands`. This is the "subtitle selector disappears when I connect to
   the Chromecast" symptom. Now also advertises `PlayMediaSource`, `SetAudioStreamIndex`,
   `SetSubtitleStreamIndex`.
2. **Jellyfin ignores a requested subtitle/audio index unless the media source is named too.**
   `MediaInfoHelper.SetDeviceSpecificData` (server v12.0) only copies `AudioStreamIndex`/
   `SubtitleStreamIndex` into the stream-builder options inside
   `if (string.Equals(mediaSourceId, mediaSource.Id, ...))`. Without a `MediaSourceId`, the
   requested index is silently dropped and the server uses the item's default/remembered selection
   - and with "Remember subtitle selections" on (the default), a cast that ended with subtitles
   reported off stores "off" for that item. That is the "worked exactly once, never again"
   mechanism: every later PlaybackInfo came back with `DefaultSubtitleStreamIndex: -1`, which the
   receiver treats as off, so it never even fetched the WebVTT file. It also produced the
   confusing `SubtitleMethod=Encode` with no `SubtitleStreamIndex` in the transcode URL (hence the
   `-map -0:s` in the user's ffmpeg log). Clients commonly send the indices without a media source
   id, so `BuildPlayNowOptions` now fills in the first item's first media source id
   (`ResolveMediaSourceId`) whenever an audio or subtitle index was requested - only then, so the
   server's own choice between multiple versions isn't overridden otherwise.
3. **The stable receiver (v1.3.1) can't load external subtitle files.** For `IsExternal`
   subtitles its `createStreamInfo` used the server's *relative* `DeliveryUrl`
   (`/Videos/.../Stream.vtt`) as the track URL without prefixing the server address, so the
   Chromecast resolved it against the receiver app's own host and never reached Jellyfin
   (confirmed: subtitle 0 selected, zero `.vtt` requests on the server). Fixed upstream in
   jellyfin-chromecast `6be49ae` (2026-09-22, "Correctly resolve subtitle URLs against server"),
   which is only on `master` → deployed as the **unstable** receiver (`6F511C87`); stable is built
   from tags. With `UseUnstableReceiver` on, the Chromecast fetched `Stream.vtt` (200, `text/vtt`)
   and the user saw the text on screen. Embedded (in-container) subtitles don't hit this bug.
   Revisit once upstream tags a release containing `6be49ae` - then stable is fine again.

Side notes from the same session: Jellyfin 12.0 rejects `?api_key=` query auth for API calls (use
the `Authorization: MediaBrowser Token="..."` header when testing with curl); and test-instance
discovery silently found 0 devices while a VPN tunnel (`utun`) was up - turning the VPN off fixed
it immediately.

### RESOLVED: 0.1.1.0 update stuck at "0.1.0.0 active", uninstall/disable throwing an error

Reported after the user tried to update from 0.1.0.0 to 0.1.1.0 on their main server: after
installing the update and restarting, the dashboard still showed 0.1.0.0 as active, and both
"Disable" and "Uninstall" failed with a bare "An error occurred while ..." with no further detail.

Root cause: **`Directory.Build.props`** (repo root, applies to every project in the solution,
including the vendored Sharpcaster) hardcodes `<Version>`/`<AssemblyVersion>`/`<FileVersion>` to
`0.1.0.0` - and publishing 0.1.1.0 only updated `manifest.json`/`build.yaml`/`README.md`, not this
file. Jellyfin's plugin manager identifies/tracks installed plugin versions by each plugin
assembly's own real `AssemblyVersion` (`BasePlugin.Version` reads `Assembly.GetName().Version`),
**not** by the version string in `manifest.json` or the release zip's filename - those only drive
what the *installer* downloads and which folder it extracts into
(`plugins/Chromecast_<manifest-version>/`). Since the 0.1.1.0 zip's DLL was - despite its filename
- still internally versioned 0.1.0.0 (confirmed by testing:
`dotnet build -getProperty:AssemblyVersion` on the 0.1.1.0 build genuinely printed `0.1.0.0`), the
install left two on-disk plugin folders (`Chromecast_0.1.0.0` and `Chromecast_0.1.1.0`) whose
assemblies both self-report as the *same* version, under the *same* plugin GUID. Jellyfin's plugin
manager cannot cleanly resolve "which installed copy is current" from that state, which matches
every symptom reported: the dashboard keeps showing the old version as active (it's reading the
assembly's real version, which never changed), and Disable/Uninstall throw instead of completing
because the operation can't unambiguously target one of the two conflicting copies.

This is a real, confirmed release-process bug, not something the user did wrong. Manual recovery
(communicated to the user directly, since it needs filesystem access to their server which isn't
available from here): stop the actual Jellyfin process (not just an in-app restart), delete every
`plugins/Chromecast_*` folder from its data directory, restart, then reinstall fresh from the
repository.

Fixed for future releases: bumped `Directory.Build.props` to `0.1.2.0` alongside this release, and
confirmed via `dotnet build -getProperty:Version -getProperty:AssemblyVersion -getProperty:FileVersion`
that it now actually flows into the build output. **`Directory.Build.props` is the single source of
truth for the assembly's real version and MUST be bumped on every release, in lockstep with
`manifest.json`/`build.yaml`/`README.md`'s version strings** - this file is easy to miss (it's not
next to the other release-metadata files, and nothing enforces the two staying in sync) and missing
it silently reproduces this exact bug. Worth revisiting: a small check/script that fails a release
if `Directory.Build.props`'s `<Version>` doesn't match `manifest.json`'s newest entry, since this
already slipped through once.

### RESOLVED: ~12 s from Play to video; no Jellyfin screen on connect; screen lingers after disconnect

Reported together by the user: connecting to the Chromecast in the Jellyfin UI didn't show the
receiver's "ready" screen (it only appeared after pressing Play), the media then took ~10 s to
start, and disconnecting stopped playback but left the Jellyfin screen on the TV until it
"automatically dismissed".

**What clients actually send (jellyfin-web source, `plugins/sessionPlayer/plugin.js`,
`components/playback/playerSelectionMenu.js`, `apps/modern/.../RemotePlayActiveMenu.tsx`):
nothing, on either connect or disconnect.** Selecting a remote session target just resolves
`sessionPlayer.tryPair()` locally and starts listening for session updates; disconnecting just
switches back to the local player. The only exception is `EndSession`: if a target advertises it,
Disconnect offers "end session on device?" and calls `player.endSession()` - but the session player
has no `endSession()`, so advertising it would throw and break Disconnect. **Do not advertise
`EndSession`.** So "show the ready screen the moment you connect" is impossible from a server
plugin; that part is a Jellyfin client limitation.

What *is* available: clients send `DisplayContent` (`{ItemId, ItemName, ItemType}`) whenever an
item page is opened while connected to a remote player that advertises it ("display mirroring",
`displayMirrorManager.ts`, on by default - `appSettings 'displaymirror' !== '0'`). The plugin now
advertises it and handles it (`DisplayContentAsync`): join-or-launch the receiver and forward the
receiver's own `DisplayContent` command (options `{ "ItemId": ... }`, PascalCase - its
`DisplayRequest` type), which shows that item on the TV while idle and is ignored while playing.

**Where the ~12 s went** (measured from the request log): ~2.5 s connect+launch, **~8.5 s of
`/Playback/BitrateTest` downloads** (the receiver's `getMaxBitrate()` measures bandwidth before its
first PlaybackInfo call - 15 requests up to 8-10 MB), ~1 s to first segment. The receiver caches
the measured bitrate for 10 minutes, and its first message also triggers
`reportDeviceCapabilities()` (which measures too) - but the plugin relaunched the receiver
(`joinExistingApplicationSession: false`) on every cast, throwing that state away. Fixes:
- `EnsureReceiverAppAsync` joins an already-running receiver instead of relaunching (and picks the
  transport id by our app id, not `Applications[0]`). `Identify` is only sent on a fresh launch.
- With DisplayContent, the launch and the bandwidth test happen while the user is on the item page.
  **Measured: Play → first video request ~1.0 s** (was ~12 s). Without a prior item-page view (e.g.
  pressing Play right after connecting) the first cast is still slow; later ones within 10 minutes
  are fast because the receiver stays up.
- `GetAccessTokenAsync` reuses the live minted token. `AuthenticateDirect` with the same device id
  logs out the previous token (seen as `Logging out access token` right before `Creating new
  access token`), which would kill a stream still running on the old token - e.g. a DisplayContent
  from browsing while something plays.

**Lingering screen:** this section assumed the receiver sets CAF's `disableIdleTimeout = true`
(`maincontroller.ts`) and so only exits when every sender disconnects. **Wrong for the published
receivers** (corrected 2026-12-13): it only does that in debug builds; stable/unstable close
themselves 5 minutes after going idle - see "Idle close" further down. What follows is still how
the plugin closes the receiver itself. Fixes:
- `Stop` now sends the receiver's `Stop`, then (in the background - Jellyfin holds the client's
  Stop HTTP request open until the controller returns, measured 2+ s) `CloseReceiverAppAsync`:
  wait 2 s so the receiver can report `/Sessions/Playing/Stopped` with its token, then
  `ReceiverChannel.StopApplication()` (5 s timeout - no built-in one), disconnect, revoke the token.
  A `_castGeneration` counter bumped by every cast/DisplayContent makes a pending close back off if
  a new cast arrives in those 2 s (verified: Stop then Play 0.5 s later keeps playing on the same
  receiver instance).
- Idle close in the keep-alive tick: if the receiver has reported no loaded item and no command
  arrived for 3 minutes (`IdleCloseAfter`), close it. This covers "browsed (DisplayContent), then
  disconnected" and "movie ended". `_receiverHasItem` is only cleared on positive evidence (a
  broadcast with an empty `ItemId`, or `playbackstop`) and reset to true on every launch, so an
  unexpected broadcast shape can never get a playing or paused movie closed.

Also found along the way: `PluginConfiguration.AccessTokenLifetimeMinutes` (the "safety net"
described under "Access tokens") is not read anywhere - there is no fallback expiry. And switching
`UseUnstableReceiver` while a cast is running made the next LAUNCH replace the app; the device then
closed our connection mid-request (`Client disconnected before receiving response`). That is a
plausible cause of the user's "stream breaks under rapid switching" report; joining instead of
relaunching removes the same-app variant of it, but it is not confirmed as the cause.

### RESOLVED: connect / stop / disconnect flow (supersedes "close on Stop" above)

The user's intended flow: connect → ready screen immediately; open an item → TV mirrors it; play;
Stop → back to the ready screen (receiver stays open); Disconnect → receiver closes. The earlier
"close the receiver 2 s after Stop / after 3 min idle" behavior was wrong for that and is gone.

**Clients do signal connect and disconnect, just not the target.** Captured from the real 12.0
web client by hooking `WebSocket.prototype.send` in a browser signed in via Quick Connect
(`POST /QuickConnect/Authorize?code=..&userId=..` with the admin API key - no password needed):
- Connect to a remote player: `{"MessageType":"SessionsStart","Data":"0,1000"}`. (The source asks
  for a `100,800` interval, but the bundled SDK falls back to its default - do not filter on it.)
- Disconnect: `{"MessageType":"SessionsStop"}`.
- Opening the **dashboard** sends the same `SessionsStart` *plus* `ScheduledTasksInfoStart` in the
  same instant; leaving sends `ScheduledTasksInfoStop` then `SessionsStop`.
- The SDK de-duplicates per message type, so a page that is both connected and on the dashboard
  sends one Start and one Stop in total.

`Session/RemoteControlListener.cs` is an `IWebSocketListener` (registered in
`PluginServiceRegistrator`; `WebSocketManager` takes `IEnumerable<IWebSocketListener>` from DI, so
plugin listeners see every inbound message with its connection's `AuthorizationInfo`). A
`SessionsStart` counts as a remote-player connect only if no `ScheduledTasksInfo` subscription is
active on that connection or arrives within 1.5 s; `SessionsStop` on a connection marked that way
is a disconnect. A closed socket (app backgrounded, phone locked) is not.

- **Connect** (`OpenReceiverOnConnect`, default on): the target is unknown, so
  `OnRemoteControlStartedAsync` opens the ready screen (`Identify`) on the Chromecast that user
  cast to last (`PluginConfiguration.LastCastTargets`, saved to the plugin XML so it survives
  restarts), or on the only active one. A wrong guess corrects itself: the first real command
  from that user to any Chromecast closes every other one still marked `_openedOnConnectFor` them.
  Measured: ready screen ~4.5 s after the click (1.5 s dashboard check + launch).
- **Stop**: only the receiver's `Stop`. It returns to its Waiting screen itself; the token stays
  valid because the receiver's backdrop rotation keeps using it.
- **Disconnect**: `OnRemoteControlEndedAsync` on every controller whose last controlling user (or
  connect-guess user) matches, unless another connection of that user is still remote-controlling:
  receiver `Stop`, 2 s for it to report, `StopApplication`, disconnect, revoke the token.
- **Fallback**: `IdleCloseAfter` is now 30 minutes with nothing loaded and no commands, for
  disconnects that are never seen (app killed).

Verified end to end by driving the real web UI against Eettafel TV (connect with no history → no
guess; item page → launch; play with subtitles; Stop → app stays, `rs=Jellyfin for Google Cast
Beta` in the device's mDNS record; Disconnect → closed, `rs=` empty; reconnect → ready screen;
dashboard open/leave → nothing). **Not yet tested:** the wrong-guess correction with two
Chromecasts actually in use, and the iOS app itself (same web client, so expected to match).
Testing tip: with the Browser pane hidden, jellyfin-web dialogs never finish closing because
their handlers wait for a CSS `animationend`; dispatch that event on `.dialog`/`.dialogContainer`
manually.

Also in this round:
- **The settings page never worked (since 0.1.0.0).** `configPage.html` had its `<script>` after
  the `data-role="page"` element; Jellyfin's dashboard only injects that element, so the script
  never ran - fields stayed empty and Save did nothing (confirmed: no plugin script in the DOM).
  The script now lives inside the page element. Verified in the real dashboard: values load, Save
  persists, `LastCastTargets` survives a save. The settings page also gained the session-limit
  note and the connect option, and lost the dead token-lifetime field.
- **Log noise**: SharpCaster's `ChromecastLocator` logs several Information lines per scan, every
  30 s. `VerboseGatedLogger<T>` now wraps the loggers handed to the locator, `ChromecastClient`
  and `ConnectSdkChannel`: routine output only appears when the plugin's "Verbose logging" setting
  is on (read per call, no restart), and Debug output is then written at Information so no
  `logging.json` edit is needed. That setting was previously wired to nothing.

### Usability round (2026-10-09): failure messages, device list, hide/rename, branding

- **Failed casts tell the user.** `NotifyUser` sends a toast (`ISessionManager.SendMessageCommand`
  with `TimeoutMs`, which jellyfin-web shows as a toast rather than a blocking alert) to the
  casting user's most recently active non-Chromecast session - the command doesn't say which
  device sent it. Used for: Chromecast unreachable, receiver didn't open, generic cast failure,
  receiver-reported playback error, and the session limit. Throttled to one per 10 s per
  Chromecast. The session-limit exception is **`MediaBrowser.Controller.Net.SecurityException`**,
  not `System.Security.SecurityException` (the first attempt caught the wrong one and fell
  through to the generic message). Verified in the web app with the user's limit set to 1.
- **Admin API** (`Api/ChromecastController.cs`, `[Authorize(Policy = Policies.RequiresElevation)]`
  from `MediaBrowser.Common.Api`): `GET /Chromecast/Devices` and
  `POST /Chromecast/Devices/{id}/Test`. Test shows the ready screen (`Identify`) and, if the
  receiver had to be opened for it, closes it after 15 s unless something else used it meanwhile.
  Controllers are found through `ISessionManager.Sessions`, so no extra DI registration is needed.
- **Hide / rename** (`PluginConfiguration.DeviceSettings`): a hidden Chromecast keeps its session
  and controller but `IsSessionActive` is false (read live from the config), so it drops out of
  every cast menu and still shows in the settings list. A custom name is written to
  `SessionInfo.DeviceName` on each discovery pass and immediately on `ConfigurationChanged`; the
  receiver keeps being addressed by its own name.
- **Settings page** lists the discovered Chromecasts (status, model, address, name field, hide
  box, Test button), built with `textContent` only, and keeps settings for devices that are not
  listed at the moment of saving.
- **Branding**: `assets/logo.jpg` (manifest `imageUrl`, shown in the plugin catalog) and
  `assets/banner.jpg` (README). Both made by the user.

All verified on the 12.2.0 test server against Eettafel TV.

### RESOLVED (2026-10-09): devices dropping out of the menu, rapid switching, "play from here", sessions

- **Chromecasts vanished from the cast menu for minutes.** `ChromecastLocator.FindReceiversAsync`
  listens 400 ms and stops as soon as *any* device answered ("completed early at check 1"), so
  with two Chromecasts the slower one is regularly missed. The manager now passes 3 s for every
  stage - but that alone is not enough: even then 2-3 of 10 scans saw only one device (mDNS
  answers do get lost). The real fix is in `SweepStaleDevices`: before a device is marked stale it
  must also fail a direct TCP connect to its cast port (2 s) and have no open receiver. Verified
  with `DeviceStaleAfterSeconds` at its 30 s minimum: scans missed a device twice, nothing was
  dropped. The stale log line is now written once per transition instead of on every sweep.
- **Rapid switching ended on the wrong video.** The receiver handles each `PlayNow`
  independently and awaits its own PlaybackInfo call before loading, so when requests arrive close
  together the stream that becomes ready last wins, not the last one requested (10 casts 2 s
  apart ended on the 9th, a slow-starting transcode). `SendPlayCommandCoreAsync` now keeps one
  `PlayNow` in flight: a newer request is parked in `_pendingPlay` (only the newest is kept) until
  the receiver broadcasts the item it was asked to load, reports an error, or 15 s pass
  (`OnReceiverReported`, also polled from the keep-alive tick). Stop and connection loss clear
  both. Verified: 10 casts at 2 s, 8 at 0.5 s (4 actually sent) and 6 at 4 s all ended on the last
  request, with no relaunches, disconnects or errors. Together with joining instead of relaunching
  the receiver, this is the likely fix for the user's original "streams break when switching
  intensively" report; not yet confirmed by them.
- **"Play from here"** always started at the first item: `PlayRequest.StartIndex` is now forwarded
  as `startIndex`, and the media-source fill-in uses that item.
- **One user session per cast instead of two.** The token is minted as client `Chromecast` with
  device id `btoa(receiverName)` (Latin-1 base64, `GetReceiverDeviceId`) - the identity the
  receiver reports itself - so Jellyfin's session key (client, device id, user) is the same for
  the token and the receiver. `/Sessions` now shows the plugin's menu entry (no user) plus one
  session for the casting user.
- **Upstream receiver**: latest tag is still v1.3.1 (2026-09-20), which lacks the external
  subtitle fix `6be49ae`, so `UseUnstableReceiver` stays on by default (until 0.1.7.2, see "Still open").

### RESOLVED (2026-10-09, after 0.1.5.0): stale "online" state, lost first connect, details screen, transfer

The user's test report on 0.1.5.0 (subtitle sync after seek, quiet logs, test/hide/rename all
confirmed working) plus four problems:

- **An unplugged Chromecast stayed "online"** in the settings list and cast menu, inconsistently.
  Nothing was wrong with renamed devices as such; the list simply showed discovery's view, which
  only changed after the 120 s stale timeout plus up to 60 s of sweep interval, and a device with
  the receiver "open" was exempt altogether. Now: `GET /Chromecast/Devices` probes every device's
  cast port live (2 s, in parallel), so the list is right when it is opened; each discovery scan
  probes devices it did not see and drops one after two silent scans in a row (~1 minute,
  `CheckUnseenDevicesAsync`); `OnUnreachable` also discards the dead connection.
- **No ready screen on the first connect after the Chromecast was restarted.** The plugin still
  believed the receiver was open (`_appTransportId` set, connection dead), so
  `OnRemoteControlStartedAsync` returned early; the next command went into a dead TCP connection,
  where a send does not fail - it vanishes. Three guards: `EnsureAliveAsync` (a status request with
  a 2.5 s timeout) runs before connect-open, DisplayContent, PlayNow and Test, and also clears
  `_appTransportId` when the connection is fine but the receiver is no longer in the device's app
  list; the keep-alive tick has a 4 s timeout and declares the connection lost after two silent
  ticks (SharpCaster requests never time out by themselves); `HandleConnectionLost` centralizes the
  cleanup. Verified by closing the receiver from outside with a standalone CastV2 script (the
  plugin logged the disconnect at once, the device list showed "online, receiver closed", the next
  DisplayContent relaunched). **Not verified: real power loss** - that needs the user to unplug.
  Testing note: on this Mac only Apple-signed binaries reach LAN devices; `/usr/bin/python3` works
  for such scripts, Homebrew's Python gets "No route to host".
- **The TV stayed on the last item's details while browsing.** Leaving an item page is invisible:
  the client sends nothing to the target, and going back to the home screen made no HTTP requests
  at all (cached view; checked with request logging), so observing requests would not work either.
  The receiver now gets `Identify` (ready screen) from the keep-alive tick once details have been
  up for 30 s (`DetailsScreenTime`) with nothing loaded. Verified: details at :31, ready at :05.
- **A cast transferred from the app's player stopped when the player was closed.** jellyfin-web
  keeps its player page open as the remote control after a transfer and sends `Stop` when that
  page is hidden (`apps/legacy/controllers/playback/video/index.js`, `onViewHideStopPlayback`) -
  byte-for-byte the same as a deliberate Stop. A transfer is recognized as a PlayNow with a start
  position for an item that the same user is playing, or stopped playing within 15 s, in a
  non-Chromecast session (`IsTransferFromLocalPlayer`; `RemoteControlListener` records
  `ISessionManager.PlaybackStopped`). After one, the first Stop is ignored (`_ignoreNextStop`);
  the guard is dropped by a DisplayContent (the user navigated, so the player page is closed), a
  playback stop reported by the receiver, or connection loss. Verified by replaying the web
  client's calls: transfer recognized, first Stop ignored and playback continued, second Stop
  stopped it. Not yet confirmed with the real iOS app.
- `VerboseGatedLogger` no longer promotes Trace (every heartbeat and raw frame); only Debug.

### 0.1.6.0 (2026-10-09): timeouts everywhere, tests, skip-speed-test setting

- **Timeouts on every call to the device** (`Cast/CastTimeout.cs`, `WithTimeoutAsync`): connect
  (8 s, abandoning the half-open client), every connectsdk send, volume/mute and
  `StopApplication` (5 s each). A timeout on volume now also discards the connection
  (`HandleConnectionLost`). Before this only launch, keep-alive and the liveness check were covered.
- **Unit tests** (`tests/Jellyfin.Plugin.Chromecast.Tests`, xunit, 54 tests; run with
  `dotnet test tests/Jellyfin.Plugin.Chromecast.Tests`). To make the trickiest logic testable
  without a server it was extracted, unchanged in behavior, into two dependency-free classes:
  `Session/RemoteSubscriptions.cs` (connect/disconnect vs. dashboard, from WebSocket subscription
  messages) and `Session/PlayRequestGate.cs` (one PlayNow in flight, newest waiting one kept).
  Also covered: the JSON the receiver reads (envelope and option casing, `startIndex`,
  `maxBitrate`), media-source fill-in, start index, the `btoa` device id (checked against the id
  the real receiver reported), `CastTimeout`, `FlexibleGuidConverter`, `VerboseGatedLogger`.
  The plugin exposes internals to the test assembly (`InternalsVisibleTo` in the `.csproj`). The
  test project references Jellyfin.Controller/Model *with* runtime assets (the plugin excludes
  them). A deliberately broken gate failed 8 tests, so they do bite. `.github/workflows/tests.yml`
  runs them on push/PR and `release.yml` runs them before building. Device behavior is still
  verified by hand on real hardware - re-run the live checks after touching the controller.
- **Skip the receiver's speed test** (`SkipSpeedTest`, off by default, with
  `StreamingBitrateMbps`, default 20): when on, every envelope carries `maxBitrate` (bits/s), which
  the receiver stores as `window.MaxBitrate` and uses instead of measuring. Measured from a cold
  receiver: 9.6 s to the first video request with 12 `/Playback/BitrateTest` downloads, vs 5.3 s
  with none and `VideoBitrate=19871791` in the stream URL. Turning it off again only takes effect
  for a receiver instance that never received a value (i.e. after the receiver is next closed).
- The settings page explains both, and the discovery interval now says to raise it if the server
  or network feels slower.

### RESOLVED (2026-12-10, 0.1.7.0): non-admin users were disconnected the moment they cast

Reported from the macOS app with a non-admin account: after casting, no remote bar appeared and
the app dropped its connection to the Chromecast while playback went on; reconnecting failed
until the server was restarted; nothing in the logs. **Every earlier test used the admin
account**, so this had never worked for non-admins - it was not a regression (the server filter
below is the same in 12.0 through 12.4).

Cause (server source, `Jellyfin.Api/WebSocketListeners/SessionInfoWebSocketListener.cs`): the
live `Sessions` WebSocket feed a client subscribes to while connected to a remote player only
contains, for a non-admin, sessions where `UserId == user || ContainsUser(user)`. The plugin's
Chromecast sessions have no user. jellyfin-web's session player switches back to the local
player as soon as an update arrives without its target. The feed only sends on events
(`BasePeriodicWebSocketListener.Start` sends nothing by itself), so connecting looked fine until
the first event - playback start right after casting, or within a second when reconnecting while
something plays. A server restart "helped" only because nothing was playing any more. The REST
`GET /Sessions?ControllableByUserId=` (the cast menu) is a different filter
(`UserId.IsEmpty() || ContainsUser`), which is why the Chromecasts were listed at all.

Fix: the casting user is added to the Chromecast session's **AdditionalUsers**
(`ISessionManager.AddAdditionalUser`, via `ChromecastSessionController.AddViewer`) - on every
command from that user, and for non-admins already on their `SessionsStart` (to every
Chromecast, since the target is unknown; non-admins can't open the dashboard, so their
`SessionsStart` is always a remote-player connect). Removed again on a confirmed disconnect
(`RemoveViewer`). The session's primary `UserId` stays empty, so it still shows in everyone's
cast menu, and `SessionManager.GetUsers` returns no users for a session without a primary user,
so additional users get **no watch history** from the plugin's playback reports (verified: one
cast = PlayCount +1, from the receiver's own session). Side effect handled: an additional user's
session also receives that user's general messages (e.g. `UserDataChanged`), so only
Play/Playstate/GeneralCommand count as activity now.

Also fixed in the same round:
- Receiver commands for queue/playstate/track changes were sent with `_session.UserId`
  (always empty) as the envelope's `userId`; now the token's user.
- **Play pressed right after connecting** (within the 1.5 s dashboard check) made the connect
  handler and the cast both LAUNCH the receiver at once, and the ready screen (`Identify`) was
  sent after the cast had started; it also marked the receiver "opened on a guess", so a command
  to another Chromecast could have closed it. Launches are now serialized (`_launchLock`), and
  `OnRemoteControlStartedAsync` backs off if a command arrived up to 5 s before it or while it
  ran (`_lastCommandTicks`).

Verified on the 12.4 test server as a non-admin user (`test`) in the web client: cast with the bar
staying up and 38+ live updates containing the Chromecast; pause; page reload and reconnect while
playing; Disconnect (user removed from both Chromecasts, receiver closed); Play 0.3 s after
connecting (one launch, no ready screen). Not yet confirmed in the macOS app itself.

Environment notes: this Mac now has only the .NET 11 runtime, so local test runs need
`DOTNET_ROLL_FORWARD=Major dotnet test tests/Jellyfin.Plugin.Chromecast.Tests` (CI uses .NET 10).
A VPN on the Mac (default route via `utun`) again made discovery find nothing.
**Test as a non-admin too** - the test server has a non-admin user `test` for that.

### RESOLVED (2026-12-10, 0.1.7.1): the next episode switched back to the first subtitle track

Reported: a show with a forced and a full subtitle track (forced first); the user picked the
full one, and every next episode started with the forced one. Receiver source
(`playbackManager.ts` `playNextItem`/`playPreviousItem`): moving on in its own queue (end of an
item, NextTrack, PreviousTrack) calls `playItem({ items: [] })`, i.e. PlaybackInfo **without any
track choice**, so the server's default applies (here the forced track, flagged default). The
plugin cannot pass options for queued items. jellyfin-web's own player carries the previous
item's tracks over ("set audio and subtitle tracks based on previous item").

Fix: `ChromecastSessionController.OnTracksReported` follows the audio/subtitle indices in the
receiver's progress reports; when the reported item changes *without* a PlayNow for it
(`_explicitStartItemId`), `TrackCarryOver` (pure, unit-tested) picks the matching tracks in the
new item from the previous item's (language must match; then forced, hearing impaired, title,
codec, position) and the plugin sends `SetSubtitleStreamIndex`, then `SetAudioStreamIndex`
(an audio change reloads the stream and takes the current subtitle along, hence that order) if
they differ from what the receiver picked. Subtitles off (-1) stay off. Streams come from the
library item's media source (`GetMediaSources(false)`).

Found while testing: when an item ends the receiver clears its track state and still sends a
last report for that item without indices - so null indices never overwrite known ones.
For text subtitles the receiver loads every External track as a side-loaded VTT at load
time, so the switch is instant (no stream reload); it shows within ~1-2 s of the episode start.

Verified on the 12.4 test server with a purpose-made "Subtitle Test Show (2026)" (library "Test
Shows", `~/Movies/JellyfinShows`, three 40 s episodes, track 2 "English (Forced)" default+forced,
track 3 "English (Full)"): NextTrack and a natural episode end both moved from forced (2) to full
(3) within a second; an explicit PlayNow with track 2 kept 2. Note when testing: Jellyfin
remembers the last subtitle per item ("Remember subtitle selections"), so a replayed episode can
start on the right track by itself - use an episode that was never played. Also note: the test
server auto-installs new releases (scheduled "Update Plugins" task), which renames the plugin
folder to `Chromecast_<new version>` - copy test builds into whatever `plugins/Chromecast_*`
folder exists, and check the "Loaded plugin" log line.

### RESOLVED (2026-12-12): subtitles appeared 1-2 minutes after the video started

Reported from the main server (0.1.7.1, unstable receiver): when casting an episode, its
subtitles only appeared after 1-2 minutes, with no user action; the user suspected the
transcode finishing. The actual cause is subtitle **extraction** (server source v12.4,
`SubtitleEncoder.GetReadableFile` → `ExtractAllExtractableSubtitles`): the receiver side-loads every text
subtitle as `/Subtitles/{index}/0/Stream.vtt` (delivery method `External`, also for embedded
subtitles), and for a subtitle *inside* the video file the server's first such request runs
ffmpeg over the **whole file** (`-i file -map 0:N -an -vn -c:s copy ... -flush_packets 1`) to
extract all its text subtitles, and only answers when that is done. The result is cached in
`data/subtitles/<xx>/<media source id>/<index>.srt` (+ `.meta`), so a replay is instant. On the test Mac (SSD,
file in page cache) a 6 GB MKV took 0.7 s; on a hard disk or NAS a large file takes a minute or
more - and the log lines (`SubtitleEncoder: ... ffmpeg ...` / `ffmpeg subtitle extraction completed
for ...`) look like a transcode finishing. External `.srt` files are only converted (instant).
Jellyfin has no option to extract ahead of time; turning off `EnableSubtitleExtraction` makes it
burn embedded subtitles in instead (instant, but a full video transcode).

Fix (`Session/SubtitlePrefetcher.cs`): the plugin calls `ISubtitleEncoder.ExtractAllExtractableSubtitles`
itself, earlier. The server locks extraction per output file and re-checks its cache after the
lock, so the receiver's request waits for the running extraction instead of starting over.
One extraction at a time; only for items with an embedded text subtitle that supports external
delivery (`NeedsExtraction`), only for local files, only with extraction enabled.
- **PlayNow**: for the start item, before connecting (measured: extraction started 0.2 s after
  the request; the receiver asked for the `.vtt` 6-18 s later). For a slow extraction this only
  shortens the wait by that much.
- **DisplayContent** (item page opened while connected, nothing playing): after the page has been
  open 2 s; cancelled when another item page is opened, kept when the item is played. A cancel
  mid-run makes the server log two warnings ("Deleting extracted subtitle due to failure",
  "Unable to get streams"); the plugin logs "Stopped preparing the subtitles of ..." before them.
- **Next item in the queue**: 20 s after the current item is reported (so it doesn't compete with
  the current item's start). The queue is the plugin's own guess (`PlayQueue`: PlayNow order,
  PlayNext after the current item, PlayLast at the end); the receiver keeps the real one.

Found while testing - two bugs in the 0.1.7.1 track carry-over:
- The receiver reports the next item as soon as it has its PlaybackInfo, several seconds before
  the player has loaded it (6 s for a large remux). A `SetSubtitleStreamIndex` in that window is
  accepted and reported back as active, but there is no track yet, so nothing shows. The carry-over
  now waits for the item's `playbackstart` (`_startedItemId`).
- When the server picks **no** subtitle for the next item (none remembered, none default/forced),
  `DefaultSubtitleStreamIndex` is null and the receiver's `createStreamInfo` creates **no** subtitle
  tracks at all, so switching one on in place can never work (`setTextTrack` finds no track, but
  the state is set). The carry-over then follows up with `SetAudioStreamIndex` for the same audio
  track, which reloads the stream (`changeStream` keeps the subtitle state) with that subtitle -
  measured ~10 s of rebuffering at the episode start for a large remux. Only a fallback now:
- **Normal path**: together with the next-item extraction, `RememberTracksForNextItem` stores the
  picked tracks as the next item's remembered selection (`UserItemData.SubtitleStreamIndex`/
  `AudioStreamIndex` of the token's user - what Jellyfin itself saves during playback;
  `MediaSourceManager.SetDefaultSubtitleStreamIndex` uses it when the user has "remember
  selections" on, the default). The receiver's PlaybackInfo for the next item then already returns
  that track: loaded with it active, `.vtt` fetched at load, no switching, no reload.

Verified on the 12.4 test server with "Embedded Subs Show (2026)" (library "Test Shows", embedded
non-default English SubRip; E1-E2 6 GB / 10 min, E3-E6 1.8 GB / 3 min): PlayNow → extraction before
the receiver's request (answered in 22 ms); next episode via the fallback (E3→E4: `.vtt` fetched
after the reload); next episode via remembered tracks (E5→E6: started on track 2, `.vtt` at load,
no carry command); DisplayContent → extraction after 2 s; opening E1 then E2 within 1 s → only E2.
**Not verified**: the actual time saved on slow storage (the test Mac's SSD extracts too fast to
see a delay), and a cancel mid-extraction.

The user's main server (context for anything that reads whole files): media lives on **Proton
Drive, mounted with rclone** (cache on a SATA SSD), transcoded on the CPU (i5-8500T). So an
extraction is effectively a download of the whole file, and it finishes around when the
transcode (which also reads ahead through the file) does - which is why the user saw the
subtitles appear "~2 s after the transcode finished". It also means the item-page prefetch
downloads the file when a page stays open 2 s; if that turns out to be a problem, make it a
setting. Released as 0.1.7.3.

### Investigated, fixed by server config (not this plugin): subtitles drift after seeking

Reported: subtitles are in sync when playback just runs, but lag after seeking. Reproduced
without a Chromecast by replaying the receiver's HLS requests (master/main playlist, then a segment
~5 minutes in, which is what a seek fetches) against a purpose-made fixture: 12 minutes of video
with the running time burned in, keyframes every ~10.4 s, AC3 5.1 audio (forces a remux: video
copied, audio transcoded - the same path as the user's ffmpeg log) and an `.srt` with a timestamp
cue every 2 s ("Chromecast Seek Test (2026)" MKV and "... MP4 (2026)" in the test library).

- **MKV**: Jellyfin reads keyframes from the Matroska cues on demand, the playlist follows them,
  and after the seek the segment's video starts exactly at its playlist position (302.083 s).
- **MP4 (like the user's movie)**: no keyframe data, so Jellyfin uses a fixed 6 s grid; with the
  video stream-copied, ffmpeg can only cut at keyframes, so after the seek "segment 50 @ 300.0 s"
  actually started its video at **291.7 s** (audio 300.5 s). Picture/sound drift from the timeline
  the player (and therefore the subtitles) follows, by up to a keyframe interval.

Mechanism (server v12.0 source): `DynamicHlsPlaylistGenerator` only uses keyframe data when the
file's extension is in `EncodingOptions.AllowOnDemandMetadataBasedKeyframeExtractionForExtensions`
(default `["mkv"]`, not exposed in the dashboard UI - `config/encoding.xml` only), and on demand it
only runs *metadata-based* extractors (Matroska). Its `CacheDecorator` does read stored keyframe
data first, which the **"Keyframe Extractor" scheduled task** (ffprobe-based, covers MP4) writes -
but that task has no default trigger. Fix, verified on the test server: add `mp4` (and `m4v`,
`mov`) to that list, run the Keyframe Extractor task, then the MP4 playlist follows the real
keyframes and the post-seek segment starts exactly at its playlist position. Give the task a
schedule so newly added media gets keyframe data too. Not yet confirmed visually on the TV.

Side finding: the **stable** receiver's device profile lists H.264 as five separate `CodecProfile`
entries each requiring one `VideoProfile` ("high 10", "high", "main", ...). Jellyfin applies every
matching codec profile, so every H.264 file fails with `VideoProfileNotSupported` and is fully
transcoded. The unstable receiver direct-streams H.264 (seen with Caminandes) - another reason for
the unstable default (stable v1.3.2 no longer has this problem).

### RESOLVED (2026-12-13): the receiver closed after ~5 minutes idle, the app stayed "connected"

Reported: connect without playing or browsing, and after 3-4 minutes the Chromecast closes
Jellyfin, while the Jellyfin app still shows it as connected (opening an item page reopens it).

Cause: **CAF's own idle timeout.** jellyfin-chromecast only sets `disableIdleTimeout = true` in
debug builds (`maincontroller.ts`, `if (!import.meta.env.PROD)`), so the published stable/unstable
receivers keep it. `IdleTimeoutManager` in `cast_receiver_framework.js` stops the app
5 minutes after it started, after playback ended or failed, or after a load, and 20 minutes after
a pause; `TIME_UPDATE` during playback cancels it. Measured: `playbackstop` at 21:19:43, device
CLOSE at 21:24:44. The device closes the app by sending `CLOSE` from the app's transport, which
SharpCaster reports as `Disconnected` - so the plugin noticed, but only revoked the token; the
clients were never told. Nothing the plugin sends resets the timer (Identify/DisplayContent don't
touch the player).

Fix:
- **Setting `IdleCloseMinutes`** ("Close when idle after", default 15, minimum 5), replacing the
  hard-coded 30-minute `IdleCloseAfter`. Idle = no Play/Playstate/GeneralCommand and no broadcast
  with an item loaded (`IdleSince`).
- **Reopen after CAF's close** (`OnReceiverClosedOnDeviceAsync`): when the receiver disappears
  4.5-6 minutes after it launched or last reported anything (`_lastReceiverEventTicks`), no other
  app took over and the idle time isn't up, the plugin relaunches it with `Identify`. The user sees
  the Chromecast's own loading screen for a moment. On a dropped connection it first reconnects and
  checks the device's app list: if our receiver is still running (network hiccup, heartbeat
  timeout) it just rejoins.
- **Disconnect on both sides**: any other close (idle time up, another app cast, closed from the
  TV/Google Home) ends the plugin's session with `ISessionManager.ReportSessionEnded`. That is the
  only thing that makes a client let go: jellyfin-web's `sessionPlayer` `processUpdatedSessions`
  switches to the local player when its target is missing from a `Sessions` update, and
  `SessionInfoWebSocketListener` pushes one immediately on `SessionEnded`. Ending the session
  disposes the controller; `ChromecastDiscoveryManager.OnSessionEnded` registers the Chromecast
  again 5 s later. The plugin's own closes (Stop+close on disconnect, Test, wrong connect guess) set
  `_closingReceiver` so they don't trigger this.
- Receivers freshly opened on the ready screen (connect, DisplayContent, reopen) now start with
  `_receiverHasItem = false`; before, "reset to true on every launch" meant the plugin's own idle
  close never applied to them.

Verified on the 12.4 test server with Eettafel TV and the web client (limit set to 8 minutes):
connect at 21:27:21 → CAF closed it at 21:32:21 → reopened 2.5 s later → closed by the plugin at
21:35:19 → the web client logged `SessionsStop` at 21:35:21 and its cast icon went back to
"not connected" → Chromecast back in the menu at 21:35:26. Closing the receiver from outside with
a CastV2 script 40 s after connecting: client disconnected within 0.3 s, no reopen. Not tested:
the 20-minute paused close (expected: clients disconnected, since it's outside the reopen window).

**The saffsd fork** (`github.com/saffsd/jellyfin-plugin-chromecast`, forked at 0.1.6.0) was
reviewed the same day. Ported, with its tests (87 tests now):
- SharpCaster patch 6 (`e846085`, files taken as-is): the `async void` heartbeat methods threw
  `IOException: Broken pipe` on a half-open socket and **killed the Jellyfin process** (a restart
  loop on their server). Also moved `OnReceiverReported` inside the status handler's try.
- `LenientInt64Converter`/`LenientInt32Converter` (`d62d16e`): the receiver sends fractional
  `PositionTicks` (`116658329.99999999`), which failed the whole broadcast.
- `_receiverHasItem` only set by a broadcast that names an item (volume broadcasts blank
  `ItemId`), and a late `playbackstop` for the previous item no longer marks the new one idle
  (`StopsTheItemOnScreen`); details timer not armed for a DisplayContent while playing.
- A `playbackstop` with a blank `ItemId` (end of an item) falls back to the last reported item
  (`ResolveStoppedItemId`, `17fb3fd`) - otherwise Jellyfin ignores it and the session stays
  "playing". Verified: an item played to its end now clears the plugin's session.
Not ported: the 10 s grace before closing on disconnect (`24a32a7`, guards against something the
fork itself found doesn't happen), the Dolby audio transcode filter (AC-3/E-AC-3 removed from the
receiver's transcoding profiles; not seen here), clearing the receiver's own stuck session at the
end of an item (`f8ac8ba`; seen here too - the receiver never reports that stop, Jellyfin's
inactive-session check clears it after ~5 minutes) and stopping the outgoing item before a new
PlayNow (`f8ac8ba`, workaround for the receiver's ready screen covering the video).

### RESOLVED (2026-12-19, 0.1.7.5): ready screen over the next episode, its subtitles still late

Reported on 0.1.7.4: after skipping to the next episode (a) its subtitles still only appeared once
the transcode was done, and (b) it played briefly, then the TV went back to the "ready to cast"
screen while the sound kept playing; only stopping and casting again fixed it.

**(a) The plugin didn't know the queue.** Clients cast one episode, and it is the *receiver* that
adds the following ones (`translateRequestedItems` in its `helpers.ts`, when the user has
`EnableNextEpisodeAutoPlay`; the server's own expansion in `SessionManager.SendPlayCommand` uses the
target session's user, which is empty here). So `PlayQueue` had one item, there was never a "next",
and neither the next-item extraction nor the remembered tracks of 0.1.7.3 ever ran for a normal
episode cast (its tests cast several items at once). `GetReceiverQueue` now mirrors that expansion.
Further: the next item's remembered tracks are also set whenever the current tracks change and right
before forwarding `NextTrack` (not only 20 s in); the item being started is extracted without
waiting for another item's extraction (`urgent`); and `PlayNext` is appended to `PlayQueue`, because
the receiver enqueues `PlayNext` at the end just like `PlayLast`.

**(b) The receiver's ready screen covers a playing video.** Its CSS hides `#video-player` in the
Waiting and Details states, and `PlaybackManager.onStop()` switches to Waiting whenever **nothing
follows in its queue**. When a stream is *replaced*, that runs late: from CAF's `ABORT` during the
`load()` of a reload (`SetAudioStreamIndex`, a burned-in subtitle), or after the HTTP "stopped"
report of the old item completes (1.6 s when the server has to kill a transcode) for NextTrack, an
item ending by itself and PlayNow over something playing. By then the new stream is already set up,
and nothing leaves Waiting except another load. The plugin triggered it itself: without remembered
tracks (a), the 0.1.7.3 carry-over reloaded the stream 1.5 s into the new episode. Only visible when
the new item is the last in the queue. Stable v1.3.2 and unstable have the same code (its commit
`915a3f5` only fixes the `INTERRUPTED` case).

Fix: `ReadyScreenHold` (pure, unit-tested). With repeat mode `RepeatAll` the receiver always has a
next item, so the plugin sends `SetRepeatMode RepeatAll` right before anything that replaces the
stream (and on a `playbackstop` with a next item), and `RepeatNone` 8 s after `playbackstart` (from
the 5 s keep-alive tick), on Stop, on an error, or after 60 s. Don't start a hold without a switch
following: an item ending during one starts over. Hence the "does this subtitle change reload"
check, and no hold for a NextTrack with nothing next.

How to see (b) without looking at the TV: going to Waiting makes the receiver request a random
backdrop (`GET /Items?...sortBy=Random`), so with HTTP request logging on, such a request between
two items or during a reload is the bug.

**Also found:** the receiver asks for a reloaded stream at an unrounded position
(`getCurrentPositionTicks`), and the server answers a fractional `StartTimeTicks` with 400
("connectionerror" + "playbackerror"), so about 1 in 8 audio track switches failed. The plugin now
sends the switch again (up to 4 times; the position moves on). `playbackerror` was not handled at
all before; it now notifies the user like the other errors.

Verified on the 12.4 test server and Eettafel TV with `rclone nfsmount --bwlimit 25M` (no FUSE
needed; serves as a stand-in for the user's Proton Drive mount): the first episode's extraction took
126 s and its `.vtt` 118 s; the next episode was extracted meanwhile and had its `.vtt` in 6 ms, on
the right track although "off" was remembered for it. No backdrop request at a natural advance, a
skip after 12 s, the carry-over reload (with "remember subtitles" off), an audio switch or PlayNow
over a playing item, all ending on the last episode; the ready screen still appears when the last
episode ends. **Still slow:** the subtitles of the *first* episode of a session (unless its page was
open for a while before), and skipping before the next episode's extraction is done. That needs the
whole file read; only the extraction of already-read parts (ffmpeg writes the `.srt` as it goes)
could avoid it.

### 0.1.8.0 (2026-12-23): cast as another user, subtitle timing, lost resume points

**Lost resume points (regression from 0.1.7.5).** The receiver's `SetRepeatModeHandler` sets
`window.reportEventType`, which is never reset; from then on `processMessage` reports the current
playback state to the server at +0/+100/+500 ms after *every* command. After a Stop that state is the
stopped item at position 0, so since 0.1.7.5 (`ReadyScreenHold` sends SetRepeatMode) stopping a movie
halfway and then playing something else set its resume point to 0 - reproduced on one account,
and for a different account when the user changed in between. It also made the plugin's own session
show the stopped item as playing again (and kept `_receiverHasItem` true, so no idle close). Fix:
`ReceiverReportFilter` (an ASP.NET `IStartupFilter`) answers 204 to `/Sessions/Playing/Progress`
from a receiver's token when it says position 0 for an item that isn't playing, following the
receiver's own Playing/Stopped requests (`ReceiverReports`, one per Chromecast, shared by its
successive tokens). The same broadcasts over connectsdk are ignored (`_stoppedItemId`), and those at
position 0 during a stream reload too.

**Cast as another user** (`CastAsUserIds`). Each chosen user gets an extra session per Chromecast
(`CastAsUserController`, device id `<chromecast>-as-<user>`) that forwards to the Chromecast's one
controller with that user as the account to use. Design points:
- The session's `UserId` is that user, so the *server* guards it: only that user and accounts with
  `EnableRemoteControlOfOtherUsers` see it or can command it (others: not listed, 403).
- It is created with a null user and gets `UserId` afterwards: creating it as the user would bump
  their last-activity date and log "is online" at every server start. The server files a session
  under the user it was created with, so it must be cleared again to end it (`EndCastAsEntryAsync`).
- **Never report playback on it through `ISessionManager`**: `GetUsers` would credit the owner (and
  additional users) on top of the receiver's own reports. State is copied (`Mirror`).
  `LastPausedDate` must be set before `IsPaused`: the server's inactivity timer dereferences it
  in an `async void`, which would take down the process.
- The app only knows the sender's own progress, so `ResolveStartPosition` starts at the cast user's
  saved position unless the sender picked another position (chapter) or transferred playback.
- The receiver reports with the token of the last message it got. So another user's cast first
  stops what plays (`StopForUserSwitchAsync`), and DisplayContent isn't forwarded while something
  plays (it was ignored anyway, but handed over the token). The old token is revoked before the
  new one is minted (`Logout` ends every session with that device id).
- Each entry counts toward that user's session limit.

**Subtitle timing** (`SubtitleTimingMenu`). Neither CAF nor the receiver has a subtitle offset, and
jellyfin-web only offers one for local players. But the subtitle menu for a remote player is built
from the session's `NowPlayingItem.MediaStreams`, so the choices are added there as fake subtitle
tracks (index 1,000,000 and up) in every app, and `SetSubtitleStreamIndex` with such an index is
handled by the plugin. The offset is saved per media source and track; `SubtitleTimingFilter`
shifts the cues of the `.vtt` for requests with a receiver's token; the stream is reloaded
(`SetAudioStreamIndex` to the same track) because the receiver only fetches the file on load.
The command must return at once (Jellyfin holds the client's request open), and a reload must wait
for the previous one to start playing: the receiver reloads at its current position, which is 0
until then. A change while paused resumes playback (the reload autoplays).

Verified on the 12.4 test server, Eettafel TV and the web client: entries listed for the right
accounts; resume position, play count and progress land on the cast user only; switching users mid-
playback; next episode keeps its subtitle track; disconnect closes the receiver; timing choices
(also during a load) keep the position and the receiver fetches the shifted file. **Not seen by a
person on the TV**: the shifted subtitles themselves. Not tested: PlayNext/PlayLast on an entry.

### 0.1.9.0 (2026-12-23): the plugin's own remote control screen

Setting `RemoteScreen` (`off` by default, `artwork`, `neutralfin`). jellyfin-web's remote
(`components/remotecontrol/remotecontrol.js`, page `#/queue`) is one small toolbar at any size; the
user wanted the same usable layout on iPhone, iPad and desktop, independent of the theme.

- **Injection** (`Web/RemoteScreenFilter.cs`, an `IStartupFilter`): adds one `<script>` to
  `/web/` and `/web/index.html` as they are served. It strips `If-None-Match` and drops the `ETag`,
  otherwise browsers get a 304 and keep the page without the script. No dependency on JavaScript
  Injector or File Transformation (both GPL-3.0, NeutralFin GPL-2.0: don't copy their code), and
  verified next to JavaScript Injector 4.2. The script URL carries a hash and is cached for a year.
- **The screen** (`Web/remote.js`) covers `#/queue` while one of our Chromecasts is the selected
  player, so back gestures and all of jellyfin-web's own openers work. It sits in a **shadow root**
  with `:host{all:initial}`: theme rules can't get in, but custom properties do, which is how the
  `neutralfin` look follows that theme's variables (with its values as fallbacks).
- The client exposes no player manager to scripts. The selected player's *name* is read from the
  header (`[aria-controls="app-remote-play-active-menu"]`, or `.headerSelectedPlayer` in the older
  layout) and matched to a session; a cast starting is seen by wrapping `ApiClient.sendPlayCommand`.
  Those are the only parts that depend on jellyfin-web's internals - look there first if an update
  breaks it. The device button clicks the client's own cast button for its menu with Disconnect.
- It opens by itself on a cast started in this client and on connecting to a Chromecast that is
  playing, but not from `#/video`: leaving that page makes the client send Stop (see "transfer").
- Any exception removes it, leaving Jellyfin's own remote (`guard`, verified by breaking it).
- Subtitle timing uses the pseudo tracks from 0.1.8.0, so it needs `SubtitleTimingMenu` on.
  `GET /Chromecast/Remote/Queue/{sessionId}` returns `PlayQueue`; choosing an item sends a PlayNow.
- **Don't use `vh`**: iOS counts the browser's bars in it. `--h` is the measured height. Older iOS
  matters (the user's iPhone runs 18): nothing newer than iOS 14.5.

Verified on the 12.4 test server and Eettafel TV with the NeutralFin theme active: every control
against the server's reported state, queue, joining, disconnecting, cast-as entries, both looks at
five sizes, and Safari on iOS 18.2 (simulator, non-admin user, both orientations). **Not tested:**
the official iPhone/iPad app itself (a web view on the same page) and Jellyfin's desktop app.

### 0.1.10.0 (2026-12-24): skipping intros and credits, "Cast as" in the cast menu

**Skipping** (`SkipIntros`, `SkipCredits`, both off by default; `Session/SegmentSkip.cs`). Intro
Skipper registers an `IMediaSegmentProvider`, so its times end up in Jellyfin's own media segments;
the plugin reads those in-process (`IMediaSegmentManager.GetSegmentsAsync`) and doesn't depend on
Intro Skipper. The receiver has no segment support itself.
- Checked on the receiver's own progress broadcasts (about one per second). They only count once
  the item has reported `playbackstart`: while loading a resume the receiver reports 0-4 s first.
- Each segment is skipped once per playback, and a seek into one marks it as wanted. A stream
  reload keeps that; a new PlayNow or a Stop clears it (`Clear`).
- Credits: `NextTrack` when less than 15 s follows them, otherwise a seek to what follows. With
  nothing next in `PlayQueue` they just play. `PlayQueue` follows the user's "play next episode
  automatically", so skipping credits does too.
- Credits can start before the point where Jellyfin counts an item as watched (90%), so the item is
  marked as watched on `ISessionManager.PlaybackStopped`, after the server saved the reported
  position.
- PlayCount goes up on every `playbackstart` the receiver reports, which includes some seeks. That
  is not caused by the skipping (same with it off).
- Intro Skipper's "ignore intros in the first episode" option only filters HTTP responses, so it has
  no effect here.

**Cast as** (`CastAsMenu`, off by default; `Web/castas.js`, `Api/CastAsController.cs`). The entries of
0.1.8.0 clutter the menu, and ticking them on and off in the settings was a nuisance. The script adds
a select to the cast menu, for administrators; the choice is kept per account in
`ChromecastSessionController._castAsChoices` and applied in `HandleMessageAsync` as if the command
came through that user's entry. No extra session, so no session-limit use. It ends on disconnect
(every Chromecast), when the session ends, or after the idle time with the receiver closed.
- Two versions of each menu exist: `#app-remote-play-menu` / `#app-remote-play-active-menu` (MUI,
  React: the row goes *next to* the list, not in it) and the older layout's `.actionSheet` /
  `.promptDialog` (try it with `localStorage.layout = 'mobile-legacy'`). Closed MUI menus stay in the
  page, so old rows are removed everywhere before one is added.
- The order of Chromecasts in the API changes between server starts; look them up by name or id.

Subtitle timing is off by default for new installs and labelled as not recommended: the user found
the reload after every step annoying.

Verified on the 12.4 test server and Eettafel TV with a throwaway segment provider (**not** with the
real Intro Skipper plugin): intro, credits to the next episode (marked as watched), a scene after the
credits, the last episode, going back into an intro and into credits, resuming past an intro,
skipping off. "Cast as" in both layouts, switching while connected, history on the right account,
403 for non-admins; the select also with real taps in Safari on iOS 18.2 (simulator). **Not tested:** the
iPhone/iPad app itself.

### 0.1.10.1 (2026-12-27): choosing which libraries the ready screen shows

The receiver's `setRandomUserBackdrop` asks `GET /Items` for one random movie or series with a
backdrop, on opening the ready screen and every 30 s. It only limits the rating (PG-13), and items
without a rating pass that. `ReadyScreenFilter` (an `IStartupFilter`, receiver tokens only) picks the
item itself from the libraries that aren't in `ReadyScreenHiddenLibraryIds` and adds it to the request
as `ids`; Jellyfin still answers, so its access checks, CORS headers and DTOs stay. Nothing to pick, or
an error: a random id, so an empty answer and a plain background, never a hidden library.
- `TopParentIds` = the `PhysicalFolderIds` of the user's libraries minus those of hidden ones. Setting
  it skips the server's own "libraries this user can see" step, hence starting from the user's libraries.
- Details of an opened item (`DisplayContent`) are not filtered: that's a deliberate action.
- Hidden, not shown, libraries are stored, so a new library is shown.

Verified on Eettafel TV with request logging: 8 picks each with one library hidden, the other hidden
(never the hidden one) and both hidden (empty answers). `POST /Chromecast/Devices/{id}/Test` makes the
receiver pick a new one at once. When deploying a test build, stop the server *before* copying the
DLLs: replacing them under a running server crashes it ("Bad IL range").

### RESOLVED (2026-12-31, 0.1.10.2): albums and other long lists did not play (issue 2)

Reported for a Google Home speaker, but it is not about speakers: a Chromecast closes the connection
on a CastV2 message over 64 KB, and every item was sent as a full `BaseItemDto` (4.8 KB for a bare test
track, more with real tags; video items are larger). Reproduced on Eettafel TV with 0.1.10.1: 9 tracks
play, 19 give `Error in receive loop: Unable to read beyond the end of the stream` and a broken pipe.

- Items are now sent as the six fields jellyfin-web's Chrome sender sends (`ToStub`, ~160 bytes). The
  receiver fetches the item by id before playing it (`onStopPlayerBeforePlaybackDone`, "Only item.Id
  needs to be set"). The older claim in this file that it reads metadata from the list was wrong.
- Longer lists are split (`QueueBatches`, unit-tested, 48 KB of items each): a PlayNow with the items
  around the one to start with, then PlayLast messages. The receiver plays from the first message, so
  if the start item doesn't fit in a message that begins at the top, the items furthest before it are
  left out (and out of `PlayQueue`). The server expands albums and playlists before the plugin sees
  them, so lists of hundreds of items are normal.

Verified on Eettafel TV and a Nest Mini with generated FLAC albums (12 and 600 tracks): start mid-list,
next/previous, tracks following each other, stepping across a message boundary (TV), adding 20 to the
queue (TV), and episodes with subtitles (TV). Beware when testing the boundary: a start index that causes
items to be left out moves it.

**Not fixed, not caused by this:** on the Nest Mini, seeking in a FLAC track often makes playback stop
or hang instead of reaching the next track (4 of 4 without a seek table at 35 of 40 s, 2 of 3 with one;
0.1.10.1 fails too). Same files on the TV and MP3 on the speaker are fine, and so are FLAC tracks nobody
seeks in. The plugin only forwards `Seek`; the cause wasn't looked into further.

### 0.1.11.0 (2026-12-31): adding a Chromecast by IP address (issue 3)

mDNS doesn't cross a routed VPN or subnet. Everything after finding the device already worked there (the
reporter casts over Tailscale by publishing fake mDNS records). `ManualAddresses` holds IPv4 addresses or
host names; `ManualDevices` looks them up every scan and right after a save.

- `https://<ip>:8443/setup/eureka_info?params=name,device_info` gives the name, model and `ssdp_udn`, which is
  the mDNS `id` with dashes. So a Chromecast found both ways has one device id, and its settings carry over.
  `http://<ip>:8008/setup/eureka_info` is the fallback (no model). Asking for `params` on 8008 leaves the id out.
- If only port 8009 answers, it is used after 3 lookups under an id made from the address, and keeps that id
  until the server restarts; otherwise it would end up listed twice.
- The mDNS result wins when both find a device in a scan. A failing search doesn't stop the lookups.
- A removed address ends that Chromecast's session (and its cast-as entries), unless the search found it in the
  last 5 minutes. `UpdateReceiver` now also gets the server address: a device can move between networks.
- A client-side search is not possible: web pages have no mDNS or raw sockets, and the device's info page sends
  no CORS header. An exit node doesn't give access to the LAN behind it; that takes a subnet router.

Verified on the 12.4 test server with a build that ignored Eettafel TV in the search: found by address, cast,
seek, pause, stop; through a TCP relay on the Mac (`relay.py`-style, ports 8009/8443/8008) as a stand-in for
another network: cast, cut mid-video, out of the menu after 56 s, back 33 s after it returned; removal; wrong
addresses; the settings page in the dashboard. With the normal build: no duplicates, also after a restart.
**Not tested:** a real VPN or other subnet, a host name that resolves to a Chromecast, a device that only
answers on 8009 (unit-tested), speaker groups (they use other ports, so can't be added).

The test Mac later had a VPN on (default route via `utun`): the search found nothing, as before, but
Eettafel TV was found and cast to by address.

### Not reproduced (2026-12-31): one episode froze ~4 s after the start

Reported on the main server (Woonkamer TV, receiver 1.3.2, HEVC to h264_qsv, embedded English and external
Dutch SubRip). Every start from 0 froze with the Dutch subtitles; subtitles off worked, English worked, and
then Dutch worked too. Jellyfin and the plugin logged no error, and it wasn't the intro skipping (that logs
"Skipping the ..."). README has a note with the workaround.

Tried on Eettafel TV with a similar episode (HEVC 10-bit, AC-3, both subtitles) and a build that delayed the
`.vtt` responses; it played on every time: normal files, Dutch 12 s late, English 60 s late, both 60 s late, a
Dutch file with overlapping/reversed/zero-length cues in Latin-1, and a missing Dutch file (404). The
receiver fetches every text track when it loads, also with subtitles off. **Not tried:** Quick Sync encoding,
the real episode, media on the rclone mount. If it comes back: verbose logging, plus the ffmpeg log without
`-ss` of an attempt left frozen for 30 s.

### Still open

- **The stable receiver is fine again (checked 2026-12-10).** Upstream tagged v1.3.2 on
  2026-10-17 (contains the external-subtitle fix `6be49ae`); its publish workflow deploys tags to
  `apps.jellyfin.org/chromecast/stable/`, whose bundle reports `version:"1.3.2"`. Cast with
  `UseUnstableReceiver=false` on the 12.4 test server: the receiver session reported
  ApplicationVersion 1.3.2, the external `.srt` was fetched as `Stream.vtt` (200), and the H.264
  Caminandes direct-streamed (the old five-H.264-CodecProfiles full-transcode problem is gone).
  So **0.1.7.2 made stable the default again** (`UseUnstableReceiver = false`; only affects new
  installs - a saved `true` is kept, and the settings page/README tell existing users they can
  turn it off).
- **Still to be confirmed by the user on real use**: an unplugged Chromecast leaving the menu
  within about a minute and the first connect after it restarts; the transfer-then-close-player
  case in the iOS app; the wrong-guess correction with two Chromecasts in use. Jellyfin 12.1 is
  untested (12.0 and 12.2 are).
- Consider proposing the Sharpcaster patches upstream (see `external/Sharpcaster/PATCH.md`)
  to eventually drop the vendoring. The 5 s keep-alive tick is no longer optional hardening: the
  idle close and the stalled-play-request check run from it.
- The Jellyfin dashboard's own "Stop" button was reported not working during testing - the user
  confirmed this is a pre-existing Jellyfin UI issue unrelated to this plugin.

## Building

```bash
dotnet build Jellyfin.Plugin.Chromecast/Jellyfin.Plugin.Chromecast.csproj
```

To build against a different server patch version than the default in the `.csproj`:

```bash
dotnet build -p:JellyfinServerVersion=12.0.1 Jellyfin.Plugin.Chromecast/Jellyfin.Plugin.Chromecast.csproj
```

**Version compatibility (corrected 2026-10-09).** An earlier version of this file claimed a build
only loads on the exact server version it was built against. That was never tested and is wrong:
a build against 12.0.0 loaded on a 12.2.0 server and cast correctly there (transcode, subtitles,
seek, stop, no errors). What is true: Jellyfin only offers a release to servers at or above its
`targetAbi`, and a build can break on a newer server if an API it uses changed. So **build against
the oldest supported version (12.0.0, the `.csproj` default)** - one release then serves 12.0,
12.1 and 12.2 - and test on the newest. NuGet has 12.0.0, 12.1.0 and 12.2.0 (no 12.0.x patches).

## Releasing

Use the **Release** GitHub Actions workflow (`.github/workflows/release.yml`, manual trigger:
Actions → Release → Run workflow). Inputs: the Jellyfin version to build against (default 12.0.0),
optionally the plugin version (default: bump the last number) and changelog, and a dry-run switch.
`.github/scripts/release.py` updates every file that carries the version - `Directory.Build.props`
(the DLL's real version; see the 0.1.1.0 incident), the `.csproj`'s default
`JellyfinServerVersion`, `build.yaml`, `README.md` - then the workflow builds, **fails if the built
DLL's `AssemblyVersion` doesn't match**, zips every DLL in the build output, adds the manifest
entry (targetAbi = `<jellyfin version>.0`, MD5 checksum), commits as github-actions[bot], tags
`v<version>` and creates the GitHub release. Verified with a dry run on 2026-09-25 (same 5 DLLs as
the hand-made releases). For a release with code changes, commit the code first, then run the
workflow with a real changelog.

`.github/workflows/compatibility.yml` runs daily: it compiles the plugin against the newest stable
`Jellyfin.Controller` on NuGet and opens an issue (once) if that fails. Nothing is published when
it passes - the existing release keeps working on the new server. This replaced the idea of
automatic rebuilds per Jellyfin version, which the compatibility finding above made pointless.

## Git / GitHub

Public repo, pushed after each meaningful chunk of work per the user's request. Remote should be
created under the `DD00031` GitHub account (same as the previous `jellycast` prototype) via `gh
repo create`.

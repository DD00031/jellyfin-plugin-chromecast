<p align="center">
  <img src="assets/banner.jpg" alt="Chromecast for Jellyfin" width="720">
</p>

# Chromecast for Jellyfin

Cast from **any** Jellyfin app to a Chromecast, including the iPhone, iPad and Mac apps.

Jellyfin's own cast button only works in Chrome and on Android, and does not always work with older
devices (such as the Chromecast 3rd gen). This plugin runs on your Jellyfin server instead, finds the
Chromecasts on your network and adds them to the cast menu every Jellyfin app already has. Pick one,
press Play, and it plays on the TV.

> **Status: early public test release (0.1.11.0).** It works day to day on real Chromecast
> hardware with the iOS, macOS and web apps, but it is young. Please
> [open an issue](https://github.com/DD00031/jellyfin-plugin-chromecast/issues) if something
> doesn't work.

> **Built with AI.** This plugin was written with AI coding tools (Claude Code), directed and
> tested by a human on real hardware. The full development log, including every bug found and how
> it was fixed, is in [CLAUDE.md](CLAUDE.md). Read the code and judge for yourself before trusting
> it with your server.

## What it does

- Chromecasts show up in the cast menu of every Jellyfin app, with no setup on the phone or TV.
- Video the Chromecast can't play (H.265/HEVC on older models, for example) is converted
  automatically.
- Play, pause, seek, skip, volume, stop, the play queue, and switching audio or subtitle tracks all
  work from the app.
- Subtitles work, including `.srt` files that sit next to the video.
- The TV shows Jellyfin's "ready" screen when you connect, mirrors the movie page you're looking
  at, and goes back to its normal screen when you disconnect.
- It can skip intros and credits, using the times found by a plugin such as
  [Intro Skipper](https://github.com/intro-skipper/intro-skipper).
- Administrators can cast on someone else's account, so it counts for that person's watch history.
- If a cast can't start, the app tells you why instead of doing nothing.

## What you need

- Jellyfin server **12.0 or newer** (tested on 12.0 and 12.2).
- A Chromecast or other Google Cast device on the **same local network** as the Jellyfin server. One on
  another network, over a VPN for example, can be [added by its IP address](#good-to-know).

## Quick start

1. In Jellyfin, open **Dashboard → Plugins → Repositories** and add this repository:

   ```
   https://raw.githubusercontent.com/DD00031/jellyfin-plugin-chromecast/main/manifest.json
   ```

2. Open **Catalog**, find **Chromecast** under *General*, and install it.
3. Restart Jellyfin.
4. In any Jellyfin app, tap the cast icon. Your Chromecasts are in the list within about half a
   minute of the server starting.

## Using it

1. **Connect:** tap the cast icon and pick your Chromecast. The TV switches to Jellyfin's ready
   screen. With more than one Chromecast, the plugin opens the one you used last (see
   [Good to know](#good-to-know)).
2. **Browse:** open a movie or episode and the TV shows its details. After half a minute it goes
   back to the ready screen (Jellyfin apps don't tell the server when you leave a page).
3. **Play:** press Play. Pick the audio and subtitle track on the item's page first, or change them
   while it plays.
4. **Stop:** the TV goes back to the ready screen, ready for the next thing.
5. **Disconnect:** tap the cast icon and choose Disconnect. Jellyfin closes on the TV.

Left alone with nothing playing, Jellyfin closes on the TV after 15 minutes (adjustable), and your
Jellyfin app shows the Chromecast as disconnected. The same happens when something else is cast to
the Chromecast or Jellyfin is closed on the TV itself.

You can also start watching on your phone and move it to the TV: tap the cast icon inside the
player and pick a Chromecast. It continues where you were, and keeps playing when you close the
player on the phone.

## Settings

**Dashboard → Plugins → Chromecast.** The defaults are fine for most people.

At the top is the list of **Chromecasts** the server has found, each with its status. There you
can give one a different name for the cast menu, hide one you never cast to, and press **Test** to
show Jellyfin's ready screen on it for a few seconds. Below the list you can add one by its IP address
if the server can't find it by itself.

| Setting | What it does |
|---|---|
| Discovery interval | How often the server looks for Chromecasts. Default: every 30 seconds. Raise it (to 120 or 300) if the server or network feels slower with the plugin installed; newly switched-on Chromecasts then take that long to appear. |
| Device timeout | How long a Chromecast may go unseen before it leaves the cast menu. Default: 2 minutes. |
| Device name prefix | Optional text put in front of each Chromecast's name in the cast menu. |
| Use the unstable receiver build | Off by default. Uses the beta of Jellyfin's Chromecast app, which gets every change right away: newer fixes, but it can also break. Earlier versions of this plugin turned it on because the stable app couldn't load subtitle files next to the video; it can now, so you can turn it off. |
| Show the ready screen when you connect | On by default. Opens Jellyfin on the TV as soon as you connect, before you play anything. |
| Close when idle after | Default 15 minutes, minimum 5. How long Jellyfin stays open on the TV while nothing plays and you don't use it; then it closes and your Jellyfin app disconnects from the Chromecast. The Chromecast itself closes an idle app after 5 minutes, so the plugin reopens it until this time is up; you see the Chromecast's own loading screen for a moment when it does. |
| "Cast as" in the cast menu | Off by default. Adds a list of users to the cast menu, for administrators only. Choose someone before you pick a Chromecast, and what you play uses their account: it continues where they left off and counts for their watch history, not yours. It goes back to yourself when you disconnect. Works in browsers and in apps that show the server's web interface, such as Jellyfin for iPhone and iPad; reload the page or restart the app after changing it. |
| Separate entries in the cast menu | Off by default. The same, for apps without that list and for users who aren't administrators. Tick the users you want to cast for, and each gets an extra entry per Chromecast in the cast menu, such as "Living Room TV (Mom)". Only that user, and accounts with *Allow remote control of other users* (Dashboard → Users → (user)), see the entry. |
| Remote control screen | Jellyfin's own by default. The plugin's own screen has larger controls and the same layout on phones, tablets and computers, and opens by itself when you start casting. It comes in two looks: with the video's artwork as background, or in the style of the [NeutralFin](https://github.com/KartoffelChipss/NeutralFin) theme. It works in browsers and in apps that show the server's web interface, such as Jellyfin for iPhone and iPad; reload the page or restart the app after changing it. |
| Libraries on the ready screen | All by default. While nothing plays, the TV shows pictures of random movies and shows. Untick a library to keep it off that screen, whoever is casting. You can still cast from it, and the TV still shows an item's page when you open it. |
| Skip intros | Off by default. Skips the intro of an episode while casting. Needs a plugin that finds the intros, such as [Intro Skipper](https://github.com/intro-skipper/intro-skipper), and episodes it has already scanned. Go back into an intro to watch it anyway. |
| Skip credits (outros) | Off by default. Goes to the next episode when the credits start and marks the episode as watched. If there is still a scene after the credits, it goes to that scene instead; the credits of the last episode just play. Needs the same plugin, and *Play next episode automatically* in the playback settings of the user who is casting. |
| Subtitle timing in the subtitle menu | Off by default, and best left off: it's a workaround, and the video reloads for a few seconds after every change. Adds choices to the subtitle menu of the remote control to show the subtitles earlier or later. See below. |
| Skip the network speed test | Off by default. The Chromecast normally measures its connection to your server before the first video, which takes several seconds. Turn this on if your network is fast and steady, for a quicker start. Leave it off on slow or unreliable Wi-Fi, where the measurement prevents stuttering. |
| Bitrate when the speed test is skipped | Default 20 Mbps, which suits a 1080p Chromecast on good Wi-Fi. Lower it if video stutters; raise it for a 4K Chromecast on a fast network. |
| Verbose logging | Off by default. Writes every discovery scan and every message to the server log; turn it on when reporting a problem. |

## Good to know

- **Session limits.** Every cast signs the Chromecast in to Jellyfin as the user who started it. If
  a user has a limit under *Dashboard → Users → (user) → Max number of simultaneous user
  sessions*, set it to 0 (unlimited) or leave room for 2 extra sessions per Chromecast, otherwise
  casting fails for that user.
- **Subtitles too early or too late.** A better subtitle file is the real fix. As a workaround, turn
  on *Subtitle timing in the subtitle menu* in the settings. While casting, open the subtitle menu of the remote control
  and choose *Timing: 0.25 s later* (or earlier, or 1 s). Choose more than once to add them up. The
  video reloads for a few seconds, because the Chromecast can't move subtitles itself: the server
  sends it a changed file. The timing is remembered for that video. Image subtitles (PGS, VobSub)
  can't be moved.
- **Casting as another user.** The Jellyfin app still shows your own library and progress while you
  browse; only what plays uses the other account. To change the account while connected, open the
  cast menu again; it applies to the next thing you play. Every separate entry (not the "Cast as"
  list) counts as one session of that user, so with a session limit they need room for one more per
  Chromecast.
- **More than one Chromecast.** Jellyfin apps don't tell the server which device you picked when
  you connect. The plugin opens the ready screen on the Chromecast you used last; if that was the
  wrong one, it closes again as soon as you open or play something on the right one. Turn off
  *Show the ready screen when you connect* if you'd rather not have that.
- **Subtitles drift after skipping forward or back** (mostly MP4 files). This is how Jellyfin
  streams files it has no keyframe list for, not the plugin. Fix it once on the server: stop
  Jellyfin, open `encoding.xml` in its config folder, add `<string>mp4</string>` inside
  `<AllowOnDemandMetadataBasedKeyframeExtractionForExtensions>`, start Jellyfin, then run
  **Dashboard → Scheduled Tasks → Keyframe Extractor** and give it a daily schedule.
- **"Google Cast unsupported" in the cast menu.** That line comes from the Jellyfin app itself and
  can't be removed by a plugin. Casting works regardless.
- **A Chromecast on another network** (a VPN such as Tailscale or WireGuard, a separate VLAN, a travel
  router). The automatic search doesn't reach those. Enter the Chromecast's IP address under *Add by IP
  address* in the settings; after saving, the page shows whether it was found. Its name is filled in
  automatically, and it joins and leaves the cast menu like any other.
  - Give the Chromecast a fixed address in its router.
  - The connection has to work both ways: the server must reach the Chromecast (port 8009, and 8443 or
    8008 for its name), and the Chromecast must reach the server, because it fetches the video itself. With
    Tailscale that takes a router that shares its network (a *subnet router*); an exit node is not enough.
  - Jellyfin decides which of its own addresses the Chromecast gets. If that is the wrong one, set the
    right one for that network under *Dashboard → Networking → Published server URIs*.
- **A Chromecast is missing from the menu.** The server and the Chromecast must be on the same
  network, and the server must not be behind a VPN that hides local devices. A Chromecast powered
  from the TV's USB port is off when the TV is off. One that is switched off leaves the menu after
  about a minute and comes back within half a minute of being switched on. If the server log says
  `Address already in use` when the plugin looks for devices, another program on the server is using
  the discovery port (5353); on TrueNAS, turning off its mDNS service solved that for one user. You can
  also add the Chromecast by its IP address instead.
- **A video freezes a few seconds after it starts.** Seen once, on a single episode with a separate
  subtitle file; the cause isn't known. Cast it with subtitles off or with another subtitle track. The
  original subtitles may work again after that. Starting a few minutes in also helped.
- **Very long play queues.** A Chromecast only accepts a limited amount of data at once, so when you
  start far down a list of several hundred items, the ones furthest before it are left out. Everything
  after it is always there.
- **After updating Jellyfin**, the plugin normally keeps working. This repository checks itself
  against every new Jellyfin release daily and opens an issue if a release breaks it.

## Reporting a problem

Turn on **Verbose logging** in the plugin settings, reproduce the problem, and attach the relevant
part of the Jellyfin server log to a
[new issue](https://github.com/DD00031/jellyfin-plugin-chromecast/issues), along with your
Jellyfin version, Chromecast model, and which app you cast from.

---

# For developers

Everything below is about how the plugin works and how to build it. [CLAUDE.md](CLAUDE.md) is the
detailed engineering log: design decisions, protocol notes, and every bug found during testing.

## How it works

1. A background service discovers Chromecast devices on the local network (mDNS) and registers
   each one as a Jellyfin session, the same way the built-in DLNA "Play To" feature does. That's
   what makes them show up in the cast menu on every client, not just Chrome.
2. When you cast something, the plugin launches **Jellyfin's own cast receiver app** - the same
   one Chrome and Android users already cast to - and hands off playback to it using the same
   protocol jellyfin-web's Chrome sender uses.
3. From there, the receiver does what it already does for Chrome users: negotiates the right
   transcode/direct-play decision for the specific Chromecast model, handles subtitles, and
   reports playback progress back to the server.

This deliberately reuses Jellyfin's existing receiver instead of reimplementing HLS and codec
handling - see [CLAUDE.md](CLAUDE.md) for why.

## Building

```bash
dotnet build Jellyfin.Plugin.Chromecast/Jellyfin.Plugin.Chromecast.csproj
```

Requires the .NET 10 SDK. Builds target the oldest supported Jellyfin (12.0.0) so one release
serves every newer server too; pass `-p:JellyfinServerVersion=<version>` to compile against
another one.

## Tests

```bash
dotnet test tests/Jellyfin.Plugin.Chromecast.Tests
```

Unit tests cover the logic that doesn't need a Chromecast: telling a cast connect from a dashboard
visit, the order of play requests, the exact message format the receiver expects, and timeouts.
They run on every push and before every release. Anything involving a real device is tested by
hand against real hardware.

## Releasing

Releases are cut by the **Release** workflow: **Actions → Release → Run workflow**, enter the
Jellyfin version to build against (normally `12.0.0`, the oldest supported), and optionally a
plugin version and changelog. It bumps every version file, builds, checks the result, publishes
the GitHub release and adds it to `manifest.json`, so servers using this repository see the update.

The **Jellyfin compatibility check** workflow compiles the plugin against the newest Jellyfin
release every day and opens an issue if that stops working.

## License

GPL-3.0, matching the rest of the Jellyfin ecosystem. See [LICENSE](LICENSE).

Vendors a small, patched copy of [SharpCaster](https://github.com/Tapanila/SharpCaster) (MIT) -
see [external/Sharpcaster/PATCH.md](external/Sharpcaster/PATCH.md) for details.

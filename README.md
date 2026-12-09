<p align="center"><img src="brand/ping-menow-logo-light.png" alt="Ping.meNOW!" width="460"></p>

# Ping.meNOW!

**a meNOW! product** · [ping.menow.page](https://ping.menow.page)

A Windows desktop app for network engineers: ping many devices at once, trace the route to each of
them continuously, and see **where** latency or packet loss starts and **when** it happened.

It runs without administrator rights, and installs from a single MSI.

![Summary of all targets](marketing/2026-12-09/screens/01-all-targets.png)

![Route and timeline of one target](marketing/2026-12-09/screens/02-route-and-timeline.png)

(Screenshots show the built-in demo network: `PingMeNow.exe --demo`.)

A short illustrated guide is in [docs/Ping.meNOW-quick-start.pdf](docs/Ping.meNOW-quick-start.pdf).

## What it does

**Monitor many targets**

- Add host names or IP addresses (IPv4 and IPv6) one at a time, paste a list, or expand a block such
  as `10.0.0.0/28` or `10.0.0.10-40`.
- *Discover* sweeps a subnet and lists the devices that answer (address, name, hardware address), ready
  to add.
- The summary table shows, per target: status, loss %, average / minimum / maximum / last latency,
  jitter, an estimated MOS, and a sparkline of latency and loss. Click a column to sort (it stays
  sorted while values change); filter the list by name, address or status.
- Each target either has its **route traced** (every hop measured on every cycle) or is **ping-only**
  (one packet per cycle – right for long device lists). Switch any time from the right-click menu.

**Profiles**

- Save the set of devices you are monitoring (addresses, names, intervals, trace or ping-only) as a
  named profile and load it again with one click from the *Profiles* menu - for example "Core
  switches" or "Site B access points".
- A profile is a small XML file. *Export* writes one anywhere you like to hand to a colleague;
  *Import* loads one you received (and can keep it in your own Profiles menu).
- Loading either switches to the profile or adds its devices to what is already being monitored.
  Devices that are in both keep their history; when you switch, the history of devices that are not
  in the new profile is discarded (the app says so before it happens).
- Alert rules that are limited to certain devices keep working across profile switches, because they
  identify devices by address.

**See the route**

- Double-click a target to open its route: one row per hop with address, reverse-DNS name, loss and
  latency figures, next to a plot of average, last and min–max latency on a shared scale.
- Loss that appears at one router but does *not* continue to later hops is drawn muted and explained:
  routers ration the replies they send to trace probes, which is not real loss.
- Route changes are detected and listed; a hop that has been answered by several routers shows `+n`.

**Look back in time**

- Timeline graphs for the destination and for any hop you pin (double-click a hop). Latency is a line
  with a min–max band; packet loss has its own lane underneath.
- Drag to scroll through history, use the mouse wheel to zoom from 1 minute to 7 days, double-click to
  get the statistics for a moment in time. Right-click to add a note to the timeline.
- History is kept in memory for a configurable period (24 hours by default) and restored after a restart.

**Alerts**

- Conditions: target down, packet loss, latency, jitter, estimated MOS, route change.
- Actions: Windows notification, sound, CSV log, a note on the timeline, run a command, POST to a
  webhook (Slack/Teams-style).

**Export**

- Samples as CSV (row per sample or row per hop), the summary table as CSV, any view as a PNG image,
  and the hop table as plain text for tickets and e-mails.

## Install

Run `PingMeNow-<version>-x64.msi`.

- Double-clicking it installs for the current user – **no administrator rights needed**.
- For all users (for example with a deployment tool), run it elevated with `ALLUSERS=1`:

  ```powershell
  msiexec /i PingMeNow-1.2.0-x64.msi ALLUSERS=1 /qn
  ```

`PingMeNow-<version>-portable.exe` is the same app as a single file that runs without installing. Set
the environment variable `PINGMENOW_DATA` to keep its settings in a folder of your choice (for example
next to the exe on a USB stick).

Settings, saved profiles (`Profiles` subfolder), the alert log and saved history live in
`%AppData%\PingMeNow`.

Upgrading from a 1.0 or 1.1 build (then called HopScope): installing Ping.meNOW! replaces it, and the
first start copies your settings, profiles and history from `%AppData%\HopScope`, which is left as it is.

## Command line

```text
PingMeNow.exe [host ...]     start and also monitor the given hosts
PingMeNow.exe --profile X    switch to profile X: an XML file, or the name of a saved profile.
                             Works whether or not the app is already running, so it suits a
                             desktop shortcut per profile. Asks first if devices that are not
                             in the profile would be dropped.
PingMeNow.exe --demo         explore the app on a simulated network (nothing is sent on the
                             network and your settings are left alone)
```

## Profile file format

```xml
<?xml version="1.0" encoding="utf-8"?>
<DeviceProfile version="1" name="Core switches" created="2026-12-09T20:15:00Z">
  <Target host="10.0.0.1" name="Core switch A" intervalSeconds="2.5" mode="ping" />
  <Target host="10.0.0.2" name="Core switch B" intervalSeconds="2.5" mode="ping" />
  <Target host="edge-fw.example.net" name="Edge firewall" intervalSeconds="1" mode="trace" />
</DeviceProfile>
```

A profile holds devices and their settings; it contains no measurements and no alert rules.
Only `host` is required. `mode` is `trace` (every hop, the default) or `ping` (destination only);
`intervalSeconds` defaults to 2.5; `paused="true"` adds the device without starting it. The file can
be written or edited by hand. Entries that are not valid host names or addresses are skipped and
reported when the profile is loaded.

## Build

Requirements: .NET 8 SDK and the WiX Toolset 6.0.2 with two extensions (the versions this was built
and tested with).

```powershell
dotnet tool install --global wix --version 6.0.2
wix extension add --global WixToolset.UI.wixext/6.0.2 WixToolset.Util.wixext/6.0.2
.\build.ps1
```

`build.ps1` publishes the app self-contained (no .NET runtime needed on the target PC), builds the
MSI and the portable exe into `artifacts\`.

For a new release, raise `<Version>` in `Directory.Build.props`; installing the new MSI then replaces
the old version and keeps the user's settings.

Run the checks (they use a simulated network and a throw-away settings folder; no packets leave the
machine):

```powershell
dotnet run -c Release --project tools\PingMeNow.Harness -- selftest
```

## Project layout

| Path | Contents |
| --- | --- |
| `src/PingMeNow.Core` | Engine with no UI dependency: ICMP prober, trace engine, statistics, alerts, storage, profiles, export |
| `src/PingMeNow` | The WPF app: main window, custom-drawn graphs, dialogs |
| `tools/PingMeNow.Harness` | Console harness: self-tests, plus `monitor` and `trace` commands for trying the engine |
| `installer/Package.wxs` | WiX definition of the MSI |
| `brand/` | The Ping.meNOW! icon (SVG), logo and the meNOW! family's fonts |
| `marketing/` | Screenshots (taken by the app on its demo network) and the marketing images built from them |
| `docs/` | The quick-start guide (PDF) and its source |
| `build.ps1` | Publish + installer + portable build |

## Identity

Ping.meNOW! is part of the meNOW! family ([menow.page](https://menow.page)). The icon is the family's
orange screen with the light corner, carrying a route of four hops; colours are the family's navy
(`#111522`, `#1A2030`) and orange (`#EF7D1C`, `#F6942C`, `#FFAE55`). The display name lives in
`src/PingMeNow.Core/AppInfo.cs`, `Directory.Build.props` and `installer/Package.wxs`.

The fonts in `brand/fonts` (Instrument Sans and DM Sans) are under the SIL Open Font License; their
licence texts are next to them. They are used for the logo and marketing images; the app itself uses
the Windows system font.

## How measuring works

- Probes are ICMP echo requests sent through the Windows ICMP service (`IcmpSendEcho2Ex` /
  `Icmp6SendEcho2`), which is why no elevation is needed. Round-trip times are whole milliseconds as
  reported by Windows; values under 1 ms show as `<1`.
- Every interval, one packet is sent per hop with TTL 1…n. The reply to TTL *k* comes from the k-th
  router, so one cycle is both a traceroute and a latency sample for every hop.
- Targets whose routes share their first hops reuse each other's samples for those routers, so twenty
  targets behind one gateway do not send twenty probes to it every cycle.
- Jitter is the mean absolute difference between consecutive samples. MOS is an *estimate* from
  latency, jitter and loss (simplified ITU-T G.107 E-model for a G.711 call).

## Not included

TCP and UDP probing (these need raw sockets, hence administrator rights or a driver), remote
agents, a web interface or REST API, and e-mail alerts (use the webhook or command action instead).

<p align="center"><img src="brand/ping-menow-logo-light.png" alt="Ping.meNOW!" width="460"></p>

# Ping.meNOW!

**a meNOW! product** · [ping.menow.page](https://ping.menow.page)

A Windows desktop app for network engineers: ping many devices at once, trace the route to each of
them continuously, and see **where** latency or packet loss starts and **when** it happened.

It runs without administrator rights, and installs from a single MSI.

![Summary of all targets](marketing/2026-12-09/screens/01-all-targets.png)

![Route and timeline of one target](marketing/2026-12-09/screens/02-route-and-timeline.png)

(Screenshots show the built-in demo network: `PingMeNow.exe --demo`. They and the quick-start guide
were made with version 1.2: the folders added in 1.3, and the port checks and never-ping list added
in 1.4, are not in them yet.)

A short illustrated guide is in [docs/Ping.meNOW-quick-start.pdf](docs/Ping.meNOW-quick-start.pdf).

## What it does

**Monitor many targets**

- Add host names or IP addresses (IPv4 and IPv6) one at a time, paste a list, or expand a block such
  as `10.0.0.0/28` or `10.0.0.10-40`.
- *Discover* sweeps a subnet and lists the devices that answer (address, name, hardware address), ready
  to add. It takes any subnet or range, not only the network the computer is on (for example
  `10.20.30.0/24` behind a router), several at once separated by commas, and remembers the ones you
  scanned. Hardware addresses are only known for devices on your own network.
- The summary table shows, per target: status, loss %, average / minimum / maximum / last latency,
  jitter, an estimated MOS, and a sparkline of latency and loss. Click a column to sort (it stays
  sorted while values change); filter the list by name, address or status.
- Each target either has its **route traced** (every hop measured on every cycle) or is **ping-only**
  (one packet per cycle – right for long device lists). Switch any time from the right-click menu.

**Folders**

- Devices live in folders you name yourself: *Switches*, *Servers*, *Firewalls*. The list on the left
  shows every folder with its number of devices and whether it is being pinged; click one to see and
  work with its devices, or *All devices* for everything.
- **Each folder is started and paused on its own**, with the button above the table, the small
  button on the folder's line, or a right-click on the folder. A folder you make or import waits
  until you press *Start pinging*, so five folders with five hundred devices send nothing until you
  start the one you need. A paused device costs no packets and no name lookups.
- New devices go into the folder that is open; the address box says which one. In a paused folder
  they wait with the rest.
- **Arrange the devices** by dragging a row up or down (several selected rows move together), or
  with *Move up*, *Move down*, *Move to the top* and *Move to the bottom* in the right-click menu
  (Alt+Up, Alt+Down, Alt+Home, Alt+End). Drag rows onto a folder on the left, or use *Move to
  folder*, to move them; they then follow that folder. Sorting by a column is temporary: a third
  click on the column, or *Sorted by…* above the table, returns to your own order.
- **Clear a list**: *Remove all devices* empties one folder (right-click the folder, or the *…*
  button above the table); right-click *All devices* to remove every device or delete all folders.
  Devices you have just added are selected, so one press of Delete takes a wrong list out again.
- The toolbar's pause button pauses everything. It never starts everything: a second click resumes
  only what it paused.

**Check a port (TCP or UDP)**

- Besides pinging a host you can check one of its ports, without administrator rights. Write
  `10.0.0.5:5080` for a TCP port or `udp://10.0.0.5:5080` for a UDP port wherever a host is accepted
  (the address box, a pasted list, an imported file, the command line), or right-click a device and
  choose *Add a port check for this host…* and type `5080` or `udp/5080`.
- A port check is a line of its own next to the ping of the same host, with its own status, latency,
  loss, graph and alerts. The table shows `tcp` or `udp` where a ping shows its hops, and the port
  with the address.
- **TCP**: one connection attempt per interval. The time until the connection is accepted is the
  latency. A port nothing listens on shows **Closed** (the host answers, the service does not); no
  answer at all shows **Down**. No data is sent and the connection is reset straight away, so
  hundreds of checks leave nothing behind. Each check is a single attempt: a lost packet counts as
  lost instead of hiding behind a retry.
- **UDP** has no handshake, so there are three outcomes. A reply: open, with a latency. A "port
  unreachable" answer: **Closed**. Silence from a port that has never answered: **No reply**, which
  is *not* counted as loss, because a service that ignores the datagram and a blocked port look
  exactly the same. Once a port has answered, the app knows it should: silence then counts as lost,
  the status goes to **Down**, and the alert fires. To get a real answer
  from the common services, a small request of their own protocol is sent: a DNS query to port 53,
  an NTP request to 123, a SIP OPTIONS to 5060 and 5080. Any other port gets an empty datagram.
- A port check measures the port only; there is no route to trace. The never-ping list covers port
  checks too.

**Never ping (global exclusions)**

- *Settings → Never ping* holds the hosts the app must not contact at all, for example honeypots.
  One per line: an address, a range (`10.0.5.20-40`), a subnet (`10.0.9.0/24`, IPv4 or IPv6) or a
  host name (`hp01.example.net`, `*.honeynet.example`). Text after the entry is a note; a line that
  starts with `#` is a comment.
- A host on the list is not pinged, not traced, passed over by *Discover* (no ping and no
  hardware-address request), and its name is not looked up. This holds for every folder, list, range
  and imported file: the check sits in front of everything that sends a packet.
- A device you already monitor that is on the list stays in its folder, marked **Excluded**.
  Starting its folder leaves it alone. Take the entry off the list and it is measured again.
- Adding a listed host is refused, and the app says which host and why.
- A name that is not listed but resolves to a listed address is stopped after the lookup, before any
  packet. Addresses are compared as addresses, so another way of writing the same address does not
  slip through.
- The settings will not save while a line is not understood: a line that is ignored would leave the
  host you meant to protect unprotected.
- What it cannot do: when the route to *another* device runs through a listed router, tracing that
  route is not blocked (those packets are addressed to the other device, and a router only answers
  that their time ran out). A host-name entry matches the name only; list the address too to be sure.

**Save, export and import (XML)**

- The app remembers your folders, names and order by itself between sessions. On top of that each
  folder can be saved to a small XML file (addresses, names, intervals, trace or ping-only) to hand
  to a colleague, to load on another PC, or to start the app with.
- **Save** (the button above the table, the folder's right-click menu, or Ctrl+S) writes the folder
  to its file. A folder's file is the one it was imported from, loaded from the Profiles menu, or
  last saved to; the first time, a folder without a file asks where. After a rename or any other
  change the button reads *Save changes* and the folder gets a `*` in the list until you save.
  *Save as (export XML)* writes it somewhere else.
- Loading a profile whose devices are all in your folders already (a click in the Profiles menu, or
  a start with `--profile`) opens that folder and changes nothing: the file never silently replaces
  names you changed in the app.
- *Import a folder* adds a file as a folder of
  its own, which waits until you start it. If you already use a folder of that name, the import
  becomes "name (2)" instead of mixing with it. Devices that are already monitored stay where they are.
- The *Profiles* menu does the same for all folders at once: save them under a name, export them to
  one file, and bring a saved profile back. When you load one you choose between adding it to your
  folders and replacing everything with it; replacing is the only choice that removes devices, and
  the app says how many before it happens.
- Alert rules that are limited to certain devices keep working when devices move between folders or
  come back from a file, because they identify devices by address.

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
  msiexec /i PingMeNow-1.5.0-x64.msi ALLUSERS=1 /qn
  ```

`PingMeNow-<version>-portable.exe` is the same app as a single file that runs without installing. To
keep its settings with it (for example on a USB stick), make a folder called `PingMeNow-data` next to
the exe, or set the environment variable `PINGMENOW_DATA` to a folder of your choice.

Otherwise settings, folders, saved profiles (`Profiles` subfolder), the alert log and saved history
live in `%AppData%\PingMeNow`.

Upgrading from a 1.0 or 1.1 build (then called HopScope): installing Ping.meNOW! replaces it, and the
first start copies your settings, profiles and history from `%AppData%\HopScope`, which is left as it is.

## Command line

```text
PingMeNow.exe [host ...]     start and also monitor the given hosts; host:port checks a TCP
                             port, udp://host:port a UDP port
PingMeNow.exe --profile X    bring in profile X: an XML file, or the name of a saved profile.
                             Works whether or not the app is already running. With nothing
                             monitored yet a saved profile comes back as it was saved. When its
                             devices are already in your folders, that folder is opened and
                             nothing is changed. Otherwise the app asks whether to add it as a
                             folder or replace everything.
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

A file of several folders wraps each folder's devices in a `Folder` element (versions before 1.3
read such a file as one list):

```xml
<DeviceProfile version="2" name="Site A" created="2026-12-12T08:00:00Z">
  <Folder name="Switches">
    <Target host="10.0.0.1" name="Core switch A" intervalSeconds="2.5" mode="ping" />
  </Folder>
  <Folder name="Firewalls">
    <Target host="edge-fw.example.net" name="Edge firewall" intervalSeconds="1" mode="trace" />
  </Folder>
</DeviceProfile>
```

A profile holds devices and their settings; it contains no measurements and no alert rules.
Only `host` is required. `mode` is `trace` (every hop, the default) or `ping` (destination only);
`intervalSeconds` defaults to 2.5. `paused="true"` only matters when a profile replaces everything
(a folder that is added always waits for *Start pinging*). The file can be written or edited by hand. Entries that are not valid host names or addresses are skipped and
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

A build from source keeps its settings in a `PingMeNow-data` folder next to the built exe (the build
makes it), so trying out a build never touches the settings of an installed copy.

Run the checks (they use a simulated network and a throw-away settings folder; no packets leave the
machine):

```powershell
dotnet run -c Release --project tools\PingMeNow.Harness -- selftest
```

## Project layout

| Path | Contents |
| --- | --- |
| `src/PingMeNow.Core` | Engine with no UI dependency: ICMP prober, trace engine, statistics, folders, alerts, storage, profiles, export |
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

## Licence

MIT, see [LICENSE](LICENSE). The fonts in `brand/fonts` are under the SIL Open Font License; their
licence texts are next to them.

## How measuring works

- Probes are ICMP echo requests sent through the Windows ICMP service (`IcmpSendEcho2Ex` /
  `Icmp6SendEcho2`), which is why no elevation is needed. Round-trip times are whole milliseconds as
  reported by Windows; values under 1 ms show as `<1`.
- Every interval, one packet is sent per hop with TTL 1…n. The reply to TTL *k* comes from the k-th
  router, so one cycle is both a traceroute and a latency sample for every hop.
- Targets whose routes share their first hops reuse each other's samples for those routers, so twenty
  targets behind one gateway do not send twenty probes to it every cycle.
- A port check uses an ordinary socket. For TCP the latency is the time the connection takes to be
  accepted, measured by the app (so it has decimals, unlike the whole milliseconds of a ping).
- Jitter is the mean absolute difference between consecutive samples. MOS is an *estimate* from
  latency, jitter and loss (simplified ITU-T G.107 E-model for a G.711 call).

## Not included

Tracing a route with TCP or UDP packets (that needs raw sockets, hence administrator rights or a
driver; port checks themselves are included), sweeping a range of ports, remote agents, a web
interface or REST API, and e-mail alerts (use the webhook or command action instead).

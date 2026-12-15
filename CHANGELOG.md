# Changelog

## 1.5.0 – 15 December 2026

Save for folders, and Discover on any subnet.

- **Save a folder.** A folder now remembers its XML file: the one it was imported from, loaded
  from the Profiles menu, or last saved to. *Save* (the button above the table, the folder's
  right-click menu, or Ctrl+S) writes the folder back to that file, so a rename, a new device, a
  different order or interval ends up in the XML too. A folder that has no file yet asks where to
  save the first time.
- A folder with changes that are not in its file yet shows *Save changes* above the table and a `*`
  after its name in the folder list. This is remembered between sessions.
- **Loading a profile no longer undoes your changes.** When every device of a profile is already in
  your folders (a click in the Profiles menu, or a start with `--profile`), the app opens that
  folder and changes nothing. Before, the file's names and settings replaced yours, so a rename was
  gone the next time the profile was loaded. *Replace everything* in the import dialog is still
  there for when the file should win.
- The app's own memory of folders, names and order between sessions is unchanged and does not need
  Save. New: if the settings file cannot be written, the app says so in the status line and when
  closing, instead of losing changes silently.
- **Discover any subnet.** The Discover dialog now says plainly that any subnet or range can be
  typed, not only the computer's own network: `10.20.30.0/24`, or `10.20.30.10-80`. Several can be
  scanned in one go, separated by commas (up to 8192 addresses). Subnets you scanned are remembered
  and offered in the list next time. Hardware addresses are only shown for devices on your own
  network; that is how networks work, not a limit of the app.
- *Export this folder* is now *Save as (export XML)*.

## 1.4.0 – 13 December 2026

Port checks, and the never-ping list.

- **Port checks (TCP and UDP)**: besides pinging a host you can check a port on it. Write
  `10.0.0.5:5080` for a TCP port or `udp://10.0.0.5:5080` for a UDP port, anywhere a host is
  accepted, or right-click a device and choose *Add a port check for this host…*. Each port check
  is a line of its own, next to the ping of the same host, with its own latency, loss, graph and
  alerts. No administrator rights are needed.
  - TCP: one connection attempt per interval; the time until it is accepted is the latency. A port
    nothing listens on shows **Closed** (the host answers, the service does not), no answer at all
    shows Down. No data is sent, and each check is a single attempt, so a lost packet counts as
    lost instead of hiding behind a retry.
  - UDP: a datagram per interval. A reply gives a latency; "port unreachable" shows **Closed**.
    Silence from a port that has never answered shows **No reply** and is not counted as loss,
    because a service that ignores the datagram and a blocked port look the same; once a port has
    answered, silence counts as lost and shows Down. DNS (53), NTP (123) and SIP (5060, 5080) get a
    proper request of their own protocol, so they do answer.
  - A port check has no route to trace. A `host:port` that used to be read as "the host, ignore
    the port" (for example in a pasted URL) is now a check of that port.
  - Versions before 1.4 do not know port checks: they drop them from the settings file, and read
    them from an exported file as a plain ping of the host.
- The licence is MIT (see `LICENSE`).

- **Settings → Never ping**: a global list of hosts the app must not contact at all, for example
  honeypots. One entry per line: an address, a range (`10.0.5.20-40`), a subnet (`10.0.9.0/24`,
  IPv4 or IPv6) or a host name (`hp01.example.net`, `*.honeynet.example`); text after the entry is
  a note.
- A host on the list is **not pinged, not traced, passed over by Discover, and its name is not
  looked up**, in whatever folder, list, range or imported file it turns up. The check sits in
  front of everything that sends a packet, so no feature can bypass it.
- A device that is already monitored and is put on the list stays in its folder, marked
  **Excluded**. Starting its folder leaves it alone, its alerts are dropped, and taking the entry
  off the list resumes it.
- Adding a listed host is refused, with a message saying which and why; Add list, Discover and
  imported folders report how many were left out.
- A name that is not on the list but resolves to an address that is, is stopped after the lookup,
  before any packet.
- The settings refuse to save while a line of the list is not understood, so a typing mistake cannot
  leave a host unprotected unnoticed.
- Limits: tracing the route to another device is not blocked when a listed router happens to be on
  the way (those packets are addressed to the other device). A host-name entry matches the name
  only, so list the address as well to be sure. Version 1.3 and earlier ignore the list, and saving
  their settings removes it.

## 1.3.0 – 12 December 2026

Folders.

- **Folders you name yourself** (Switches, Servers, Firewalls…) in a list on the left. Click a folder
  to see and work with its devices; *All devices* shows everything.
- **Start and pause per folder**: with the button above the table, the button on the folder's line,
  or a right-click on the folder. A folder you make or import waits until you press *Start pinging*
  (this can be switched off in Settings), so hundreds of devices in other folders send nothing.
- **Arrange devices** by dragging rows up and down, or with Move up / down / to the top / to the
  bottom (Alt+arrows). Drag rows onto a folder, or use *Move to folder*, to move them.
- **Export and import a folder** as XML, in the same format as before. An imported folder always
  waits for *Start pinging* and never mixes with a folder you already use. A file of all folders
  keeps them apart with `Folder` elements; older versions read it as one list.
- **Clear**: *Remove all devices* per folder and for everything, *Delete folder*, and a *Clear*
  button in the Add list dialog. Devices you have just added are selected, so Delete removes them.
- Add list and Discover ask which folder the devices go into.
- Loading a profile adds it as a folder by default; *Replace everything* is an explicit choice.
- The toolbar's pause button pauses everything and resumes only what it paused; it no longer starts
  every device.
- A paused device costs nothing: it waits for a signal instead of checking several times a second.
  Starting a folder spreads its first packets instead of sending them in one burst.
- The table no longer gets a stray horizontal scrollbar when it is long enough to scroll.
- A device that has not been measured yet shows the address that was typed.
- A folder called `PingMeNow-data` next to the program keeps the settings there (portable copy).
  Builds from source always use one, so a test build never opens an installed copy's settings.
- Settings from 1.2 open as one folder, with what was running still running.
- Not yet updated for folders: the quick-start guide and the marketing screenshots.

## 1.2.0 – 9 December 2026

The app becomes **Ping.meNOW!**, a meNOW! product.

- New name, icon and look: the meNOW! family's orange screen with a route of four hops, on the family's
  navy and orange.
- The program is now `PingMeNow.exe`, installed in `PingMeNow`, with its settings in `%AppData%\PingMeNow`.
  Installing it replaces the earlier builds; on first start their settings, profiles and history are
  copied across (the old folder is left alone). `HOPSCOPE_DATA` and the `HOPSCOPE_*` alert variables are
  still honoured next to the new `PINGMENOW_*` names.
- Discover lists a device the moment it answers and looks up its hardware address afterwards.
- Demo mode (`--demo`) shows a made-up network everywhere, including in Discover and Settings.
- Quick-start guide (PDF), marketing screenshots and images.

## 1.1.0 – 9 December 2026

- **Profiles**: save the monitored devices under a name, load them with one click, export and import
  them as XML, and start with one from the command line (`--profile`).
- Alert rules that are limited to certain devices identify them by address, so they survive removing
  and re-adding a device or switching profile.
- A second start hands its command line to the copy that is already running.
- Fixed: an alert could fire once more for a device that had just been removed.

## 1.0.0 – 9 December 2026

First version: multi-target ping with continuous route tracing, summary table, hop table with latency
plot, timelines with focus period and notes, alerts, discovery, CSV/PNG/text export, MSI installer and
portable build.

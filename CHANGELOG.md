# Changelog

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

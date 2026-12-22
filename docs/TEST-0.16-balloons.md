# NetPaw 0.16.0: real-PC test of the situation-aware balloons (#162, #164, #167)

Gate 6 of `RELEASE-v0.16.0.md`. Run it on a real PC with the signed `v0.16.0-rc.1` MSI, installed only after
the operator says so. The steps take about 30 minutes. They need access to the router's WAN cable (or a WAN
block on the router).
Use a PC with these programs open: a browser with 3-4 tabs, Teams or Discord, OneDrive or Spotify.
Keep the NetPaw tray log open (Open log) to see what was held back.

## A. Internet down, LAN up (the case from 2026-12-17). Do it twice: checks off (default), then checks on.

1. Take the internet away and keep the LAN up. Unplug the router's WAN or fibre cable, or block WAN on the router.
   Do not unplug the PC.
2. Within about 30 s, expect ONE warning balloon:
   - Checks on: "Internet unreachable", naming the programs that cannot connect.
   - Checks off: "Internet may be down". The panel shows the same line.
3. For 2-3 minutes, click around in the browser and other programs. There MUST NOT be:
   - a balloon per program ("chrome cannot reach 142.x.x.x:443");
   - "reach <ip>" or temporary-address advice for any public address.
   The log shows "toast suppressed (...)" lines for the held-back alerts.
4. Reconnect the WAN. Within about 30 s, expect ONE balloon:
   - Checks on: "Internet is back", with the duration and "N program alerts were held back".
   - Checks off: "Internet seems back", after a new connection succeeds (open a new web page if nothing is happening).
     The "Internet may be down" line leaves the panel.
   - Checks off, extra: if no new connection succeeds, there is no "back" balloon at all. After 10 minutes without a
     new failure the state ends quietly (log only). A "back" balloon while the WAN is still unplugged is a FAIL.

## B. Link down on the PC itself

5. Pull the PC's network cable, or turn off Wi-Fi. Expect one "Link down" balloon and no per-program balloons.
   Reconnect. Expect one "Back online" balloon with the duration.

## C. Flapping, and a LAN target

6. Pull and replug the WAN 3 times within 2 minutes (about 20 s down each time). Expect a balloon for the first
   drop only; the later drops are only in the log ("flapping"). If the 4th drop lasts more than 3 minutes,
   expect one late balloon: "... for 3 min 0 s now (the line dropped N times ...)".
7. With the internet up, open a share or page on a LAN address that does not answer, for example
   \\192.168.x.250 for an address nobody uses. Expect a normal "<program> cannot reach 192.168.x.250:445"
   balloon (LAN targets are never held back by the internet state).

## Report back

8. Also check the log for the line "TCP table read failed" (it should not appear, or rarely). For each step: what appeared (title and time), what appeared that must not, and the matching log lines.

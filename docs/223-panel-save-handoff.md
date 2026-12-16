# Panel Save option for UI Extensions (#223): handoff

**Status on December 16, 2026:** working on a real codec. No pull request yet.

## The problem

The plugin sends its Navigator panels with `xCommand UserInterface Extensions Set`. We confirmed on a codec that this **deletes every other custom panel on it**, including panels a client added. It happens at startup and again on every panel update.

## What changed

A new optional setting, `updateMode`, in the `extensions` config:

```json
"extensions": {
  "configId": 1,
  "updateMode": "save",
  "panels": []
}
```

| `updateMode` | What the plugin does |
|---|---|
| `set`, or left out | Same as before: sends all panels in one command, which deletes the others |
| `save` | Adds or updates our panels one at a time and leaves the others alone |

Existing sites see no change unless they add `"updateMode": "save"`.

In `save` mode the plugin also removes the `Classroom` panel, which it adds by itself, when the codec leaves Classroom mode. Panels the codec rejects are logged as errors.

## What was tested

On a Room Kit EQ (RoomOS 27.2.1) with one Navigator, over SSH, with Essentials 3.3.1:

| Test | Result |
|---|---|
| `set` with four other panels on the codec | All four were deleted (also on Essentials 3.0.0-rc.20) |
| `save` with the same four panels | All four were kept and ours were added |
| Panel name and color driven by a device feedback | Updated; other panels untouched |
| Panel renamed in the config, then restart | Updated in place, no duplicate |
| Into Classroom mode and back | `Classroom` panel added, then removed |
| `Classroom` panel left over from before a restart | Removed at startup |
| Panel with invalid XML | Rejection logged as an error |

**Not tested:** room combine, custom icons sent in `save` mode, RS-232, and other RoomOS versions.

## Before using `save` at a site

- **Use distinctive panel IDs**, for example starting with `pd_`. A client panel with the same ID as ours is replaced.
- **Removed panels stay on the codec.** If you delete a panel from the config or change its `panelId`, remove the old one by hand.
- **Check the panel order on the Navigator.** Our panels can have the same order number as the client's. The codec accepts that, but we haven't looked at how the Navigator sorts them.
- **Every system that sends panels to the codec must use `save`.** One that still uses `set` will delete the rest.

## Test build

[v3.0.0-feat-223-panel-save.2](https://github.com/PepperDash/epi-videoCodec-ciscoExtended/releases/tag/v3.0.0-feat-223-panel-save.2), for Essentials 3.x only. Don't use build `.1`: it doesn't log rejected panels.

## What's left

1. Look at the panel order on the Navigator.
2. Test room combine and custom icons in `save` mode.
3. Open the pull request. This branch is built on #222, which is still open.
4. Decide whether Essentials 2.x (`main`) needs this too.

Developers and coding agents: see [223-panel-save-agent-handoff.md](223-panel-save-agent-handoff.md).

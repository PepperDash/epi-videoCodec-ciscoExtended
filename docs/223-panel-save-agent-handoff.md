# Agent handoff: #223 Panel Save option

Written December 16, 2026. Background and test results are in [223-panel-save-handoff.md](223-panel-save-handoff.md); this file is what you need to continue the work.

**This repo is public.** Don't commit IP addresses, credentials, client names or site configs. Get bench access details from Neil Dorin.

## State

| Item | Value |
|---|---|
| Branch | `feat/223-panel-save`, based on `fix/221-shutdown-timers` (8f7790e) |
| Code commits | `fafb147` (feature), `c08ff7e` (reply-name fix) |
| Pull request | None |
| Base PR | #222, `fix/221-shutdown-timers` -> `feature/net8-v3-migration`, open |
| Target | Essentials 3.x / net8. Not ported to `main` (Essentials 2.x / net472) |
| CI build | `v3.0.0-feat-223-panel-save.2`, built from `c08ff7e` |
| Unit tests | 433 passing |

## Code map

- `src/UserInterface/Config/PanelSaveCommands.cs` (new, no Crestron types, so it can be unit tested)
  - `UiExtensionsUpdateMode`: `Set` (default) or `Save`
  - `PanelSaveCommands`: builds the `Panel Save` and `Panel Remove` command text
  - `ClassroomPanelRemoval`: decides when to remove the `Classroom` panel
- `src/UserInterface/Config/UiExtensions.cs`
  - `Initialize` and `Update` both call `SendPanels`, which branches on `UpdateMode`
  - `SavePanels` sends one command per panel
  - `PreparePanels` was split out of `ToXmlString`: adds or drops the Classroom panel, sets icon wrapping
- `src/CiscoCodec.cs`: `OnExtensionsPanelSaveResult`, `OnExtensionsPanelRemoveResult` and the shared `ExtensionsResultIsOk`
- `tests/PanelSaveCommandsTests.cs`
- `README.md`: "Keeping panels added by others (`updateMode`)"

## Confirmed codec behavior (RoomOS 27.2.1)

- `Extensions Set` replaces all custom panels, including ones created with `Panel Save`.
- `Panel Save` affects only the panel named in `PanelId`. Quoted IDs work.
- Replies are `CommandResponse.PanelSaveResult` and `CommandResponse.PanelRemoveResult`, **without** the `Extensions` prefix that `ExtensionsSetResult` has.
- `Panel Remove` for a panel that doesn't exist returns `status: OK`.
- Invalid XML returns `status: Error` with `Reason.Value: "Failed to parse xml"`.
- `Extensions List` gives icon IDs only. `Extensions Icon Get Id: <id>` returns the image, so both are needed for a full backup.
- `Security Session List` shows which other systems are logged in to the codec.

## Design decisions to keep

- `set` stays the default, so existing sites don't change.
- `doNotSendXml: true` sends nothing in either mode, including `Panel Remove`.
- `Classroom` is the only panel the plugin removes. The scope in #223 is add and update only.
- Nothing is removed until the codec reports its room type, so the panel isn't removed and re-added at startup.

## Next steps

1. **Panel order.** Ours can match a client panel's `Order`. Look at the Navigator and decide whether to document it or change it.
2. **Test room combine in `save` mode.** It reaches `UiExtensions.Update` through `PanelsHandler.SetPanelStatesToCurrentFeedbackStates`, but hasn't been run. It needs rooms and a combiner in the config.
3. **Test a custom icon in `save` mode over SSH.** `Panel Save` accepted icons of about 13 KB and 39 KB (base64) sent by hand, but not yet through the plugin. RS-232 is affected by #180.
4. **Update the README wording.** It says `Set` "may overwrite" other panels; this is now confirmed.
5. **Update `src/deviceTypePropertiesSchema.json`** if it is maintained. It has neither `updateMode` nor `doNotSendXml`.
6. **Open the PR.** Wait for #222 to merge and target `feature/net8-v3-migration`, or stack it on `fix/221-shutdown-timers`. Use "Refs #223" or "Closes #223" as Neil prefers.
7. **Ask Neil about a 2.x port.** If yes, branch from `main`. The `Set` code there is similar, but don't assume it cherry-picks cleanly.

## Known issues, not fixed here

- **Order creeps up (older bug).** `PreparePanels` adds 1 to the order of our panels each time the codec enters Classroom mode and never takes it back. It resets when the program restarts.
- **Rejection logs don't name the panel.** The codec's reply doesn't include the panel ID.
- **#179:** put `extensions` with a `configId` above 0 on the Navigator device (`ciscoRoomOsMobileControl`), not the codec, or the codec device isn't created.

## Build and test

```
dotnet test tests/epi-videoCodec-ciscoExtended.Tests.csproj
```

This needs the .NET 8 SDK. It also builds the plugin and writes a `.cplz` to `output/`.

## Testing on a codec

1. List the codec's sessions and stop any other program that sends panels to it. Otherwise it can overwrite your results.
2. Back up the panels and icons first. A `set` test deletes them.
3. Add a stand-in client panel, for example `client_test`.
4. Compare `Extensions List` before and after each change.
5. Wait until the processor's session is gone from the codec before changing anything "while stopped". `stopprog` can return before the program has finished stopping.
6. `appdebug:1 console 1` shows each command the plugin sends.

To trigger updates from the console, with a `mockdisplay` device `display-1` whose `PowerOnFeedback` drives a panel, and a codec with the key `codec-1`:

```
devjson:1 {"deviceKey":"display-1","methodName":"PowerOn","params":[]}
devjson:1 {"deviceKey":"codec-1","methodName":"SetCodecProvisionMode","params":["Classroom"]}
devjson:1 {"deviceKey":"codec-1","methodName":"SetCodecProvisionMode","params":["Standard"]}
```

The mock display takes 10 seconds to warm up before its feedback changes.

## Bench state when this was written

- The test processor is running the `save` config in slot 1.
- The codec has its original three panels plus `client_test`, `pd_test_static` and `pd_test_feedback`. Those last three are safe to delete. Stop slot 1 first, or the two `pd_test_` panels come back at the next update or restart.
- Programs on two other processors that use this codec were stopped for the test and may need restarting. If one sends panels with `Set`, it will delete the rest.
- The test configs, console logs and codec backup are on Neil's Mac, not in this repo, because the configs contain credentials.

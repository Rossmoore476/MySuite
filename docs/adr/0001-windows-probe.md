# 1. Windows features the plan depends on

Status: **waiting for the checks by hand**. Steps 7 to 10 of Phase 0 build on these results.

`tools/Probe` is a throwaway packaged WinUI 3 app (Windows App SDK 2.7.2, .NET 10) that tries each feature.

## Results

"Unattended" was run by script on Dec 28, 2026 (Windows 11 build 26300, x64). "By hand" is the checklist in
the Probe window: do each step, set its result, press **Copy results**, and fill in the last column here.

| # | Feature | Unattended | By hand |
| --- | --- | --- | --- |
| 1 | Single instance | Pass: later launches are handed to the first process | Not tested |
| 2 | Link | Pass: `mysuiteprobe:` starts the app and reaches a running one; 10 at once all arrive | Not tested |
| 3 | Startup task | Registered, state Disabled; turning it on and signing in again needs a person | Not tested |
| 4 | Toast with reply | Windows accepted the toast; typing a reply needs a person | Not tested |
| 5 | Scheduled toast, app closed | Windows accepted a toast scheduled 20 seconds ahead; not seen arriving | Not tested |
| 6 | Tray icon | Created; clicking it needs a person | Not tested |
| 7 | Two windows on one thread | Pass: both open on the same UI thread | Not tested |
| 8 | Handwriting recognizer | Pass with drawn strokes: read "HI", on and off the UI thread | Not tested (needs a pen) |
| 9 | Pen in a WebView2 text area | The page loads; writing in it needs a pen | Not tested (needs a pen) |

## Running it

Developer Mode must be on (Windows Settings > System > Advanced).

```powershell
dotnet build tools/Probe
Add-AppxPackage -Register tools/Probe/bin/Debug/net10.0-windows10.0.26100.0/win-x64/AppxManifest.xml
```

Then start **MySuite Probe** from the Start menu. Remove it with `Get-AppxPackage MySuite.Probe | Remove-AppxPackage`.
Opening `mysuiteprobe://selftest` runs the unattended checks; results show in the window and in `LocalState\probe.log`.

## What it changes

- **Copy a redirected launch's arguments inside the `AppInstance.Activated` handler.** They live in the process that
  was launched second, which exits when the handler returns. Reading them later, on the UI thread, crashed the app
  (0x800706BA, "RPC server unavailable"), though not every time. `ActivationRouter` must turn them into plain data first.
- **Register for toasts only in the main instance**, after `FindOrRegisterForKey` and before `GetActivatedEventArgs`.
- The app stays alive without windows by setting `DispatcherShutdownMode` to `OnExplicitShutdown`.

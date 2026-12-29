# MySuite

Three native Windows 11 apps for Google accounts, built with C#, WinUI 3 and .NET 10: MyMail, MyCalendar and MyTasks.
Each one installs, signs in and syncs on its own, using the Gmail, Google Calendar and Google Tasks APIs.

**Status:** Phase 0, the shared core. There's no app to install yet.

## Building

You need Windows 11 and the .NET 10 SDK.

```powershell
dotnet build mysuite.slnx
dotnet test --solution mysuite.slnx
```

`mysuite.plain.slnf` holds only the projects that don't need Windows; it also builds and tests on Linux.

| Folder | What's in it |
| --- | --- |
| `src/Shared` | Libraries all three apps use |
| `tests` | Unit and integration tests |
| `tools/SignInCheck` | Console tool that tries the Google sign-in with your own OAuth client |
| `tools/Probe` | Throwaway app that tries the Windows features the plan depends on |
| `docs/adr` | Decisions and what led to them |

Never commit your Google client file. `.gitignore` covers the usual names, and CI refuses it.

## License

[AGPL-3.0](LICENSE)

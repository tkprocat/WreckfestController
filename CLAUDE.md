# WreckfestController

.NET 10 WPF desktop app + hosted ASP.NET Core API for controlling a Wreckfest dedicated server,
and `Portal/WreckfestPortal`, the web site in front of one or more controllers.

See `docs/finding-rvas.md` before touching any hardcoded game offset.

## Layout

The controller is being split into a Windows service and an admin app (WreckfestController.Service
and WreckfestController.UI); `WreckfestController.Core` is the first step and the shared part.

- `WreckfestController.Core/`: everything that runs a server: `Controllers/`, `Data/` (with the EF
  migrations), `Hubs/`, `Models/` and `Services/` (server control, the hook, cups, voting, the
  API host). No UI. `Services/Hosting/CoreServiceRegistration.cs` (`AddWreckfestControllerCore`)
  registers it all; a host adds its own logging providers and UI on top.
- `WreckfestController.Service/`: the Windows service, one per game server, named
  `WreckfestController$<id>`. It takes `<id>` from its own service name, which the installer
  puts in its command line as `--service <name>` (the SCM tells a starting service nothing;
  `--instance <id>` when run by hand, `--root <folder>` to move the root), and
  derives every path from it (`Instances/InstanceLocation.cs`): `%ProgramData%\WreckfestController\instances\<id>\`
  holds `user-settings.json`, `controller.db`, `logs\` (daily files, 14 kept) and `crashes\`.
  `Database:Path` is not a setting there. No window: the API starts with the host. Each start
  is traced step by step to `%ProgramData%\WreckfestController\service-start.log`; read that
  first when a service will not start. The service turns on the watchdog
  (`Services/ServerControl/ServerWatchdog.cs`, startup setting `Watchdog:Enabled`, off in the
  desktop app): it starts the server once the startup reattach has settled, and again when
  it goes down by itself, waiting longer each time and giving up after 5 starts in 30
  minutes. It leaves alone a server an admin stopped (`ServerManager.StoppedOnPurpose`)
  and never acts during a start, stop, restart, update or attach
  (`ServerManager.IsOperationInProgress`): a new server operation must go through
  `BeginOperation()`. Don't use `IsWindowsService()`/`AddWindowsService()`:
  under the virtual account they decide the process is not a service.
- Repository root: the WPF desktop app (`Program.cs`, `MainWindow`, `Views/`,
  `Services/Desktop/`), the hook's sources (`NativeHooks/`), `Portal/`, `web/` and the tests.
- `eng/Version.targets`: the version (`<Version>`) and the build-date stamp, imported by Core and
  the apps so `/api/server/version` and the About tab agree.
- `eng/NativeHook.*`: Core builds the C++ hook (once, before any app); each app copies the DLL
  next to its exe.
- `eng/deploy.ps1` (PowerShell 7, on the build PC) publishes the service and/or the portal and
  installs them on a server over SSH; `eng/deploy-apply.ps1` is its server side (Windows
  PowerShell 5.1: no PS 7 syntax there). Layout `C:\Program Files\WreckfestController\{service,portal}\`,
  the previous version kept as `<folder>.previous` (`-Rollback`). It never touches the portal's
  `appsettings.json` and `data\`. `-Register <id>` registers an instance's service under its
  virtual account, an interim step until WreckfestController.UI does that. The server needs
  only the .NET Runtime 10 and the ASP.NET Core Runtime 10 (two separate installers) and OpenSSH, never the build tools.

`GET /api/health` (`Controllers/HealthController.cs`) answers a tool on the same PC without
signing in (loopback and no forwarding header, the same test HTTPS enforcement uses); anyone
else needs Admin. Monitoring reads it.

Paths such as `Services/Hook/...` or `Hubs/...` in this file and in `docs/` are relative to
`WreckfestController.Core/`, except `Services/Desktop/`, which is the app's.

New EF migrations: `dotnet ef migrations add <Name> --project WreckfestController.Core --startup-project WreckfestController.Core`
(`Data/DesignTimeDbContextFactory.cs` makes the library its own startup project).

Setup and configuration are in `INSTALL.md`, the HTTP API in `docs/API.md`, and the web
app's visual rules in `docs/design-system.md`.

## Build and test

```bash
dotnet build WreckfestController.csproj -c Debug
dotnet test
dotnet test --filter-class WreckfestController.Tests.Services.Tracking.PlayerTrackerTests
```

`dotnet build` also builds the injected C++ hook (`eng/NativeHook.Build.targets`, imported by
WreckfestController.Core). The build shells out to full
MSBuild (located via `vswhere`) for `NativeHooks/WreckfestConsoleHook/WreckfestConsoleHook.vcxproj`,
because the .NET SDK does not ship the C++ targets - a plain `ProjectReference`
to a `.vcxproj` fails with `MSB4278` and takes the whole C# build down with it.
The step is skipped when the DLL is newer than its sources, and the build now
**fails** rather than silently shipping an app that cannot inject. Building
requires Visual Studio with the Desktop development with C++ workload.

MinHook is vendored under `NativeHooks/WreckfestConsoleHook/third_party/minhook`
so the build needs no network.

The controller serves only the API (and the hub); it has no web files. Building the portal
builds the Vue web app in `web/` (`BuildWebApp` in `Portal/WreckfestPortal/WreckfestPortal.csproj`):
`npm ci` when the lockfile changes, `npm run build` when a source changes, then `web/dist`
is copied to `app` next to the portal's exe. It needs Node.js on PATH; `-p:SkipWebBuild=true`
skips it for C#-only work. `web/` uses Naive UI, not PrimeVue (PrimeVue 5 left MIT): check
a package's license before adding it.

`npm run build` lints first with Oxlint (`web/.oxlintrc.json`: correctness rules as errors,
plus the Vue and Vitest plugins), so a lint error fails the portal's `dotnet build` like a
type error.
`npm run lint` runs it alone. In Git Bash Oxlint prints nothing (the exit code is still
right); run it from PowerShell to see the findings.

`Portal/WreckfestPortal` is the web site (INSTALL step 4): a small `net10.0` ASP.NET Core
app with its own tests in `Portal/WreckfestPortal.Tests`, which `dotnet test` runs with the
rest. Each server in its settings gets a site under `/{Id}/`: the portal serves the web app
there, writing `<base href="/{Id}/">` into index.html, and forwards `/{Id}/api`, `/hubs` and
`/openapi` to that controller with YARP (`ControllerSite.cs`), the prefix stripped.

**One sign-in, at the portal.** The accounts are the portal's (`Portal/WreckfestPortal/Accounts/`:
SQLite `data\portal.db`, Identity, `/api/auth/*` and `/api/users/*`, first admin from
`WreckfestPortal.exe create-admin <user> <email>`): a global admin manages every server and the
accounts, anyone else only the servers granted them. The controller has **no accounts, no
cookies and no antiforgery**. When someone signed in may manage the server being called, the
forwarder attaches a 5-minute HS256 token (`ControllerTokens.cs`) signed with that server's
`Portal:Servers[].Secret`, addressed to its id; the controller accepts only that
(`Api:Portal:Secret` + `Api:Portal:ServerId`, `Services/Auth/ApiAuthentication.cs`) or
`X-Api-Key`. The forwarder strips the portal's own cookies and any `Authorization` the visitor
sent, and checks the portal's antiforgery token on changes to `/api` (not the hub: SignalR's
POSTs carry no header). The AI assistant's settings are the `Assistant` section of the
controller's user-settings.json (`AssistantConfiguration.cs`), not an endpoint. The web app
reads its server id from its path (`SERVER_ID` in `web/src/base.ts`) and sends a signed-in user
without access to `/no-access`. Its front page polls each controller's
`GET /api/public/overview`, through its own copy of the fields it shows (`ServerStatus.cs`),
so a change there needs no portal change unless a shown field is renamed. That page is a
second entry of `web/` (`portal.html`, `src/portal/`), built by `npm run build:portal` into
`web/dist-portal` and copied to the portal's `wwwroot`. The portal csproj imports
`web/WebApp.targets` (the sources list and the shared `npm ci`). A solution build can
build the portal twice at once (directly, and through its test project's own reference),
so every npm step goes through
`web/scripts/web-lock.mjs`, which holds a named pipe (one per web folder) while it runs: two
`npm ci` at once fail with EPERM. Windows releases the pipe when the process ends, so a killed
build never leaves a stale lock. A build that waits says "Waiting for another web build".

The web app is typed against `web/src/api/openapi.json` (the controller) and
`web/src/api/portal-openapi.json` (the portal, kept in step by the portal's
`OpenApiContractTests` the same way). The controller's `OpenApiContractTests` fails when
`openapi.json` drifts from the API; `WFC_UPDATE_OPENAPI=1 dotnet test --filter-class
WreckfestController.Tests.Api.OpenApiContractTests` rewrites it, then `npm run gen:api` in
`web/` regenerates `schema.d.ts` and `portal-schema.d.ts`. Commit both with any endpoint change.

**`npm test` (Vitest) cannot run from a path containing `#`** (such as a checkout under
`C#\`): Vitest drops everything after the `#`. `npm test` says so and stops. The
repository lives under `F:\Projects\CSharp\` for this reason; the web build and the C#
tests are unaffected either way.

### Never pass `--nologo` to `dotnet test`

The test project is **xunit.v3 on Microsoft.Testing.Platform** (`global.json` selects the
MTP runner). `--nologo` is a **VSTest-only** option. In MTP mode it is forwarded to the
test app as an unmatched token, and the run exits with code 5 (`InvalidCommandLine`)
*before discovering a single test*. The output is:

```
Zero tests ran
Test run completed with non-success exit code: 5
```

which looks exactly like a broken project rather than a bad flag. This has already cost
one agent its entire task — it committed unverified work believing tests could not run.
See https://github.com/dotnet/sdk/issues/55309.

If `dotnet test` misbehaves, these are equivalent and unaffected:

```bash
dotnet run --project WreckfestController.Tests/WreckfestController.Tests.csproj -c Debug
./WreckfestController.Tests/bin/Debug/net10.0-windows10.0.19041.0/WreckfestController.Tests.exe
```

xunit.v3 test projects are standalone executables, so `WreckfestController.Tests.csproj`
must keep `<OutputType>Exe</OutputType>`. Reverting that breaks the runner.

## Server I/O is hook-only

Nothing reads a log file or scrapes a console window. `NativeHooks/WreckfestConsoleHook`
is injected into the running game; it patches the game's `ConsolePrint` and forwards text
over a named pipe, sends commands through the game's own dispatcher, and exposes
`__hook_read` / `__hook_info` / `__hook_players` for module-relative memory reads.

Nothing works until the hook is injected. `ServerManager` injects it after every start and
restart, and reattaches on startup to the running server carrying this controller's
`-wfc_controller=<id>` marker (`ControllerInstance`, #201); Process Manager -> INJECT is
the manual fallback.

Joins, quits and privilege changes come from the game's server-event ring
(`Services/Hook/ServerEventReader.cs`), not from text. Chat comes from the hook too, as a
structured record carrying the sender and message separately; `Services/Hook/HookChatRecord.cs`
interprets it. Console text is never parsed for chat — a line that looks like a chat
command but arrived without a record is logged, not acted on. Prefer structured sources
over new regexes.

Race results come from the hook as well: when the results screen opens, its race watcher
reads every car from the game's memory and sends one `RACE` record, which
`Services/Hook/HookRaceRecord.cs` interprets and `ServerManager.RaceFinished` raises. The
layout is in `docs/finding-rvas.md` under "Race results".

The one deliberate exception is `GET /api/server/logfile`
(`ServerManager.GetLogFileContent`), which tails the server's log file from disk for
the web app's Server Control page. It is a read-only view of history — it answers with no hook
injected, and can return lines from before attachment. Nothing else reads it: no
tracker, roster or chat path is fed from the file. Do not add a second one.

## Conventions

- Hardcoded RVAs are tied to one Wreckfest build and are documented in
  `docs/finding-rvas.md`. Confirm an offset by changing state and re-reading, never by
  inference alone.
- Chat messages sent to the game must stay under 127 characters.
- `/message` is used for chat; non-chat server modifiers are sent without it.

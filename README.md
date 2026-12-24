# occiptera-cv-connector

The OccipLab Connector: a small program a user installs on their own computer so OccipLab can run tracking, re-anchoring and
training on their NVIDIA GPU instead of the cloud. It pairs once with a code from the web app, then only ever calls out to the
API over HTTPS (nothing connects in), takes the work the API gives it, runs it in a sandboxed worker process from a signed
runtime bundle, and reports back. The results land in the app exactly as if the cloud had run them.

- **Design:** the workspace's `docs/design/local-compute/` (04 is this program; 02 is the API it calls; 06 is security; 10 is the bundle format).
- **Stack:** .NET 10 (C#). On Windows: a Windows service, a WPF tray (light and dark theme) with a first-run pairing window, and a WiX installer. Linux (systemd, sandbox) is not built yet.
- **Status:** the connector, its command line, the tray and the installer are built and tested with fakes. It has not yet run a real job on a real GPU: that is the next step.

## Using it

```
occiplab-connector pair <code> [--api https://...]   pair this computer with the code from the web app (My machines)
occiplab-connector run                               run the service loop in the foreground (the Windows service runs: run --service)
occiplab-connector status [--json]                   account, state, GPUs, current run, last error
occiplab-connector pause | resume                    stop or start taking new work (a running job continues)
occiplab-connector doctor [--json]                   check the driver, disk, API, credential, version and bundles, with a fix for each failure
occiplab-connector config set <key> <value>          gpu.allow, gpu.minFreeVramMb, workloads, concurrency, scratchDir, cache.maxGb,
                                                    power.allowOnBattery, proxy, runtime, webUrl
occiplab-connector logs [--follow]                   the connector's log file
occiplab-connector install | uninstall               register or remove the Windows service (needs an elevated terminal)
occiplab-connector unpair                            forget this machine (needs an elevated terminal)
```

Exit codes: 0 ok, 1 a failed check or operation, 2 wrong usage, 3 the service is not running, 4 needs administrator rights.

Normal users do not use the command line: the MSI installs the service, the tray (an icon by the clock) and the first-run window, and
pairing is pasting the code there.

### The OccipLab Connector window

Click the tray icon and choose **Open OccipLab Connector** (or start it from the Start menu) to manage this computer. The window shows its state in words
(Idle, Busy, Preparing, Paused, Needs attention, Not paired, Service not running) and refreshes every second while it is open. Closing it keeps the tray.

**Exit** (the last entry of the tray menu) ends the whole connector: the tray closes and the service stops. Any person signed in at the computer may use it. A
running job asks first; it then ends as stopped by you (the web app offers to run it again). The service stays stopped, and a clean stop is not a failure, so
Windows does not restart it. Opening OccipLab Connector again (the Start menu entry) starts the service; Windows asks for an administrator once, because only an
administrator may start a service. If the prompt is refused the window opens and its **Start it** button asks again.

- **Not paired:** the window offers **Pair** (the pairing code from the web app's My machines) and **Run checks**.
- **Resources:** every GPU found, with how much memory is free and what it is doing. **Use for OccipLab jobs** turns a GPU off or on. A GPU that is off
  gets no new jobs, and the web app shows it as off; with every GPU off the machine takes no GPU jobs. Turning off a GPU that is running a job asks
  first: the job keeps running and only new jobs stop coming. The choice is kept across restarts.
- **Jobs on this computer:** each running job with its progress. **Stop** ends it as stopped by you (it has up to 60 seconds to save its work, and the web
  app offers to run it again); while it is stopping, **Force stop now** ends it at once and may lose the work since its last save.
- **Runtimes:** the tracking and training runtimes this computer downloads from OccipLab, checked before they run. A runtime that is not here yet shows a
  notice and **Download now** (the whole set, one at a time) or **Download** on its own row; **Later** hides the notice until the window is started again.
  A job that needs a runtime downloads it itself, so a first job waits for it.
- **Downloads** (the button with a badge for downloads under way) opens a list with the speed and time left. **Pause** keeps what was fetched and **Resume**
  continues from there, also after the computer restarts; **Stop** deletes the unfinished download. While a job waits for a download it cannot be paused, and
  stopping it asks first because the job stops too. A failed download shows **Retry** and resumes from where it stopped.
- **Pause new work** stops new jobs until you resume, for an hour, or until tomorrow morning; jobs already running keep going.
- The **...** menu has Open OccipLab, Run checks, Show logs, the theme (System, Light or Dark, kept per Windows user) and **Detach this computer...**, which asks for
  an administrator (the Windows prompt), forgets this computer's credential and returns the window to Not paired. If you refuse the prompt, nothing changes.
- If the service is not running, the window says so and **Start it** asks Windows for an administrator and starts it.

## Building and trying it

```
dotnet build -warnaserror
dotnet test
build/publish.ps1 -Version 0.1.0 -ApiUrl https://<the environment's API address>   # the address is built into the program; Windows: single-file executables, the MSI and OccipLabConnectorSetup-<version>.exe in build/ (-SkipBundle: the MSI only)
```

To try it against a local API without the installer: build a bundle with `scripts/bundle/build_local.py` in the infrastructure repository (it signs
with a throwaway key), then

```
occiplab-connector run --dev --api http://localhost:8000 --trusted-key-file <build-local>/dev-keys/public-key.b64
```

`--dev` announces itself in the log on every start; without it an http address, a loopback address and a user-supplied key file are refused.

## How it stays safe

- Outbound HTTPS only; the tray talks to the service over a local pipe that only people signed in at the machine can open, and both sides check who
  is on the other end.
- Only a signed runtime bundle is ever run: the manifest signature, each layer's SHA-256 and the version are checked before anything is unpacked, and
  the worker is started in a sandbox with a clean environment, its run folder deleted afterwards.
- A credential, run token or bundle key is a `Secret` that prints as `<hidden>`; the log is sanitized.

Rules for working here are in the workspace: `docs/repositories/occiptera-cv-connector.md`. This repository carries no assistant
instruction files.

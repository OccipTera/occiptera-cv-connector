# Contributing

The connector is a .NET 10 solution. The design is in the workspace repository, `docs/design/local-compute/` (04 is this program, 02 the API
it calls, 06 security); the rules for working here are `docs/repositories/occiptera-cv-connector.md`.

## Build and test
```
dotnet build -warnaserror
dotnet test
```
Tests need no GPU and no network: the API, the process runner, the GPU probe, the clock and the secret store are interfaces
(`src/OccipLab.Connector.Core/Platform`) with fakes in the tests. Tests that need Windows are skipped on Linux.

## Layout
- `src/OccipLab.Connector.Core`: no OS specifics. The wire models and the API interface (`Api/`), the platform interfaces (`Platform/`), the `Secret`
  type for anything that must never be printed or logged (`Security/`), and the work loop, configuration and bundle verification as they arrive.
- `src/OccipLab.Connector.Platform`: the Windows and Linux implementations of those interfaces (secret store, process sandbox, GPU probe, paths, power).
- `src/OccipLab.Connector.Runtime.Native`: downloads, verifies and unpacks a runtime bundle and starts the worker from it.
- `src/OccipLab.Connector.Cli`: the `occiplab-connector` executable (commands and the service host).
- `src/OccipLab.Connector.Tray`: the WPF tray (a themed flyout, the pairing and checks windows, the main window); view models hold the logic and the windows are thin.
- `installer/`: the WiX MSI, the setup.exe's bootstrapper application and its Burn bundle; `build/publish.ps1` publishes the executables and builds the MSI and `OccipLabConnectorSetup-<version>.exe` (`build/build-bundle.ps1`; `build/sign.ps1` signs, only when a certificate is given). `.github/workflows/installer.yml` tests install, upgrade and uninstall of both on a release tag or by hand (`build/check-setup.ps1`).
- A release is started by hand: Actions, Release, Run workflow, on `development` (target `dev` or `prod`, optional version). It checks, builds, tags the built commit (an annotated tag, made through the API) and makes a draft release; publishing the draft is a person's step. Do not tag or push a tag yourself.
- `tests/`: xUnit projects.

## Rules that matter
- A credential, a run token or a bundle key is a `Secret`, never a `string`: printing it shows `<hidden>`, and reading it (`Reveal()`) is the one place
  to review. Never put one in a log line, an exception message, a file or an environment variable.
- Never put a signed link's query string in a log line.
- The connector knows no workload. It acts on an assignment's role, version, GPUs, limits and the fixed environment names.
- Warnings are errors. Name tests as sentences.

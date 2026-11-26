# occiptera-cv-connector

The Foundry Connector: a small program a user installs on their own computer so CV Foundry can run tracking, re-anchoring and
training on their NVIDIA GPU instead of the cloud. It pairs once with a code from the web app, then only ever calls out to the
API over HTTPS (nothing connects in), takes the work the API gives it, runs it in a sandboxed worker process from a signed
runtime bundle, and reports back. The results land in the app exactly as if the cloud had run them.

- **Design:** the workspace's `docs/design/local-compute/` (04 is this program; 02 is the API it calls; 06 is security).
- **Stack:** .NET 10 (C#); on Windows a Windows Service, a WinForms tray and a WiX installer; on Linux a systemd service.
- **Status:** the repository was just created; the solution, the service, the tray and the installer follow in pull requests.

Rules for working here are in the workspace: `docs/repositories/occiptera-cv-connector.md`. This repository carries no assistant
instruction files.

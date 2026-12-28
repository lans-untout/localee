# Localee

Local-only Windows operations dashboard (WPF + headless CLI) for multi-app, multi-server, multi-environment deployments over SSH with a local encrypted secret store, remote concurrency locks, drift detection, backups, certificates, Nginx maintenance, diagnostics, fleet actions, and portability.

See [PLAN.md](PLAN.md) for the full plan and [ARCHITECTURE.md](ARCHITECTURE.md) for the technical architecture.

## Solution layout

- `src/Localee.Core` — domain models, secret refs/generator/redaction (chunk-boundary-safe), settings validation, dotenv/unified diff, cross-env diff, drift analyzer, declarative pipeline engine, built-in templates, interfaces.
- `src/Localee.Store` — versioned atomic `workspace.json` (with secret-leak guard), encrypted `secrets.vault` (DPAPI + optional master password PBKDF2-SHA512/AES-256-GCM), redacted JSONL runs/audit, config snapshots, encrypted portable bundles, self-backup, notifications.
- `src/Localee.Executors` — SSH.NET transport (host-key pinning/TOFU, jump hosts, pooling, SFTP atomic 0600 writes, secret temp-env cleanup), remote locks, tunnels, Windows Terminal launcher, HTTP/TLS/DNS probes, GHCR/GitHub read-only clients, Docker Compose, deploy/rollback/promote, config, drift, certs, Nginx/maintenance, Postgres, backups/restore drills, systemd timers, baseline audit/metrics, redacted diagnostics zip, bootstrap, fleet/reboot, secret rotation, runtime composition root.
- `src/Localee.Cli` — `localee` headless companion using the same core (deploy, rollback, restart, logs, backup, cert-check, cert-renew, bootstrap, drift, diagnostics, tunnel, maintenance, timers, audit, fleet, vault).
- `src/Localee.App` — WPF MVVM desktop app with status dashboard, inventory, deploy/promotion, control/logs/tunnels, config/Nginx maintenance, certs/DNS, backups/DB/timers, bootstrap/fleet, secrets vault, audit/settings, FR/EN, light/dark, tray scheduler with wake catch-up, idle vault lock, keyboard shortcuts.
- `tests/` — `Localee.Core.Tests`, `Localee.Store.Tests`, `Localee.Executors.Tests` (includes CLI tests), `Localee.Integration.Tests` (real OpenSSH server fixture over SSH/SFTP/forwarding).

All code adheres to strict conventions: `<Nullable>disable</Nullable>`, `<ImplicitUsings>disable</ImplicitUsings>`, `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`, mandatory braces (`IDE0011 = error`), see `.opencode/skills/csharp-conventions/SKILL.md`.

## Build

```powershell
dotnet build Localee.sln --nologo
```

## Test

Unit tests run anywhere with .NET 10:

```powershell
dotnet test tests/Localee.Core.Tests/Localee.Core.Tests.csproj
dotnet test tests/Localee.Store.Tests/Localee.Store.Tests.csproj
dotnet test tests/Localee.Executors.Tests/Localee.Executors.Tests.csproj
```

Integration tests spin up an isolated local `sshd` on a random loopback port. Inside a Linux container with `openssh-server`:

```bash
apt-get update && apt-get install -y openssh-server openssh-client
dotnet test tests/Localee.Integration.Tests/Localee.Integration.Tests.csproj
```

## Run

```powershell
# Desktop app
dotnet run --project src/Localee.App

# CLI
dotnet run --project src/Localee.Cli -- --help
dotnet run --project src/Localee.Cli -- status
dotnet run --project src/Localee.Cli -- deploy kissidougou@prod --tag <tag> --dry-run
```

Local state lives under `%LOCALAPPDATA%\Localee\` (override with `LOCALEE_HOME`). Secrets live only in `secrets.vault`; `workspace.json` contains only `${secret:...}` references. No server or credential data belongs in git.

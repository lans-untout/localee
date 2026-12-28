# Localee — Architecture

Companion to [PLAN.md](PLAN.md). This document describes the technical architecture, contracts, storage layouts, security model, and a critical architecture review. Scope is the v1 defined in PLAN.md §3–§4.

## 1. System context

Localee is a **local-only** Windows desktop app (WPF) plus a headless CLI sharing one core library. It operates remote Linux servers exclusively over SSH; **no agent/service is installed** on managed servers. GitHub is used only for CI/image build + GHCR pull (read-only token) and optional read-only commit/PR metadata for release notes.

```
┌─────────────────────────── Operator Windows machine ───────────────────────────┐
│  Localee.App (WPF/MVVM)            Localee.Cli                                 │
│        └──────────────┬──────────────────┘                                    │
│                Localee.Core (use cases, models, settings, pipeline, diffs,    │
│                drift, redaction, secret lifecycle, diagnostics)               │
│        ┌──────────────┼───────────────┬─────────────────┐                     │
│  Executors (interfaces)           Store (local)        Probes                   │
│  SSH/SFTP/tunnels, compose,        workspace.json,     HTTP/TLS/DNS,           │
│  certbot, nginx, postgres,         secrets.vault,      GHCR, GitHub            │
│  systemd timers, backups,          runs/*.jsonl,       (read-only)             │
│  metrics, terminal launcher        snapshots, backups                          │
└────────────────────────────────────────┬──────────────────────────────────────┘
                                         │ SSH (keys/agent, pinned host key, optional jump host)
                                         ▼
┌────────────────────────── Managed Linux servers ───────────────────────────────┐
│  sshd · docker + compose · nginx · certbot · systemd timers (installed by      │
│  Localee) · shared Postgres (untout-postgres on docker network) · volumes      │
│  Per-env state dir: <deploy-path>/.localee/{release.json,snapshots/,backups/}  │
│  and <deploy-path>/.localee.lock                                               │
└────────────────────────────────────────────────────────────────────────────────┘
```

## 2. Solution layout

```
Localee.sln
src/
  Localee.Core/        models, settings schemas, validators, pipeline engine, diff/drift,
                       secret refs/redaction, secret generator, diagnostics models, interfaces
  Localee.Executors/   SSH.NET implementation, compose/certbot/nginx/postgres/systemd/timer
                       executors, backup/rclone, metrics, probes (HTTP/TLS/DNS), GHCR/GitHub,
                       tunnel manager, terminal launcher, lock manager
  Localee.Store/       workspace JSON, encrypted vault (DPAPI + AES-GCM), run/audit JSONL,
                       config snapshots, self-backup
  Localee.App/         WPF MVVM views/viewmodels, background job queue, tray icon, scheduler
                       (wake catch-up), toast notifications, dialogs (diff/confirm/diagnostics)
  Localee.Cli/         commands: deploy, rollback, restart, status, logs, backup, cert-check,
                       bootstrap, drift, diagnostics, tunnel; shares Core/Executors/Store
tests/
  Localee.Core.Tests/        unit tests (redaction, settings, diff/drift, pipeline, secret generator)
  Localee.Store.Tests/       vault/DPAPI round-trips (Windows), workspace/run persistence
  Localee.Executors.Tests/   integration against local sshd + docker test containers
  Localee.Integration.Tests/ backups/restore, locks, drift, timers, diagnostics redaction
```

Dependencies (all justified in `Directory.Packages.props`): `SSH.NET` (streaming exec, SFTP, port forwarding, host-key verification, jump host), `YamlDotNet` (compose/YAML), `CommunityToolkit.Mvvm` (WPF MVVM), `System.Security.Cryptography.ProtectedData` (DPAPI). Everything else uses BCL (`HttpClient`, `SslStream`, `System.Text.Json`, `Process`).

## 3. Data model (local workspace)

Stored as `%LOCALAPPDATA%\Localee\workspace.json` (no secrets; encrypted vault separate).

```jsonc
{
  "version": 1,
  "servers": [{
    "id": "kisous-infra", "alias": "kisous-infra", "host": "100.70.126.53", "port": 22,
    "username": "root", "keyRef": "ssh-key:kisous_infra", "hostKeyFingerprint": "SHA256:…",
    "jumpHostId": null, "tags": ["prod", "hetzner-hel1"]
  }],
  "apps": [{
    "id": "kissidougou", "name": "Kissidougou.com",
    "settingsSchema": "compose-app/v1",
    "deploySteps": ["preflight", "backup", "pull", "up", "wait-healthy", "smoke", "prune"],
    "templates": ["nginx-site", "systemd-backup-timer"]
  }],
  "environments": [{
    "id": "kissidougou@prod", "appId": "kissidougou", "serverId": "kisous-infra", "name": "prod",
    "deployPath": "/mnt/untout/kissidougou-platform",
    "composeProject": "kissidougou-prod", "composeFile": "infra/docker/docker-compose.prod.yml",
    "envFile": ".env.prod",
    "images": { "backend": "ghcr.io/lans-untout/kissidougou-api", "worker": "…-worker", "frontend": "…-web" },
    "domains": ["kissidougou.com"],
    "services": [{ "name": "backend", "container": "kissidougou-prod-backend", "health": "healthy" }],
    "healthUrls": ["https://kissidougou.com/health"], "smokeUrls": ["https://kissidougou.com/"],
    "settings": { "composeArgs": ["-p", "kissidougou-prod"], "envVars": { "DATABASE_URL": "${secret:kissidougou/prod/DB_PASSWORD}" } },
    "backupPolicy": { "postgresContainer": "untout-postgres", "databases": ["kissidougou_app"], "volumes": ["untout-infra_minio_data"], "paths": ["/etc/letsencrypt"], "keepDays": 14, "offsiteS3": "hetzner:untout-backups" },
    "timerPolicy": { "backupSchedule": "*-*-* 03:15:00", "certSchedule": "*-*-* 04:30:00" },
    "maintenance": { "enabled": false, "allowIps": [] },
    "release": { "tag": "59f45da", "digests": { "backend": "sha256:…" }, "deployedAt": "…", "configHashes": { ".env.prod": "sha256:…", "compose": "sha256:…", "nginx": "sha256:…" } }
  }],
  "secretMeta": [{ "id": "kissidougou/prod/DB_PASSWORD", "scope": "env:kissidougou@prod", "versions": [{ "at": "…", "note": "init" }], "expiresAt": null }]
}
```

**Secrets** live only in `secrets.vault` keyed by `secretMeta.id`; settings reference `${secret:…}`; vault values are resolved at execution time and never serialized into workspace/logs.

**Remote state** per environment under `<deployPath>/.localee/`:
- `release.json` — last deployed release (tag, per-service image IDs/digests, timestamps, config hashes, operator host, last run id)
- `snapshots/<ts>/` — pre-change copies of `.env.prod`, compose override, nginx site, with manifest
- `backups/` — local dump manifests (actual archives under `/mnt/untout/backups` or configured path)
- `tunnels/` not needed (tunnels are local processes)
- `<deployPath>/.localee.lock` — remote lock file (content: `host`, `pid`, `runId`, `acquiredAt`, `expiresAt`)
- Server timer units installed/audited at `/etc/systemd/system/localee-backup-<env>.service|.timer`, `localee-cert-<env>.service|.timer`
- Maintenance marker managed at nginx site config/snippet (no app-side state)

## 4. Executor interfaces (key contracts)

- `ISshExecutor`: connect (host-key policy pin/verify, key/passphrase/agent, jump chain), `ExecAsync(script, timeout, onOutput, ct) → exit/stdout/stderr`, SFTP `Read/WriteAtomic(chmod)`, `OpenLocalForward(localPort, remoteHost, remotePort)` returning handle with auto-teardown, `Dispose`/pooling keep-alive.
- `IRemoteCommands` (built on ISshExecutor): systemctl, docker/compose, certbot, nginx, psql via `docker exec`, tar/rclone, `flock` lock acquire/release, timer install/status.
- `IDeployExecutor`: preflight, backup, pull, up, waitHealthy, smoke, prune, rollback, recordRelease.
- `IConfigManager`: fetch/diff/validate/backup/write atomic/rollback; computes config hashes.
- `IDriftDetector`: compare live image digests, env/compose/nginx hashes, expected vs running containers, orphan services; returns categorized drift report.
- `ICertificateManager`: local TLS probe + remote `certbot certificates`; dry-run/renew; reload nginx; history.
- `IBackupManager`: postgres `pg_dump` (custom format), volume/bind tar (quiesce `docker compose stop` or documented hot-snapshot caveat), `/etc/letsencrypt`, rclone/S3 sync, list/verify/restore-to-scratch.
- `IDiagnosticsCollector`: redacted zip (compose ps/inspect, container logs tail, nginx error/access tail, df/free/uptime, last run summary, config diff).
- `ISecretLifecycle`: CSPRNG generation, where-used query, expiry tracking, guided rotation (update vault + update remote env/db + restart + verify).
- `IRegistryClient`/`IReleaseNotes`: GHCR tags/digests (read:packages), GitHub compare/commits between deployed tag and target (read-only contents:read token), no writes.
- `IDnsProbe`: A/AAAA/CNAME/CAA resolution vs target IP; optional MX/SPF/DKIM checks.
- `ITunnelManager`: choose port mappings (localhost only), spawn local-forward, display `localhost:port`, auto-close on window/exit.
- `ITerminalLauncher`: launch `wt.exe` with ssh args (jump key) or `docker exec -it` command.
- `IScheduler` + `ITimerManager`: local tray scheduler (missed-run catch-up) and server systemd timer install/audit/last-run.

## 5. Key flows

**Deploy(app@env, tag/digest)**
1. Resolve target release (tag/digest) + release-note/commit diff + cross-env config/secret-key diff (staging vs prod) shown in confirm dialog.
2. Acquire remote lock (atomic `mkdir`/`flock` with TTL, host+runId; abort if locked).
3. Preflight: SSH/host-key, disk/mem, env file + required secrets resolved, registry auth, DNS checks (if configured).
4. Optional pre-deploy DB + volume backup.
5. Snapshot remote config files; optional compose/env update (backup + atomic write + hashes).
6. `docker compose pull` → `up -d --remove-orphans` → wait health (per container) → smoke URLs → record `release.json` + audit; prune images.
7. On failure: stop, offer rollback to previous release/snapshot; save diagnostics bundle; release lock.

**Config edit**: fetch remote file → diff against local/current → validate (`nginx -t`, dotenv schema) → backup snapshot → atomic write (0600 env) → recompute hash → optional reload/restart → audit; rollback via snapshot.

**Certificates**: local TLS expiry probes + remote `certbot certificates` → days-left table → dry-run renewal → real renew → nginx reload → verify new expiry → audit + toast on thresholds.

**Bootstrap**: DNS preflight → OS baseline audit → directory layout → `.env.prod` template (generated secrets + prompted values) → DB role/database creation → network/GHCR token → nginx site from template (test/reload) → compose pull/up → smoke → certbot → install systemd backup/cert timers → record release.

**Drift detection**: periodic/manual compare `release.json` image digests vs `docker inspect` running image IDs; config hashes vs remote files; expected service containers vs actual running/untracked; produce per-env drift badge + diff.

**Maintenance mode**: toggle nginx snippet/service returns 503 (optional allowlist via real client IP), snapshot original config, reload, verify; disable restores snapshot + reload.

**Server reboot (safe)**: lock affected apps → `docker compose stop` in dependency order → `reboot` → wait for SSH port → wait Docker/containers healthy → verify smoke → release locks.

**Tunnel/Terminal**: open local-only `-L` mapping (e.g. `127.0.0.1:55432→untout-postgres:5432`) via jump-capable SSH; copyable connection string; auto-close on app exit. Terminal launcher opens `wt.exe` with generated `ssh`/`docker exec` command (no generated secrets in args).

**Scheduler**: local timer service in tray computes next runs (health, cert, backup, drift) with catch-up after sleep; server-side timers independently perform nightly backup/cert renew and write status stamps in `<deployPath>/.localee/timers/<name>.json`; Localee audits last-run timestamps/status and alerts on staleness/failure.

## 6. Security & safety model

- Secrets encrypted at rest: DPAPI CurrentUser wrapping key; optional master password derives AES-256-GCM key (PBKDF2/Argon2; unlock prompt on start/idle lock). Vault export always encrypted; self-backup snapshots encrypted.
- Redaction at executor boundaries: all stdout/stderr, command echoes, diagnostics files and UI logs pass a redactor seeded with resolved secret values and sensitive patterns (`*TOKEN*`, `*KEY*`, `*SECRET*`, `*PASSWORD*`, URLs with credentials). Automated tests ensure no plaintext secrets in logs/zip.
- Secrets passed to remote via 0600 temp env file/stdin, never argv; remote temp files cleaned; `umask 077`.
- SSH: host-key fingerprint pinned per server (TOFU first connect with explicit verification), key files referenced (not stored inline), passphrases in vault, optional agent, jump host support, connection keep-alive; tunnels bind `127.0.0.1` only.
- Remote concurrency: `.localee.lock` created atomically (`flock`/`mkdir`) with host+runId+expiry; stale-lock expiry and manual break with audit; App/CLI/second machine all honor it.
- Least-privilege tokens: GHCR `read:packages`, GitHub `contents:read` only; no server identifiers in git/GitHub.
- Confirmations for destructive actions (rollback, prune, restore, reboot, stop stack, maintenance, remote file write), dry-run preview for every pipeline, confirmation dialog shows tag/digest/diff.
- Audit trail: local JSONL for every run/action with redacted command/result, actor (local user/host), app/env/server, timestamp; exportable.
- No telemetry/analytics; no third-party calls except GHCR/GitHub (configured) and server SSH.

## 7. Error handling, concurrency, and reliability

- Pipeline steps declarative with timeout, cancellation, expected exit/status; failure stops pipeline unless `continueOnError`; idempotent steps; per-step live output channel bounded (ring buffer + file).
- UI: async/await off the UI thread, cancellation tokens per run, one active run per env (local semaphore) + remote lock; operations on different envs parallel.
- Connection pooling per server; reconnect/backoff for transient SSH; timeouts on every remote command; host unreachable → clear error + cached last-known status.
- State consistency: writes atomic (remote tmp+rename, local temp+replace); snapshots before mutation; release record only after health/smoke success.
- Versioning: `workspace.json`/vault/db schema versioned with migrations; CLI and App share lock/version checks.

## 8. Architecture review & assessment

**Strengths**
- Very small trust surface: no server metadata/secrets in GitHub, no remote agent, Git role limited to image build + read-only metadata.
- Local encryption + redaction + host-key pinning + remote lock directly address single-operator risks.
- Remote state directory + release/config hashes makes drift and rollback tractable without a control plane.
- Reusing one Core/Executors library for WPF and CLI gives emergency fallback and makes automated integration tests feasible.
- Agentless server-side timers solve the laptop-sleep problem while keeping monitoring local.

**Risks / open points**
1. **Scope size vs solo build:** full feature set (fleet ops, diagnostics, DNS, OS hygiene, secret rotation, nginx manager, DB ops, WPF+CLI) is large; milestone slices in PLAN.md §6 must stay strict. MVP should ship Phase 1–2 before Phase 3–4 polish.
2. **Windows-only control plane / vault:** DPAPI ties vault to one Windows user on one machine; export/import + self-backup mitigate but losing master password/DPAPI profile loses vault. Document recovery; recommend mandatory encrypted export after first setup.
3. **SSH dependency choice:** SSH.NET lacks some OpenSSH niceties (ProxyJump config/agent nuances, FIDO keys); if FIDO/agent needed, wrap system OpenSSH or support both. Start with SSH.NET, keep `ISshExecutor` abstraction.
4. **Root SSH:** current infra uses root; prefer a dedicated deploy user with limited sudo (docker/systemctl/nginx/certbot) or at least strong key passphrase + pinned host key; Localee should support per-server privilege model.
5. **Volume backup consistency:** tarring live volume files can be inconsistent; need documented quiesce (stop dependent containers) or app-specific dump hooks; restore validation required.
6. **Server-side timers security/audit:** installed units execute secrets from server env; Localee must template safely (no secrets in unit files), track installed version, and surface drift (timer edited/removed).
7. **Maintenance allowlist behind proxy:** real client IP comes via nginx real-IP headers; must use trusted forwarded IP not socket IP; verify per host nginx config.
8. **GHCR/GitHub tokens:** read-only PATs expire; expiry tracking + failure fallback (digest already pinned on server) needed; never allow Localee to push images.
9. **WPF UX for long operations:** streaming logs/large diagnostics in UI need bounded buffers/virtualized lists; avoid blocking dispatcher; MSIX/signing packaging and self-update are extra tasks (consider simple zip/installer for v1).
10. **Testing infra:** integration tests need local sshd/docker fixture (Linux) or Windows OpenSSH test server; plan a `docker compose -f tests/...` harness so SSH/executors/lock/renew/backup flows are tested without production servers.
11. **Secrets in remote env vs DB rotation:** changing DB password requires updating both remote `.env.prod` and Postgres role atomically (with restart) — guided rotation must order steps and verify rollback.
12. **Conflict model:** remote lock TTL vs long deploys/backups; renew lease during long steps; on crash, stale lock detection must be safe and auditable.

**Recommended adjustments before coding**
- Build Phases 1–2 first (inventory/SSH/vault/deploy/rollback/status/logs) as the concrete MVP; keep §4 features in the same architecture but deliver incremental releases.
- Freeze remote layout conventions (`.localee/release.json`, `.localee.lock`, `.localee/snapshots|backups|timers`) and JSON schema versions now; add tests for lock and drift early.
- Support both key-based root and dedicated sudo deploy user in `Server` model.
- Make encrypted self-backup + workspace export required in onboarding (not optional).
- Keep all remote operations expressed as declarative steps so CLI/WPF/tests share one implementation and dry-run/diagnostics are automatic.

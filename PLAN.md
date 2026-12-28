# Localee — Local Operations Dashboard (Plan)

Local-only Windows desktop companion (WPF) for deploying and operating self-hosted apps across multiple servers and environments without storing any server or credential information in GitHub. GitHub's role is reduced to CI + image building/pushing (GHCR); Localee runs deployment over SSH from the operator's machine.

**Scope rule:** every feature in §3 (core requirements) and §4 (additional features) is part of the initial Localee build. Nothing in §4 is optional/deferred unless explicitly marked *(later)*.

## 1. Goals / non-goals

**Goals**
- One local app to manage all self-hosted apps (Kissidougou, untout-infra, silatigui, sayphonics, devdeter, …), multiple servers, multiple environments (prod/staging/dev).
- No server IPs, SSH keys, provider credentials or app secrets in GitHub repos or Actions.
- Encrypted local secret store; typed per-app/per-env settings; remote config read/update; deploy, rollback, restart, logs; certificate checks/renewal; from-scratch environment bootstrap.
- Complete operational surface from v1: backups/restore, health/alerts, audit/logs, nginx/DB management, release promotion, SSH inventory, safety controls, portability + CLI, templates, status page, notifications, localization/theme.
- Safe by default: explicit confirmations, dry-run, redacted logs, audit trail.

**Non-goals (v1)**
- No cloud-hosted control plane, no multi-user/web dashboard, no agent installed on servers.
- No Kubernetes/Ansible replacement; shell/SSH + `docker compose` + files only.
- No secret sync to GitHub.

## 2. Core concepts

| Concept | Description |
|---|---|
| **App** | A deployable stack (compose project) with settings schema, deploy steps, config files, health/smoke checks, optional runbook/checklist and templates. |
| **Server** | SSH endpoint (alias, host, port, user, key/passphrase, pinned host-key fingerprint, optional jump host, tags). |
| **Environment** | An app × server binding (`kissidougou@prod` on `kisous-infra`), with its own settings, secret refs, remote path, compose file, env file, domains, backup policy. |
| **Release** | Immutable image tag/digest set (from GHCR) + config version; what was deployed and when. |
| **Secret** | Named encrypted value (global/app/env scoped) referenced from settings; never rendered in logs/UI except masked/revealed with audit. |
| **Run** | One execution of an action (preflight → steps → checks → result), with live log, audit entry, rollback info. |

## 3. Core features (required)

0. **Multi-app / multi-server / multi-env**
   - Inventory tree: Apps → Environments → Server; app catalog, server catalog, environment matrix.
   - Per-environment compose file/project name/path/domain/health endpoints; dependency ordering between stacks (e.g., `untout-infra` before apps).
   - Dashboard showing every app×env health at a glance.

1. **Local secret store**
   - Encrypted at rest with Windows DPAPI (`CurrentUser`) and optional master password (AES-GCM wrapping key); file under `%LOCALAPPDATA%\Localee\`.
   - Named secrets + references (`${secret:kissidougou/prod/DB_PASSWORD}`), versioning/rotation history (metadata only), reveal with re-auth/confirmation, masked by default.
   - Redaction filter applied to all logs/command output; secrets never passed on remote command lines (temp env file `umask 077` or stdin).
   - Export/import encrypted vault for laptop migration; optional Windows Credential Manager integration.

2. **Per-environment platform settings**
   - Typed settings schema per app/template (paths, project name, compose file, env file, GHCR image repos/tag, domain, health/smoke URLs, backup policy, cert domains, service names, restart order).
   - Template variables/placeholders, validation, and diff against current remote values.
   - Remote config file management: view/edit `.env.prod`, compose overrides, nginx site configs with unified diff preview, automatic timestamped backup before write, atomic write (`tmp` + `mv`, `chmod 600` for env), rollback to previous version.
   - Local workspace store in JSON (no secrets) — app/server/env definitions stay on your machine, not in repo.

3. **Deployment**
   - Pull immutable image tags/digests from GHCR (read-only token stored as secret); pick release, show digest, require explicit confirm.
   - Preflight checks: SSH connectivity + host-key verification, disk/memory, registry auth, remote path/env file presence, required secrets filled, DB reachable.
   - Step pipeline: optional DB backup → git/compose sync → `docker compose pull` → `up -d --remove-orphans` → wait healthy → smoke checks (HTTP status/content) → prune; per-step timeout, live log, cancel, clear failure diagnosis.
   - Rollback: redeploy previous release tag and/or restore previous env/compose snapshot; history of releases/settings per env; dry-run mode showing planned commands without executing.

4. **Remote control**
   - Restart/reload specific services, start/stop stack, view `docker compose ps`/inspect, container health/restart counts.
   - Streaming logs per container/service with search/filter, pause, copy/save (redacted).
   - Image cleanup/prune, disk usage overview, optional allowlisted maintenance commands.

5. **Certificates**
   - Scan TLS expiry for every configured domain (local TCP probe) + certbot state on server (`certbot certificates`).
   - Days-left table with thresholds/alerts (e.g., 21/7 days), distinct color states.
   - Trigger `certbot renew --dry-run`, then real `certbot renew`, reload nginx, verify new expiry; store run log/history.

6. **Environment bootstrap**
   - Idempotent wizard to initialize a new environment from scratch: directory layout, `.env.prod` placeholder template with generated/prompted values, DB/role creation on shared Postgres, docker network check, GHCR read-token config, nginx site from template, compose pull/up, smoke test, cert request.
   - Resumable steps, dry-run, never overwrite existing files without backup/confirmation.

## 4. Additional features (required for v1)

- **Backups & restore**: pre-deploy automatic Postgres dump (and manual/scheduled), encrypted/off-site sync (rclone/S3), retention policy, backup listing & verification, restore to scratch DB drill.
- **Health & alerts**: per-server reachability, CPU/RAM/disk, Docker health, HTTP/TLS probes, cert expiry; Windows toast notifications for failures, expiring certs, unhealthy containers, disk thresholds; background scheduled checks (cert daily, backup, health).
- **Logs & audit**: local audit trail (who/when/what command + result, secrets redacted), exportable run reports, per-run live log buffer.
- **Nginx/reverse-proxy manager**: site templates, config test (`nginx -t`), reload, backup/rollback, upstream mapping, optional micro-cache config, trusted country header/GeoIP settings.
- **Database operations**: connection test, migration status, slow/locks summary, pre-deploy backup/restore, ad-hoc read-only queries.
- **Release/channel management**: list GHCR tags, staging→prod promotion, pin digest, retention/cleanup of old images, notification when newer image exists (no auto-deploy).
- **Server inventory & SSH**: host-key pinning (TOFU + manual verify), SSH keys with passphrase, jump/bastion host support, connection pooling/keep-alive, known_hosts management, per-server tags.
- **Safety/security**: destructive-action confirmations, dry-run everywhere, optional master-password lock + idle screen lock, secret reveal audit, no telemetry, automated log redaction tests.
- **Workspace portability & CLI**: encrypted export/import of workspace (apps/servers/envs + vault) for new laptop; headless CLI (`localee deploy app@env --tag …`) backed by the same core library for emergency/scripted use.
- **Templates & extensibility**: app templates (compose stack, static site, infra) with placeholders; custom deploy/check step definitions per app; per-env runbooks/checklists shown in UI.
- **Status page**: global overview of apps × envs, last deploy, current release tag, cert days-left, backup age, server disk/CPU/mem; quick actions (deploy, restart, logs, rollback).
- **Notifications history**: in-app notification center + desktop toasts; *(later)* optional email/webhook.
- **Localization/theme**: FR/EN UI, light/dark, keyboard shortcuts.

## 5. Technical architecture

- **Stack**: .NET 10 WPF, MVVM (CommunityToolkit.Mvvm or minimal own base), `System.Text.Json` state, DPAPI (`ProtectedData`) for secrets, SSH via SSH.NET or OpenSSH process wrapper (prefer SSH.NET for streaming/exit codes/host-key verification; justify dependency), YamlDotNet for compose/YAML, TLS probe via `SslStream`.
- **Layers**: `Localee.Core` (models, settings schemas, validators, step pipeline, redaction, secret store interface) · `Localee.Executors` (SSH runner, Docker Compose, Certbot, Nginx, Postgres, HTTP/TLS probes, GHCR, rclone/S3 backup) · `Localee.Store` (workspace JSON, encrypted vault, run/audit logs, snapshots) · `Localee.App` (WPF views/viewmodels, job scheduler, notifications) · `Localee.Cli` (headless companion sharing Core/Executors).
- **Execution model**: declarative step pipelines (`Step { name, timeout, run, expect, rollback? }`); background execution with live output, cancellation, per-step status; argument arrays/heredocs (no shell interpolation of secrets); remote temp files 0600 and cleaned up.
- **Local storage**: `%LOCALAPPDATA%\Localee\workspace.json` (no secrets), `secrets.vault`, `runs/*.jsonl`, `logs/`, `backups/` config snapshots. Nothing in git.
- **Security posture**: secrets only local; SSH keys file refs with passphrases via DPAPI; host-key pinning; output redaction everywhere; per-env operation serialization; audit recorded; no telemetry.

## 6. Delivery phases (all v1 scope)

1. **Foundation**: workspace model + WPF shell, SSH runner with host-key pinning/jump host/pooling, local encrypted secret store + redaction, inventory (apps/servers/envs), connection test, log viewer, audit/runs store.
2. **Deploy & control**: release tag/digest picker + GHCR listing/pinning, preflight checks, deploy pipeline (backup→pull→up→healthy→smoke→prune), rollback/history, dry-run, restart/status/health, logs streaming, image cleanup, status page skeleton, CLI deploy command.
3. **Config, certs, alerts**: settings schema/validation/diff, remote file read/edit with backup+atomic write+rollback, cert scan + certbot dry-run/renew + nginx reload, TLS/HTTP probes, scheduled health/cert checks, Windows toasts + notification center + audit export.
4. **Bootstrap & ops**: new-env wizard (dirs/env template/DB role+database/network/GHCR token/nginx site/compose up/smoke/cert), DB operations (connection/migrations/locks/read-only queries), backups (manual/scheduled/pre-deploy, listing, verification, off-site S3/rclone sync, restore-to-scratch drill), nginx manager (templates/test/reload/backup/cache/GeoIP header), server metrics (CPU/RAM/disk).
5. **Polish & portability**: staging→prod promotion, new-image notices, workspace encrypted export/import, app/custom-step templates, per-env runbooks/checklists, destructive-action confirmations + master password/idle lock, FR/EN + light/dark + shortcuts, redaction tests, acceptance pass.

## 7. Definition of done (v1)

- Every item in §3 and §4 implemented and covered by automated tests (unit for Core/Store/redaction/settings/pipeline; integration against a local SSH/Docker test server or container).
- A new server/env can be bootstrapped from the UI with no manual SSH; Kissidougou and untout-infra can be deployed, rolled back, restarted, inspected (logs/health/status), backed up/restored, cert-checked/renewed, and config files edited safely with backups.
- Secrets never appear in logs/audit/UI (masked), vault encrypted at rest, host keys pinned; destructive actions require confirmation; dry-run works for every pipeline.
- Workspace + encrypted vault export/import works; CLI can deploy/restart/status an env; no server/credential data in any git repo or GitHub.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Localee.Core.Models;
using Localee.Core.Shell;

namespace Localee.Core.Templates;

public static partial class BuiltInTemplates
{
    [GeneratedRegex(@"\{\{([A-Za-z0-9_.\-]+)\}\}", RegexOptions.Compiled)]
    private static partial Regex PlaceholderRegex();

    public static string Render(string template, IReadOnlyDictionary<string, string> variables)
    {
        return PlaceholderRegex().Replace(template, match =>
        {
            var key = match.Groups[1].Value;
            return variables.TryGetValue(key, out var val) ? val : match.Value;
        });
    }

    public static IReadOnlyList<AppTemplateDefinition> GetDefaults() =>
    [
        new AppTemplateDefinition
        {
            Id = "compose-stack",
            Name = "Docker Compose Web App",
            Kind = "compose-stack",
            Description = "Multi-service Docker Compose stack behind Nginx reverse proxy with shared Postgres.",
            ComposeTemplate = """
                services:
                  app:
                    image: {{IMAGE_REPO}}:{{IMAGE_TAG}}
                    container_name: {{COMPOSE_PROJECT}}-app
                    restart: unless-stopped
                    env_file:
                      - {{ENV_FILE}}
                    ports:
                      - "127.0.0.1:{{UPSTREAM_PORT}}:{{CONTAINER_PORT}}"
                    networks:
                      - {{DOCKER_NETWORK}}
                networks:
                  {{DOCKER_NETWORK}}:
                    external: true
                """,
            EnvTemplate = """
                # Managed by Localee for {{ENV_ID}}
                APP_ENV={{ENV_NAME}}
                APP_DOMAIN={{DOMAIN}}
                DATABASE_URL=postgres://{{DB_USER}}:{{DB_PASSWORD}}@{{PG_HOST}}:5432/{{DB_NAME}}
                APP_SECRET={{APP_SECRET}}
                """,
            NginxTemplate = RenderNginxSiteTemplate("{{DOMAIN}}", "http://127.0.0.1:{{UPSTREAM_PORT}}", "{{ENV_TOKEN}}", false, false),
            DefaultVariables = new(StringComparer.OrdinalIgnoreCase)
            {
                ["UPSTREAM_PORT"] = "8080",
                ["CONTAINER_PORT"] = "8080",
                ["DOCKER_NETWORK"] = "untout-net",
                ["PG_HOST"] = "untout-postgres"
            }
        },
        new AppTemplateDefinition
        {
            Id = "static-site",
            Name = "Static Site (Nginx)",
            Kind = "static-site",
            Description = "Static web assets served directly by Nginx with TLS and caching.",
            NginxTemplate = """
                server {
                    listen 80;
                    server_name {{DOMAIN}};
                    root {{DEPLOY_PATH}}/public;
                    index index.html;
                    include /etc/nginx/snippets/localee-maintenance-{{ENV_TOKEN}}.conf;
                    location / {
                        try_files $uri $uri/ /index.html;
                    }
                }
                """,
            DefaultDeploySteps = ["preflight", "pull", "up", "smoke"]
        },
        new AppTemplateDefinition
        {
            Id = "infra-stack",
            Name = "Shared Infrastructure Stack",
            Kind = "infra",
            Description = "Shared Postgres/Redis/MinIO infrastructure stack deployed before dependent apps.",
            DefaultDeploySteps = ["preflight", "backup", "pull", "up", "wait-healthy"]
        }
    ];

    public static string RenderNginxSiteTemplate(
        string domain,
        string upstream,
        string envToken,
        bool enableMicroCache,
        bool enableGeoIpHeader)
    {
        var microCacheBlock = enableMicroCache
            ? """
                    proxy_cache localee_microcache;
                    proxy_cache_valid 200 10s;
                    proxy_cache_use_stale error timeout updating http_500 http_502 http_503 http_504;
                    add_header X-Cache-Status $upstream_cache_status;
              """
            : string.Empty;

        var geoIpBlock = enableGeoIpHeader
            ? """
                    proxy_set_header X-Country-Code $geoip2_data_country_code;
                    proxy_set_header X-Trusted-Country $http_cf_ipcountry;
              """
            : string.Empty;

        return $$"""
            # Managed by Localee ({{envToken}})
            server {
                listen 80;
                listen [::]:80;
                server_name {{domain}};

                include /etc/nginx/snippets/localee-maintenance-{{envToken}}.conf;

                location / {
                    proxy_pass {{upstream}};
                    proxy_http_version 1.1;
                    proxy_set_header Host $host;
                    proxy_set_header X-Real-IP $remote_addr;
                    proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
                    proxy_set_header X-Forwarded-Proto $scheme;
                    proxy_set_header Upgrade $http_upgrade;
                    proxy_set_header Connection "upgrade";
            {{microCacheBlock}}{{geoIpBlock}}    }
            }
            """;
    }

    public static string RenderMaintenanceSnippet(bool enabled, IReadOnlyList<string> allowIps, string realIpVar = "$remote_addr")
    {
        if (!enabled)
        {
            return "# Localee maintenance mode: disabled\n";
        }

        var lines = new List<string>
        {
            "# Localee maintenance mode: ENABLED",
            "set $localee_maint 1;"
        };

        foreach (var ip in allowIps.Where(i => !string.IsNullOrWhiteSpace(i)))
        {
            var safeIp = ip.Trim().Replace("\"", "", StringComparison.Ordinal);
            lines.Add($"if ({realIpVar} = \"{safeIp}\") {{ set $localee_maint 0; }}");
        }

        lines.Add("if ($localee_maint = 1) { return 503 \"Service temporarily under maintenance\"; }");
        return string.Join("\n", lines) + "\n";
    }

    public static (string ServiceUnit, string TimerUnit, string UnitBaseName) RenderBackupSystemdUnits(EnvironmentDefinition env)
    {
        var token = PosixShell.SanitizeUnitToken(env.Id);
        var unitBase = $"localee-backup-{token}";
        var stampPath = PosixShell.CombineUnixPath(PosixShell.GetTimersDir(env.DeployPath), "backup.json");
        var backupDir = PosixShell.CombineUnixPath(env.BackupPolicy.BackupRootPath, token);
        var dbs = string.Join(' ', env.BackupPolicy.Databases.Select(PosixShell.Quote));
        var pgContainer = PosixShell.Quote(env.BackupPolicy.PostgresContainer ?? "untout-postgres");
        var pgUser = PosixShell.Quote(env.BackupPolicy.PostgresAdminUser);
        var keepDays = Math.Max(1, env.BackupPolicy.KeepDays);

        var rcloneLine = !string.IsNullOrWhiteSpace(env.BackupPolicy.OffsiteRcloneRemote)
            ? $" && rclone sync {PosixShell.Quote(backupDir)} {PosixShell.Quote(env.BackupPolicy.OffsiteRcloneRemote + "/" + token)}"
            : string.Empty;

        var script = $$"""
            set -euo pipefail
            mkdir -p {{PosixShell.Quote(backupDir)}} {{PosixShell.Quote(PosixShell.GetTimersDir(env.DeployPath))}}
            TS=$(date -u +%Y%m%dT%H%M%SZ)
            for DB in {{dbs}}; do
              docker exec {{pgContainer}} pg_dump -U {{pgUser}} -Fc "$DB" > {{PosixShell.Quote(backupDir)}}/"${DB}_${TS}.dump"
            done
            find {{PosixShell.Quote(backupDir)}} -type f -mtime +{{keepDays}} -delete{{rcloneLine}}
            printf '{"timer":"backup","status":"success","lastRunUtc":"%s"}\n' "$(date -u +%Y-%m-%dT%H:%M:%SZ)" > {{PosixShell.Quote(stampPath)}}
            """;

        var onelineScript = script.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "; ", StringComparison.Ordinal);

        var service = $"""
            # Managed by Localee v1
            [Unit]
            Description=Localee automated backup for {env.Id}
            After=docker.service

            [Service]
            Type=oneshot
            ExecStart=/bin/bash -c {PosixShell.Quote(onelineScript)}
            """;

        var timer = $"""
            # Managed by Localee v1
            [Unit]
            Description=Localee backup schedule for {env.Id}

            [Timer]
            OnCalendar={env.TimerPolicy.BackupSchedule}
            Persistent=true

            [Install]
            WantedBy=timers.target
            """;

        return (service, timer, unitBase);
    }

    public static (string ServiceUnit, string TimerUnit, string UnitBaseName) RenderCertSystemdUnits(EnvironmentDefinition env)
    {
        var token = PosixShell.SanitizeUnitToken(env.Id);
        var unitBase = $"localee-cert-{token}";
        var stampPath = PosixShell.CombineUnixPath(PosixShell.GetTimersDir(env.DeployPath), "cert.json");

        var cmd = $"set -euo pipefail; mkdir -p {PosixShell.Quote(PosixShell.GetTimersDir(env.DeployPath))}; certbot renew --quiet --deploy-hook 'systemctl reload nginx'; printf '{{\"timer\":\"cert\",\"status\":\"success\",\"lastRunUtc\":\"%s\"}}\\n' \"$(date -u +%Y-%m-%dT%H:%M:%SZ)\" > {PosixShell.Quote(stampPath)}";

        var service = $"""
            # Managed by Localee v1
            [Unit]
            Description=Localee automated certbot renewal for {env.Id}

            [Service]
            Type=oneshot
            ExecStart=/bin/bash -c {PosixShell.Quote(cmd)}
            """;

        var timer = $"""
            # Managed by Localee v1
            [Unit]
            Description=Localee cert renewal schedule for {env.Id}

            [Timer]
            OnCalendar={env.TimerPolicy.CertSchedule}
            Persistent=true

            [Install]
            WantedBy=timers.target
            """;

        return (service, timer, unitBase);
    }
}

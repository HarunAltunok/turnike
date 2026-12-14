using Npgsql;

namespace Turnike.Cloud.Data;

/// <summary>
/// Sıralı, yalnız ileri giden şema göçleri. Uygulanan sürüm <c>schema_migrations</c> içinde tutulur; iki süreç
/// aynı anda başlarsa danışma kilidi sırayı korur. Uygulanmış bir göçün metni değiştirilmez, yenisi eklenir.
/// </summary>
public static class Migrations
{
    /// <summary>Firma verisi taşıyan, satır düzeyi güvenlikle korunan tablolar.</summary>
    public static readonly IReadOnlyList<string> TenantTables =
    [
        "exhibitions", "tickets", "list_versions", "imports", "events", "event_conflicts", "edge_streams",
        "decisions", "ticket_state_view", "audit_log", "exhibition_authority", "authority_log", "review_items",
        "integration_requests", "accept_counters", "edge_list_status", "webhook_endpoints", "webhook_deliveries",
        "edge_health", "alarms", "exhibition_purges", "signing_keys", "signed_codes", "exhibition_checklist",
    ];

    private static readonly (int Version, string Name, string Sql)[] All =
    [
        (1, "tenancy-identity-rls", """
            -- Dizin tabloları: kimlik çözümü için firma bağlamından önce okunur, ziyaretçi verisi taşımaz.
            CREATE TABLE tenants(
                tenant_id text PRIMARY KEY,
                name text NOT NULL,
                created_at timestamptz NOT NULL DEFAULT now(),
                disabled_at timestamptz);
            CREATE TABLE exhibition_directory(
                exhibition_id text PRIMARY KEY,
                tenant_id text NOT NULL REFERENCES tenants(tenant_id),
                UNIQUE(tenant_id, exhibition_id));
            CREATE TABLE edges(
                edge_id text PRIMARY KEY,
                tenant_id text NOT NULL REFERENCES tenants(tenant_id),
                name text NOT NULL,
                api_key_hash text,
                created_at timestamptz NOT NULL DEFAULT now(),
                revoked_at timestamptz);
            CREATE TABLE edge_certificates(
                thumbprint text PRIMARY KEY,
                edge_id text NOT NULL REFERENCES edges(edge_id),
                subject text NOT NULL,
                not_before timestamptz NOT NULL,
                not_after timestamptz NOT NULL,
                created_at timestamptz NOT NULL DEFAULT now(),
                revoked_at timestamptz);
            CREATE TABLE users(
                user_id uuid PRIMARY KEY,
                tenant_id text REFERENCES tenants(tenant_id),
                username text NOT NULL,
                display_name text NOT NULL,
                password_hash text NOT NULL,
                role text NOT NULL CHECK (role IN ('platform_admin','tenant_admin','operator','viewer')),
                failed_attempts int NOT NULL DEFAULT 0,
                locked_until timestamptz,
                disabled_at timestamptz,
                created_at timestamptz NOT NULL DEFAULT now(),
                password_changed_at timestamptz NOT NULL DEFAULT now(),
                CHECK ((role = 'platform_admin') = (tenant_id IS NULL)));
            CREATE UNIQUE INDEX ux_users_username ON users(lower(username));
            CREATE TABLE sessions(
                token_hash text PRIMARY KEY,
                user_id uuid NOT NULL REFERENCES users(user_id),
                created_at timestamptz NOT NULL,
                expires_at timestamptz NOT NULL,
                last_seen timestamptz NOT NULL,
                revoked_at timestamptz,
                client_ip text);
            CREATE INDEX ix_sessions_user ON sessions(user_id);

            -- Firma verisi. Her satırda firma kimliği zorunlu; ilişkiler firma ve etkinliği birlikte doğrular.
            CREATE TABLE exhibitions(
                tenant_id text NOT NULL,
                exhibition_id text PRIMARY KEY,
                name text NOT NULL,
                time_zone text NOT NULL,
                days text[] NOT NULL,
                reentry_mode text NOT NULL,
                pending_grant_timeout_ms int NOT NULL,
                created_at timestamptz NOT NULL DEFAULT now(),
                UNIQUE(tenant_id, exhibition_id),
                FOREIGN KEY (tenant_id, exhibition_id) REFERENCES exhibition_directory(tenant_id, exhibition_id));
            CREATE TABLE tickets(
                tenant_id text NOT NULL,
                exhibition_id text NOT NULL,
                ticket_id text NOT NULL,
                external_ref text,
                code text NOT NULL,
                status text NOT NULL,
                valid_days text[] NOT NULL,
                gate_groups text[] NOT NULL,
                source text NOT NULL,
                updated_version bigint NOT NULL,
                PRIMARY KEY(exhibition_id, ticket_id),
                FOREIGN KEY (tenant_id, exhibition_id) REFERENCES exhibitions(tenant_id, exhibition_id),
                CONSTRAINT ux_tickets_code UNIQUE(exhibition_id, code) DEFERRABLE INITIALLY DEFERRED);
            CREATE UNIQUE INDEX ux_tickets_ref ON tickets(exhibition_id, external_ref) WHERE external_ref IS NOT NULL;
            CREATE TABLE list_versions(
                tenant_id text NOT NULL,
                exhibition_id text NOT NULL,
                version bigint NOT NULL,
                digest text NOT NULL,
                ticket_count int NOT NULL,
                origin text NOT NULL,
                snapshot text NOT NULL,
                created_at timestamptz NOT NULL DEFAULT now(),
                PRIMARY KEY(exhibition_id, version),
                FOREIGN KEY (tenant_id, exhibition_id) REFERENCES exhibitions(tenant_id, exhibition_id));
            CREATE TABLE imports(
                tenant_id text NOT NULL,
                exhibition_id text NOT NULL,
                file_sha256 text NOT NULL,
                version bigint,
                result text NOT NULL,
                created_by text,
                created_at timestamptz NOT NULL DEFAULT now(),
                PRIMARY KEY(exhibition_id, file_sha256),
                FOREIGN KEY (tenant_id, exhibition_id) REFERENCES exhibitions(tenant_id, exhibition_id));
            CREATE TABLE events(
                tenant_id text NOT NULL,
                event_id text NOT NULL,
                edge_id text NOT NULL,
                epoch int NOT NULL,
                seq bigint NOT NULL,
                type text NOT NULL,
                exhibition_id text NOT NULL,
                occurred_at timestamptz NOT NULL,
                payload text NOT NULL,
                received_at timestamptz NOT NULL DEFAULT now(),
                PRIMARY KEY(tenant_id, event_id),
                UNIQUE(edge_id, epoch, seq),
                FOREIGN KEY (tenant_id, exhibition_id) REFERENCES exhibitions(tenant_id, exhibition_id));
            CREATE INDEX ix_events_exhibition ON events(exhibition_id, received_at);
            CREATE TABLE event_conflicts(
                id bigserial PRIMARY KEY,
                tenant_id text NOT NULL,
                event_id text NOT NULL,
                edge_id text NOT NULL,
                seq bigint NOT NULL,
                payload text NOT NULL,
                note text NOT NULL,
                received_at timestamptz NOT NULL DEFAULT now());
            CREATE TABLE edge_streams(
                edge_id text NOT NULL,
                epoch int NOT NULL,
                tenant_id text NOT NULL,
                contiguous_seq bigint NOT NULL DEFAULT 0,
                last_seen timestamptz,
                PRIMARY KEY(edge_id, epoch));
            CREATE TABLE decisions(
                tenant_id text NOT NULL,
                exhibition_id text NOT NULL,
                attempt_id text NOT NULL,
                lane_id text NOT NULL,
                direction text NOT NULL,
                ticket_id text,
                outcome text NOT NULL,
                reason text NOT NULL,
                occurred_at timestamptz NOT NULL,
                PRIMARY KEY(exhibition_id, attempt_id),
                FOREIGN KEY (tenant_id, exhibition_id) REFERENCES exhibitions(tenant_id, exhibition_id));
            CREATE TABLE ticket_state_view(
                tenant_id text NOT NULL,
                exhibition_id text NOT NULL,
                ticket_id text NOT NULL,
                presence text NOT NULL,
                evidence text NOT NULL,
                revision bigint NOT NULL,
                verified_entries int NOT NULL,
                estimated_entries int NOT NULL,
                verified_exits int NOT NULL,
                estimated_exits int NOT NULL,
                PRIMARY KEY(exhibition_id, ticket_id),
                FOREIGN KEY (tenant_id, exhibition_id) REFERENCES exhibitions(tenant_id, exhibition_id));
            CREATE TABLE audit_log(
                id bigserial PRIMARY KEY,
                tenant_id text,
                actor text NOT NULL,
                action text NOT NULL,
                target text,
                detail text,
                client_ip text,
                at timestamptz NOT NULL DEFAULT now());
            CREATE INDEX ix_audit_tenant ON audit_log(tenant_id, at);
            """),
        (2, "authority-epoch", """
            -- Etkinlik başına karar yetkisi: dönem yalnız artar; düşük dönemli kutu giriş izni üretmez (Master 15.3).
            CREATE TABLE exhibition_authority(
                tenant_id text NOT NULL,
                exhibition_id text PRIMARY KEY,
                edge_id text NOT NULL,
                epoch int NOT NULL CHECK (epoch > 0),
                since timestamptz NOT NULL,
                source text NOT NULL,
                FOREIGN KEY (tenant_id, exhibition_id) REFERENCES exhibitions(tenant_id, exhibition_id));
            CREATE TABLE authority_log(
                id bigserial PRIMARY KEY,
                tenant_id text NOT NULL,
                exhibition_id text NOT NULL,
                edge_id text NOT NULL,
                epoch int NOT NULL,
                since timestamptz NOT NULL,
                source text NOT NULL,
                actor text NOT NULL,
                reason text,
                UNIQUE(exhibition_id, epoch),
                FOREIGN KEY (tenant_id, exhibition_id) REFERENCES exhibitions(tenant_id, exhibition_id));
            -- İnsan incelemesi gereken durumlar (yetki çakışması, kiosk kod çakışması vb.).
            CREATE TABLE review_items(
                id bigserial PRIMARY KEY,
                tenant_id text NOT NULL,
                exhibition_id text NOT NULL,
                kind text NOT NULL,
                ref text,
                detail text NOT NULL,
                created_at timestamptz NOT NULL DEFAULT now(),
                resolved_at timestamptz,
                resolved_by text,
                UNIQUE(exhibition_id, kind, ref),
                FOREIGN KEY (tenant_id, exhibition_id) REFERENCES exhibitions(tenant_id, exhibition_id));
            """),
        (3, "integration-api-webhooks", """
            -- Kayıt firması entegrasyon kimlikleri (dizin: kimlik çözümü firma bağlamından önce yapılır).
            CREATE TABLE integration_clients(
                client_id text PRIMARY KEY,
                tenant_id text NOT NULL REFERENCES tenants(tenant_id),
                name text NOT NULL,
                exhibitions text[],
                created_at timestamptz NOT NULL DEFAULT now(),
                created_by text,
                disabled_at timestamptz);
            CREATE TABLE integration_keys(
                key_id text PRIMARY KEY,
                client_id text NOT NULL REFERENCES integration_clients(client_id),
                key_hash text NOT NULL,
                created_at timestamptz NOT NULL DEFAULT now(),
                last_used_at timestamptz,
                revoked_at timestamptz);
            -- Tekrar penceresi: aynı istek anahtarı aynı sonucu döndürür, farklı içerik çakışmadır.
            CREATE TABLE integration_requests(
                tenant_id text NOT NULL,
                client_id text NOT NULL,
                idempotency_key text NOT NULL,
                request_hash text NOT NULL,
                status_code int NOT NULL,
                response text NOT NULL,
                created_at timestamptz NOT NULL DEFAULT now(),
                PRIMARY KEY(client_id, idempotency_key));
            CREATE INDEX ix_integration_requests_created ON integration_requests(created_at);

            -- API biletleri kaynağa (entegrasyon istemcisi) bağlıdır; dış anahtar kaynak içinde tekildir.
            ALTER TABLE tickets ADD COLUMN source_ref text, ADD COLUMN source_revision bigint;
            DROP INDEX ux_tickets_ref;
            CREATE UNIQUE INDEX ux_tickets_ref ON tickets(exhibition_id, external_ref) WHERE external_ref IS NOT NULL AND source <> 'Api';
            CREATE UNIQUE INDEX ux_tickets_source_ref ON tickets(exhibition_id, source_ref, external_ref) WHERE source = 'Api';

            -- Ertelenmiş yayın: API değişiklikleri birikir, yayımlayıcı kısa aralıkla tek sürüm üretir.
            ALTER TABLE exhibition_directory ADD COLUMN publish_requested_at timestamptz;

            -- Geçişleri çekmek için kabul sırası. Sayaç satırı kilidi kabul sırasını işlem bitiş sırasına eşitler,
            -- böylece devam konumu geç işlenen bir olayı atlamaz (Master 13.3).
            CREATE TABLE accept_counters(
                tenant_id text PRIMARY KEY,
                last_seq bigint NOT NULL DEFAULT 0);
            ALTER TABLE events ADD COLUMN accept_seq bigint;
            INSERT INTO accept_counters(tenant_id, last_seq)
                SELECT tenant_id, count(*) FROM events GROUP BY tenant_id;
            UPDATE events e SET accept_seq = o.n
                FROM (SELECT tenant_id, event_id, row_number() OVER (PARTITION BY tenant_id ORDER BY received_at, edge_id, epoch, seq) AS n FROM events) o
                WHERE e.tenant_id = o.tenant_id AND e.event_id = o.event_id;
            CREATE UNIQUE INDEX ux_events_accept ON events(tenant_id, accept_seq);
            CREATE INDEX ix_events_exhibition_accept ON events(exhibition_id, accept_seq);

            -- Dağıtım durumu: Edge'in indirdiği ve uyguladığı sürüm (Master 13.1 adım 6).
            CREATE TABLE edge_list_status(
                tenant_id text NOT NULL,
                edge_id text NOT NULL,
                exhibition_id text NOT NULL,
                applied_version bigint NOT NULL,
                downloaded_version bigint NOT NULL,
                last_contact timestamptz NOT NULL,
                PRIMARY KEY(edge_id, exhibition_id),
                FOREIGN KEY (tenant_id, exhibition_id) REFERENCES exhibitions(tenant_id, exhibition_id));

            -- İmzalı dış bildirimler (Master 13.3 Webhook). Gizli anahtar şifreli saklanır.
            CREATE TABLE webhook_endpoints(
                endpoint_id uuid PRIMARY KEY,
                tenant_id text NOT NULL REFERENCES tenants(tenant_id),
                url text NOT NULL,
                categories text[] NOT NULL,
                exhibitions text[],
                secret text NOT NULL,
                secret_version int NOT NULL,
                previous_secret text,
                previous_valid_until timestamptz,
                enabled boolean NOT NULL DEFAULT true,
                created_at timestamptz NOT NULL DEFAULT now(),
                created_by text);
            CREATE TABLE webhook_deliveries(
                delivery_id uuid PRIMARY KEY,
                tenant_id text NOT NULL,
                endpoint_id uuid NOT NULL REFERENCES webhook_endpoints(endpoint_id) ON DELETE CASCADE,
                event_id uuid NOT NULL,
                category text NOT NULL,
                exhibition_id text,
                payload text NOT NULL,
                status text NOT NULL,
                attempts int NOT NULL DEFAULT 0,
                next_attempt_at timestamptz NOT NULL,
                last_attempt_at timestamptz,
                last_status_code int,
                last_error text,
                created_at timestamptz NOT NULL DEFAULT now(),
                delivered_at timestamptz);
            CREATE INDEX ix_webhook_due ON webhook_deliveries(tenant_id, status, next_attempt_at);
            -- Dizin: hangi firmanın teslim edilecek bildirimi var (gönderici firma bağlamını buradan seçer).
            CREATE TABLE webhook_due(
                tenant_id text PRIMARY KEY REFERENCES tenants(tenant_id),
                next_at timestamptz NOT NULL);
            """),
        (4, "monitoring-alarms", """
            -- Kutunun son sağlık sinyali (Master 14.2). Her kutu için tek satır; geçmiş tutulmaz.
            CREATE TABLE edge_health(
                tenant_id text NOT NULL REFERENCES tenants(tenant_id),
                edge_id text PRIMARY KEY,
                exhibition_id text NOT NULL,
                received_at timestamptz NOT NULL,
                edge_time timestamptz NOT NULL,
                payload jsonb NOT NULL);
            -- Alarm: ilk görülme, etkilenen alan, sorumlu, alınan aksiyon ve kapanış (Master 14.2).
            CREATE TABLE alarms(
                alarm_id bigserial PRIMARY KEY,
                tenant_id text NOT NULL REFERENCES tenants(tenant_id),
                exhibition_id text,
                edge_id text,
                lane_id text,
                kind text NOT NULL,
                severity text NOT NULL,
                message text NOT NULL,
                details jsonb,
                first_seen timestamptz NOT NULL,
                last_seen timestamptz NOT NULL,
                cleared_at timestamptz,
                acknowledged_at timestamptz,
                acknowledged_by text,
                note text);
            CREATE UNIQUE INDEX ux_alarms_open ON alarms(tenant_id, kind, COALESCE(exhibition_id,''), COALESCE(edge_id,''), COALESCE(lane_id,''))
                WHERE cleared_at IS NULL;
            CREATE INDEX ix_alarms_tenant_time ON alarms(tenant_id, first_seen DESC);
            """),
        (5, "retention-purge", """
            -- KVKK veri yaşam döngüsü (Master 12.5): silme zamanı, onaylayan, tamamlanma kanıtı etkinlik kaydında.
            ALTER TABLE exhibitions ADD COLUMN purge_after date, ADD COLUMN retention_approved_by text,
                ADD COLUMN retention_note text, ADD COLUMN purged_at timestamptz, ADD COLUMN purged_by text;
            CREATE TABLE exhibition_purges(
                tenant_id text NOT NULL REFERENCES tenants(tenant_id),
                exhibition_id text PRIMARY KEY,
                purged_at timestamptz NOT NULL,
                purged_by text NOT NULL,
                approved_by text,
                counts jsonb NOT NULL,
                report jsonb NOT NULL);
            """),
        (6, "signed-qr", """
            -- İmzalı QR profili (Master 12.4). Özel anahtar yalnız bulutun ürettiği anahtarda, şifreli; bağımsız üreticinin
            -- yalnız açık anahtarı kaydedilir. is_signing: bulutun yeni kod ürettiği tek anahtar (firma başına).
            CREATE TABLE signing_keys(
                tenant_id text NOT NULL REFERENCES tenants(tenant_id),
                kid text PRIMARY KEY,
                issuer text NOT NULL,
                public_key text NOT NULL,
                private_key text,
                status text NOT NULL CHECK (status IN ('active','retired','revoked')),
                is_signing boolean NOT NULL DEFAULT false,
                gate_groups text[] NOT NULL DEFAULT '{}',
                days text[] NOT NULL DEFAULT '{}',
                not_before timestamptz,
                not_after timestamptz,
                note text,
                created_at timestamptz NOT NULL,
                created_by text,
                changed_at timestamptz,
                changed_by text,
                CHECK (NOT is_signing OR (status = 'active' AND private_key IS NOT NULL)));
            CREATE UNIQUE INDEX ux_signing_keys_signing ON signing_keys(tenant_id) WHERE is_signing;
            CREATE TABLE signed_codes(
                tenant_id text NOT NULL REFERENCES tenants(tenant_id),
                code_id text PRIMARY KEY,
                exhibition_id text NOT NULL,
                ticket_id text NOT NULL,
                kid text NOT NULL REFERENCES signing_keys(kid),
                issued_at timestamptz NOT NULL,
                issued_by text,
                expires_at timestamptz NOT NULL,
                revoked_at timestamptz,
                revoked_by text);
            CREATE INDEX ix_signed_codes_ticket ON signed_codes(exhibition_id, ticket_id);
            """),
        (7, "event-checklist", """
            -- Etkinlik kontrol listesi (Master 19.3, 19.4). Maddeler kodda sabit; burada yalnız kim neyi ne zaman işaretledi.
            CREATE TABLE exhibition_checklist(
                tenant_id text NOT NULL REFERENCES tenants(tenant_id),
                exhibition_id text NOT NULL,
                item_key text NOT NULL,
                status text NOT NULL CHECK (status IN ('open','done','accepted_risk','na')),
                note text,
                owner text,
                updated_at timestamptz NOT NULL,
                updated_by text,
                PRIMARY KEY (exhibition_id, item_key),
                FOREIGN KEY (tenant_id, exhibition_id) REFERENCES exhibitions(tenant_id, exhibition_id));
            """),
    ];

    public static int Latest => All[^1].Version;

    public static async Task ApplyAsync(NpgsqlConnection conn, string? appRole, ILogger log, CancellationToken ct)
    {
        await Exec(conn, null, "SELECT pg_advisory_lock(7310001)", ct);
        try
        {
            await Exec(conn, null, """
                CREATE TABLE IF NOT EXISTS schema_migrations(
                    version int PRIMARY KEY, name text NOT NULL, applied_at timestamptz NOT NULL DEFAULT now())
                """, ct);
            var applied = new HashSet<int>();
            await using (var cmd = new NpgsqlCommand("SELECT version FROM schema_migrations", conn))
            await using (var r = await cmd.ExecuteReaderAsync(ct))
            {
                while (await r.ReadAsync(ct))
                {
                    applied.Add(r.GetInt32(0));
                }
            }

            foreach (var (version, name, sql) in All.Where(m => !applied.Contains(m.Version)))
            {
                await using var tx = await conn.BeginTransactionAsync(ct);
                await Exec(conn, tx, sql, ct);
                await Exec(conn, tx, await RlsSqlAsync(conn, tx, ct), ct);
                await using (var ins = new NpgsqlCommand("INSERT INTO schema_migrations(version, name) VALUES($1,$2)", conn, tx))
                {
                    ins.Parameters.AddWithValue(version);
                    ins.Parameters.AddWithValue(name);
                    await ins.ExecuteNonQueryAsync(ct);
                }

                await tx.CommitAsync(ct);
                log.LogInformation("Şema göçü uygulandı: {Version} {Name}", version, name);
            }

            if (!string.IsNullOrWhiteSpace(appRole))
            {
                var role = Quote(appRole);
                await Exec(conn, null, $"""
                    GRANT USAGE ON SCHEMA public TO {role};
                    GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO {role};
                    GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA public TO {role};
                    REVOKE INSERT, UPDATE, DELETE ON schema_migrations FROM {role};
                    """, ct);
            }
        }
        finally
        {
            await Exec(conn, null, "SELECT pg_advisory_unlock(7310001)", ct);
        }
    }

    /// <summary>
    /// Her firma tablosunda RLS açık ve zorunlu (tablo sahibi de tabi). Bağlam yoksa current_setting NULL döner ve
    /// hiçbir satır görünmez, hiçbir satır yazılamaz. Denetim kaydında firmasız (platform) satır yazılabilir ama okunamaz.
    /// </summary>
    private static async Task<string> RlsSqlAsync(NpgsqlConnection conn, NpgsqlTransaction tx, CancellationToken ct)
    {
        var existing = new HashSet<string>(StringComparer.Ordinal);
        await using (var q = new NpgsqlCommand("SELECT tablename FROM pg_tables WHERE schemaname='public'", conn, tx))
        await using (var r = await q.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                existing.Add(r.GetString(0));
            }
        }

        var sb = new System.Text.StringBuilder("SELECT 1;");
        foreach (var t in TenantTables.Where(existing.Contains))
        {
            var check = t == "audit_log"
                ? $"tenant_id = current_setting('{CloudDb.TenantSetting}', true) OR tenant_id IS NULL"
                : $"tenant_id = current_setting('{CloudDb.TenantSetting}', true)";
            sb.AppendLine($"""
                ALTER TABLE {t} ENABLE ROW LEVEL SECURITY;
                ALTER TABLE {t} FORCE ROW LEVEL SECURITY;
                DROP POLICY IF EXISTS tenant_isolation ON {t};
                CREATE POLICY tenant_isolation ON {t}
                    USING (tenant_id = current_setting('{CloudDb.TenantSetting}', true))
                    WITH CHECK ({check});
                """);
        }

        return sb.ToString();
    }

    private static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";

    private static async Task Exec(NpgsqlConnection conn, NpgsqlTransaction? tx, string sql, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}

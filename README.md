# Turnike

Fuar ve kongreler için internetten bağımsız, donanımdan bağımsız QR geçiş "beyni".
Mevcut okuyucu ve turnikelerin önüne konan yerel bir karar servisi (Edge) ve kayıtları toplayan bir bulut servisi.

Tasarım belgeleri: [docs/MASTER-ARCHITECTURE.md](docs/MASTER-ARCHITECTURE.md) (ana kaynak),
[docs/MIMARI-v0.1.md](docs/MIMARI-v0.1.md), [docs/SAHA-DONANIM.md](docs/SAHA-DONANIM.md).
İlerleme ve tasarımdan sapmalar: [docs/PROGRESS.md](docs/PROGRESS.md).

## Projeler

| Proje | Sorumluluk |
|---|---|
| `src/Turnike.Core` | Saf karar motoru: geçerlilik günleri (etkinlik saat diliminde), kapı grupları, tekrar giriş Off/Warn/Block, çıkışın asla engellenmemesi, bekleyen izin ve sensör doğrulaması, CSV okuyucu, sözleşmeler. Veritabanı, saat, ağ yok. |
| `src/Turnike.Edge` | ASP.NET Core Minimal API. Bellekte bilet dizini, SQLite (WAL + `synchronous=FULL`). İzin kapıya dönmeden önce deneme + durum + izin + giden olay tek işlemde kalıcılaşır. Kiosk bileti, yerel CSV (bulutsuz kurulum), HTTPS eşitleme, systemd / Windows hizmeti. |
| `src/Turnike.Cloud` | ASP.NET Core + PostgreSQL (ham SQL, Npgsql). Firma, etkinlik, sürümlü tam liste, idempotent olay kabulü, son bilinen bilet durumu, özet rapor. |
| `tests/Turnike.Tests` | xUnit. Çekirdek birim testleri, Edge HTTP entegrasyonu, bulut testleri (gerçek PostgreSQL), uçtan uca demo akışı, sanal kapı simülatörü ve yük senaryoları. |
| `panel/` | React + TypeScript tek ekran (Edge veya bulut özetini gösterir). |

## Çalıştırma (geliştirme)

Gereken: .NET 10 SDK, PostgreSQL 14+ (bulut ve bulut testleri için).

```bash
# PostgreSQL: kullanıcı/veritabanı turnike/turnike (appsettings.Development.json)
createuser -P turnike && createdb -O turnike turnike

dotnet run --project src/Turnike.Cloud     # http://localhost:5090
dotnet run --project src/Turnike.Edge      # http://localhost:5080 (6 örnek hat, buluttan liste çeker)
```

Örnek akış (geliştirme anahtarları `appsettings.Development.json` içinde):

```bash
H='-H X-Admin-Key:dev-admin-key -H Content-Type:application/json'
curl -s $H localhost:5090/api/tenants -d '{"tenantId":"tenant-dev","name":"Demo"}'
curl -s $H localhost:5090/api/exhibitions -d '{"tenantId":"tenant-dev","exhibitionId":"expo-dev","name":"Demo Fuar","timeZone":"Europe/Istanbul","days":["2026-12-15","2026-12-16"],"reentryMode":"Warn","pendingGrantTimeoutMs":8000}'
printf 'ticket_ref;code\nR1;00042\nR2;42\n' | curl -s -H X-Admin-Key:dev-admin-key --data-binary @- localhost:5090/api/exhibitions/expo-dev/imports
# Edge birkaç saniye içinde listeyi çeker. Kapı okutması (HTTP adaptörü):
curl -s -H Content-Type:application/json localhost:5080/api/lanes/G1/scan -d '{"requestId":"r1","code":"00042"}'
curl -s localhost:5080/api/status
```

## Panel

```bash
cd panel && npm install
npm run dev          # http://localhost:5173 (Edge ve bulut vekille bağlanır)
npm run build:edge   # Edge'in wwwroot klasörüne derler; Edge adresinden internetsiz açılır
```

![Yerel Edge görünümü](docs/img/panel-edge.png)

## Testler

```bash
dotnet test                                   # hepsi; PostgreSQL yoksa bulut testleri "atlandı" görünür
TURNIKE_TEST_PG="Host=...;Username=...;Password=...;Database=postgres" dotnet test
dotnet test --filter "FullyQualifiedName~LoadSimulation" --logger "console;verbosity=detailed"   # gecikme raporu
```

Bulut testleri her sınıf için geçici bir veritabanı açar ve siler; bu yüzden bağlantı kullanıcısının `CREATEDB` yetkisi olmalı.

## Kapı API'si (HTTP adaptörü)

| Uç | Gövde | Anlam |
|---|---|---|
| `POST /api/lanes/{lane}/scan` | `{requestId, code}` | Karar. `open=true` ise kapı açılır. Aynı `requestId` tekrarı kayıtlı kararı döner ama kapıyı yeniden açtırmaz (hat `ReplayOpensGate` belgelemedikçe). |
| `POST /api/lanes/{lane}/passage` | `{sensorEventId, grantId?}` | Fiziksel geçiş. `grantId` yoksa anonim geçiş. |
| `POST /api/lanes/{lane}/grants/{grantId}/not-applied` | – | Cihaz izni uygulamadığını teyit etti; önceki durum geri gelir. |
| `POST /api/kiosk/tickets` | `{requestId, validDays?, gateGroups?}` | İnternetsiz yerel bilet. Aynı `requestId` aynı bileti döner. |
| `GET /api/status`, `/health/ready` | – | Hazırlık, liste sürümü, sayımlar, kuyruk, gecikme. |

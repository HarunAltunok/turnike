# MQTT (isteğe bağlı)

MQTT yalnız **haber** taşır; asıl veri her zaman HTTPS ile alınır ve doğrulanır (Master 11.3). MQTT kapalıyken veya
aracı çökmüşken sistem aynen çalışır; yalnız değişikliklerin kutuya ulaşması periyodik eşitleme aralığı kadar gecikir.
Gönderilemeyen MQTT mesajı kuyruklanmaz.

| Konu | Yön | İçerik |
|---|---|---|
| `turnike/v1/{firma}/ex/{etkinlik}/changed` | Bulut → kutu | Liste veya karar yetkisi değişti. Kutu hemen HTTPS eşitlemesi yapar. |
| `turnike/v1/{firma}/edge/{edge}/telemetry` | Kutu → bulut | Sağlık özeti (hazır mı, liste sürümü, bekleyen olay, p95, hat sağlığı). `TelemetryIntervalSeconds` aralıkla. |
| `turnike/v1/{firma}/edge/{edge}/online` | Kutu → bulut | Saklı mesaj. Bağlanınca `true`; bağlantı koparsa aracı vasiyet mesajıyla `false` yayımlar. |

Bulut, konudaki firma ile kutunun kayıtlı firmasını karşılaştırır; tutmazsa mesajı atar (sayaç: `/api/telemetry`
yanıtında `rejected`). Bu ek savunmadır; asıl sınır aracının ACL'sidir (`deploy/dev/mosquitto/acl.example`).

Telemetri bulutta bellekte tutulur ve panelde **Saha ve yetki** sekmesinde görünür. Kalıcı rapor verisi değildir.

## Yapılandırma

`Cloud:Mqtt` ve `Edge:Mqtt`: `Enabled`, `Host`, `Port`, `UseTls`, `CaCertificatePath`, `Username`, `PasswordFile`
(veya `Password`), `ClientId`, `KeepAliveSeconds`, `ReconnectMaxSeconds`, `MaxPayloadBytes`. Kopan bağlantı artan
beklemeyle (üst sınır `ReconnectMaxSeconds`) yeniden kurulur.

Geliştirme: `docker compose -f deploy/dev/docker-compose.yml up -d` PostgreSQL ve Mosquitto'yu (kimliksiz, yalnız
127.0.0.1) başlatır. Üretim örneği: `deploy/dev/mosquitto/mosquitto.prod.conf.example` (TLS, parola dosyası, ACL).
Docker sahadaki kutuda kullanılmaz.

## Gelecek: ESP32 kapı kartları

Aynı konu ağacı kart telemetrisi için genişletilebilir (`.../edge/{edge}/...` yerine kart kimliği). Kartın karar
yolu yine kutuya HTTP olmalıdır; MQTT karar taşımaz.

## Doğrulanmamış

Gerçek Mosquitto ile değil, testlerde süreç içi MQTTnet aracısıyla sınandı (`tests/Turnike.Tests/Integration/MqttTests.cs`).
TLS ve ACL yapılandırması örnektir, gerçek aracıda denenmedi.

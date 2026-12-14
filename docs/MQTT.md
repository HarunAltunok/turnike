# MQTT ve canlı kanallar

Hangi bağlantı nerede (Harun'un tablosu, 2026-12-14):

| İletişim | Yol | Not |
|---|---|---|
| Cloud ↔ Edge | HTTPS + SignalR (`/hubs/edge`) | HTTPS asıl kaynak; SignalR yalnız "değişiklik var" haberi |
| Panel ↔ Cloud | REST + SignalR (`/hubs/live`) | |
| Panel ↔ Edge | REST | Yerel ekran 3 sn'de bir yeniler |
| Kiosk ↔ Edge | HTTPS | |
| ESP32 ↔ Edge | **Edge içine gömülü MQTT aracısı** veya HTTPS | Ayrı Mosquitto yok |
| Kayıt firmaları ↔ Cloud | REST + imzalı webhook | |
| Mevcut turnike ↔ Edge | Üreticinin protokolü (HTTP okuyucu profilleri, kapı komutu) | `docs/DEVICES.md` |

## 1. Edge içindeki cihaz aracısı (ESP32)

`Edge:DeviceBroker:Enabled=true` ile Edge süreci içinde MQTTnet aracısı açılır. Tek uygulama, tek bilgisayar;
internet gerekmez; Edge kapanırsa aracı da kapanır (kapılar zaten Edge olmadan karar alamaz).

### Kimlik ve yetki

- Kullanıcı adı = hat kimliği (`G1`), parola = o hattın `Lanes[].DeviceKey`'i (yoksa genel `DeviceKey`). Hat anahtarı
  varsa genel anahtar o hatta geçmez. `RequireKeys=true` iken anahtarsız bağlantı reddedilir.
- Cihaz yalnız kendi hattının konularına yazar ve yalnız `turnike/v1/lanes/{hat}/decision` konusuna abone olur.
  Joker (`+`, `#`) ve başka hat reddedilir. Cihaz `decision` konusuna yazamaz.
- **Kalıcı oturum kabul edilmez** (clean session şart, oturum ömrü 0). Bağlantı yokken aracıda açma komutu birikmez.
- Cihaz mesajları başka abonelere aktarılmaz, saklanmaz (retain yok sayılır). Yalnız Edge işler.
- TLS: `CertificatePath` (+ `CertificateKeyPath`) verilirse `TlsPort` (8883) açılır; `Port=0` ile şifresiz uç kapatılır.

### Konular

| Konu | Yön | QoS | İçerik |
|---|---|---|---|
| `turnike/v1/lanes/{hat}/scan` | cihaz → Edge | 1 | `{"requestId","code","timeoutMs"?}` |
| `turnike/v1/lanes/{hat}/decision` | Edge → cihaz | **0**, saklanmaz, MQTT5 ömrü | `{"requestId","open","grantId","expiresAt","ttlMs","outcome","reason","message","awaitsSensor","replayed"}` |
| `turnike/v1/lanes/{hat}/ack` | cihaz → Edge | 1 | `{"grantId","status":"applied"\|"expired"\|"rejected"\|"duplicate"}` |
| `turnike/v1/lanes/{hat}/passage` | cihaz → Edge | 1 | `{"sensorEventId","grantId"?}` |
| `turnike/v1/lanes/{hat}/status` | cihaz → Edge | 1 | Bağlanınca `{"online":true,"firmware":"..."}`; **son vasiyet** `{"online":false}` |

### Açma komutunun güvenlik kuralları

MQTT'nin yeniden gönderme özelliği açma komutunda tehlikelidir: bağlantı kopup 30 sn sonra gelen eski açma
uygulanmamalı. Bu yüzden:

1. **Kısa ömür:** her açma `expiresAt` (Unix ms) ve `ttlMs` taşır, varsayılan 3 sn (`CommandTtlMs`). Mesaj ayrıca MQTT 5
   "message expiry" ile işaretlenir. Cihaz süresi geçmiş açmayı uygulamaz, `expired` diye teyit eder.
2. **Benzersiz kimlik:** her açma bir `grantId` taşır. Cihaz son uyguladığı izin kimliklerini (ör. son 32) tutar; aynı
   kimliği ikinci kez uygulamaz, `duplicate` diye teyit eder.
3. **Saklanmaz, biriktirilmez:** QoS 0, retain yok, kalıcı oturum yok. Edge açmayı yalnız cihaz o an bağlıysa gönderir;
   bağlı değilse izni hemen geri alır.
4. **Okutma tekrarı yeni hak doğurmaz:** QoS 1 yeniden gönderimi veya cihazın aynı `requestId` ile tekrar sorması kayıtlı
   kararı döndürür (`replayed=true`), aynı `grantId` ve ilk `expiresAt` ile. Süre geçtiyse `open=false` döner.
   MQTT cihaz hatlarında `ReplayOpensGate=true` önerilir (cihaz `grantId` ile tekilleştirdiği için güvenli).
5. **Teyit:** `RequireAck=true` iken (varsayılan) Edge `AckTimeoutMs` (varsayılan ömür + 1 sn) bekler.
   - `applied`/`duplicate` → komut teslim edildi.
   - `rejected`/`expired` → kapı açılmadı, izin geri alınır, bilet önceki durumuna döner (`grant_cancelled`, neden
     `command_not_applied`).
   - Teyit gelmedi → **bilinmiyor**: kapı açılmış olabilir, izin yerinde kalır, olay incelemeye düşer. Yeniden
     gönderilmez. Geç gelen `rejected`/`expired` teyidi yine izni geri alır (sensörlü hatta).
6. **Geçişler tekrar gönderilebilir:** `passage` QoS 1; aynı `sensorEventId` ikinci kez sayılmaz. Edge kaydı diske
   yazmadan PUBACK göndermez; cihaz PUBACK alamazsa aynı kimlikle yeniden gönderir.

Bu kuralların başvuru uygulaması: `turnike-tool device simulate` (`src/Turnike.Tool/VirtualDevice.cs`). ESP32
yazılımı aynı davranışı izlemeli. Espressif MQTT istemcisi onaylanmayan QoS 1 mesajları yeniden gönderir; bu yüzden
yukarıdaki kimliklerle tekilleştirme uygulama düzeyinde zorunludur.

### Deneme (Mac, donanımsız)

```bash
# Edge'i geliştirme ayarlarıyla başlat (DeviceBroker açık, 1883)
cd src/Turnike.Edge && ASPNETCORE_ENVIRONMENT=Development Edge__Cloud__BaseUrl= dotnet run
# Liste yükle
curl -X POST -H "X-Admin-Key: dev-edge-admin-key-local" --data-binary $'code;ticket_ref\nDEMO1;R1\n' \
  "http://127.0.0.1:5080/api/admin/lists/csv?activate=true"
# Sanal ESP32
cd src/Turnike.Tool && dotnet run -- device simulate --lane G3 --key dev-device-key-local --code DEMO1 --code NOPE --sensor
```

Gerçek ESP32 aynı ağdaysa `Host` olarak Mac'in IP'sini kullanır; panelin **Hatlar** tablosunda MQTT bağlantı durumu,
yazılım sürümü ve teyitli/sorunlu komut sayısı görünür.

## 2. Bulut → Edge canlı kanalı (SignalR)

Edge, buluttaki `/hubs/edge` merkezine kendi kimliğiyle (sahada mTLS istemci sertifikası, geliştirmede
`X-Edge-Id`/`X-Api-Key`) bağlanır ve kendi etkinliğini izler. Bulut liste veya karar yetkisi değişince `changed`
gönderir; Edge hemen HTTPS eşitlemesi yapar. Yeniden bağlanınca kaçan haber için bir eşitleme turu daha yapılır.
Yalnız kutu kimliği bağlanabilir; panel oturumu ve kimliksiz bağlantı reddedilir; kutu başka firmanın etkinliğini
izleyemez. Kanal koparsa periyodik eşitleme (`Cloud:IntervalMs`) aynı sonuca varır. `Edge:Cloud:Live=false` kapatır.

## 3. Bulut ↔ Edge MQTT (isteğe bağlı, varsayılan kapalı)

Önceki turda yazılan bulut tarafı MQTT köprüsü duruyor ama varsayılan yol SignalR'dır. Açılırsa yalnız **haber**
taşır; asıl veri yine HTTPS'tir. Gönderilemeyen mesaj kuyruklanmaz.

| Konu | Yön | İçerik |
|---|---|---|
| `turnike/v1/{firma}/ex/{etkinlik}/changed` | Bulut → kutu | Liste veya karar yetkisi değişti |
| `turnike/v1/{firma}/edge/{edge}/telemetry` | Kutu → bulut | Sağlık özeti (`TelemetryIntervalSeconds`) |
| `turnike/v1/{firma}/edge/{edge}/online` | Kutu → bulut | Saklı; koparsa vasiyetle `false` |

Bulut, konudaki firma ile kutunun kayıtlı firmasını karşılaştırır; tutmazsa mesajı atar. Yapılandırma: `Cloud:Mqtt`
ve `Edge:Mqtt` (`Enabled`, `Host`, `Port`, `UseTls`, `CaCertificatePath`, `Username`, `PasswordFile`, ...). Bu yol
dış bir aracı (ör. bulutta Mosquitto) gerektirir; geliştirme için `deploy/dev/docker-compose.yml`.

## Doğrulanmamış

- Gerçek ESP32 ve Espressif MQTT istemcisiyle denenmedi; sanal cihaz ve MQTTnet istemcisiyle sınandı
  (`tests/Turnike.Tests/Edge/DeviceBrokerTests.cs`, 7 test).
- Aracının TLS ucu yapılandırması yazıldı, testte yalnız şifresiz uç sınandı.
- SignalR kanalı testte uzun yoklama ile sınandı (TestServer); gerçek ağda WebSocket + mTLS denenmedi.

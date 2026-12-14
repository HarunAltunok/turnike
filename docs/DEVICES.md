# Cihaz bağlantısı (HTTP okuyucu adaptörü)

> ESP32 gibi kendi kartlarımız için ikinci yol: Edge içine gömülü MQTT aracısı. Konular ve açma komutu kuralları
> `docs/MQTT.md` bölüm 1'de. İki yol aynı karar çekirdeğini, aynı hat anahtarlarını ve aynı hız sınırını kullanır.

Master Mimari bölüm 10'un V1 uygulaması. Okuyucu kararı kendisi vermez; kutuya sorar. Kutu kararı **kalıcı yazdıktan
sonra** yanıt verir. Her hat için kapıyı açma yetkisi tek bir yoldadır: ya okuyucunun aldığı olumlu yanıt kapıyı açar,
ya da hatta tanımlı ayrı **kapı komutu** (röle denetleyicisi vb.).

## İki okuyucu profili

| Profil | Adres | Ne zaman |
|---|---|---|
| Tam sözleşme (JSON) | `POST /api/lanes/{hat}/scan` gövde `{ "requestId": "...", "code": "..." }` | Cihaz veya ara yazılım istek kimliği üretebiliyorsa. Önerilen. |
| Basit okuyucu | `GET /api/readers/{hat}?code=...` veya `POST` (form alanı `code` ya da düz metin gövde) | Yalnız "adrese kodu gönder, HTTP koduna bak" bilen okuyucular. |

Basit profilde yanıt düz metindir: izin `200 OPEN`, ret `403 DENY <gerekçe>` (kodlar hat bazında
`Lanes[].SimpleReader.OpenStatus/DenyStatus` ile değişir). Okuyucuların eklediği satır sonu (`\r\n`) kırpılır; başka hiçbir
karakter değiştirilmez (baştaki sıfır, boşluk korunur).

### Tekrar ve istek kimliği

* JSON profilinde aynı `requestId` tekrarı yeni hak doğurmaz; ilk kararın yanıtı döner (`replayed: true`). Aynı kimlik
  farklı kodla gelirse `409`.
* Basit profilde cihaz `?rid=` veya `X-Request-Id` gönderirse o kullanılır. Göndermezse **kısa süreli tekrar bastırma**
  uygulanır: aynı hatta aynı kod `DuplicateSuppressMs` (varsayılan 1500 ms) içinde yeniden gelirse ilk kararın yanıtı
  tekrarlanır. Sınırlama: bu pencere içindeki gerçek ikinci okutma da tekrar sayılır. Sayısı hat sağlığında
  (`suppressedDuplicates`) görünür.

### Güvenlik ve sınırlar

* Cihaz anahtarı `X-Device-Key` başlığında. `Lanes[].DeviceKey` tanımlıysa o hatta **yalnız** o anahtar geçer; genel
  `Edge:DeviceKey` geçmez ve hat anahtarı başka hatta geçmez (cihaz yalnız kendi hattına okutur).
* Başlık ekleyemeyen okuyucu için `SimpleReader.AllowQueryKey=true` ile anahtar adreste (`&k=`) gelebilir; yalnız hat
  anahtarı tanımlıysa. Adresler günlüklere düşebilir: mümkünse kullanmayın, kullanılıyorsa o hattın anahtarı ayrı olsun.
* Hat başına saniyede en fazla `MaxRequestsPerSecond` (varsayılan 50) istek; aşan `429` alır, diğer hatlar etkilenmez.
* Gövde en fazla 16 KB.

### Süre bütçesi

Hat `DeadlineMs` (varsayılan 1500) içinde kalıcı karar verilemezse kapı açılmaz (`DeadlineExceeded`). Cihaz kendi bekleme
sınırını `X-Client-Timeout-Ms` başlığıyla bildirirse, bu değerden `Edge:ClientBudgetMarginMs` (150 ms) düşülür ve
küçük olan bütçe kullanılır: cihazın vazgeçtiği yanıt için kapı açılmaz.

## Ayrı kapı komutu (`Lanes[].Command`)

Okuyucu kapıyı kendisi açamıyorsa karar HTTP komutuyla uygulanır:

```json
"Command": {
  "Url": "http://192.168.1.50/relay/{laneId}/open",
  "Method": "POST",
  "TimeoutMs": 800,
  "ConnectRetries": 1,
  "Headers": { "X-Relay-Key": "..." },
  "BodyTemplate": null
}
```

Yer tutucular: `{laneId} {grantId} {attemptId} {direction}`. Gövde şablonu boşsa JSON gönderilir.

| Sonuç | Ne olur |
|---|---|
| 2xx | Teslim edildi. Okuyucu yanıtı `Open: true`. |
| Cihaz 2xx dışı döndü, bağlantı hiç kurulamadı veya bütçe gönderimden önce doldu | Kapı açılmadığı kesin: izin geri alınır, bilet önceki durumuna döner, yanıt `GateCommandFailed`. Ziyaretçi yeniden okutabilir. |
| İstek gitti, yanıt gelmedi | Sonuç bilinmiyor: izin geri alınmaz (kapı açılmış olabilir), yanıt mesajı görevliyi uyarır, olay kayda geçer. **Yeniden gönderilmez.** |

Kurallar: yeniden deneme yalnız bağlantı hiç kurulamadığında yapılır (istek cihaza ulaşmamıştır). Aynı `requestId`
tekrarı hiçbir zaman ikinci komut üretmez. Her komut sonucu `gate_command` olayıyla buluta gider; geri alınan izinler
bulutta da `GateCommandFailed` olarak sayılır.

## Hat sağlığı

`GET /api/status` yanıtındaki `devices` listesi hat bazında: son temas, istek sayısı, yetkisiz deneme, hız sınırı,
bastırılan tekrar, komut sonuçları ve son komut hatası. Bellektedir; servis yeniden başlayınca sıfırlanır.

## Doğrulanmamış

Gerçek bir okuyucu veya röle denetleyicisiyle denenmedi. Yukarıdaki davranışlar sanal okuyucu ve gerçek HTTP üzerinden
çalışan test sunucusuyla sınandı (`tests/Turnike.Tests/Edge/DeviceAdapterTests.cs`). Marka uyumluluğu ancak sahadaki
cihazla, Master 10.3 ortak kabul paketiyle kanıtlanır.

# Kayıt firması API'si ve webhook sözleşmesi (Master 13.3)

Bu belge kayıt firmasının (bilet sağlayıcı) Turnike bulutuyla nasıl konuştuğunu anlatır. Bütün uçlar
`https://<bulut>/api/integration/v1` altındadır, JSON gövde ve camelCase alan adları kullanır.

## Kimlik

- Firma yöneticisi panelden (veya `POST /api/integrations`) bir **entegrasyon istemcisi** oluşturur. İstemci isteğe
  bağlı olarak belirli etkinliklerle sınırlanır. Anahtar yalnız bu yanıtta görünür:
  `tki_<12 hane anahtar kimliği>_<gizli değer>`. Bulutta yalnız SHA-256 özeti saklanır.
- Her istekte `X-Integration-Key: tki_...` başlığı gönderilir.
- Anahtar yenileme: `POST /api/integrations/{clientId}/keys` ikinci anahtar verir, ikisi birlikte çalışır; eski anahtar
  `.../keys/{keyId}/revoke` ile kapatılır. İstemci `.../disable` ile tamamen durdurulur.
- Entegrasyon anahtarı **yalnız bu API'ye** erişir: panel uçları, kapı kararı ve Edge yolu kapalıdır. Başka firmanın
  veya kapsam dışı etkinliğin varlığı sızdırılmaz (404).
- İstemci başına dakikada 600 istek (yapılandırılabilir); aşılırsa 429.

## Bilet işlemleri

Her yazma isteği **`Idempotency-Key`** başlığı taşımak zorundadır (en çok 200 karakter, kaynak sistemin üreteceği
sabit kimlik, örn. kayıt numarası + revizyon).

- Aynı anahtar + aynı istek → ilk yanıt aynen döner, `Idempotent-Replayed: true`.
- Aynı anahtar + farklı içerik → `409`.
- Anahtarlar 72 saat saklanır.

| İşlem | Uç | Gövde |
|---|---|---|
| Oluştur / değiştir | `PUT /exhibitions/{id}/tickets` | `externalRef`, `code`, `revision`, `validDays?`, `gateGroups?` |
| İptal | `POST /exhibitions/{id}/tickets/revoke` | `externalRef`, `revision`, `reason`, `effectiveAt?` |
| Açıkça geri al | `POST /exhibitions/{id}/tickets/reinstate` | `externalRef`, `revision`, `reason` |
| Toplu (en çok 1000) | `POST /exhibitions/{id}/tickets/batch` | `items: [{ op: upsert\|revoke\|reinstate, ... }]` |

**Revizyon kuralı.** `revision`, kaynak sistemin o bilet için artan sayısıdır.

| Gelen revizyon | Sonuç (`outcome`) | HTTP (tekil uç) |
|---|---|---|
| Bilet yok, upsert | `created` | 201 |
| Daha yüksek | `updated` / `revoked` / `reinstated` (içerik aynıysa `unchanged`) | 200 |
| Aynı, aynı içerik | `unchanged` (mükerrer) | 200 |
| Aynı, farklı içerik | `conflict` | 409 |
| Daha düşük | `stale` (uygulanmaz, güncel revizyon döner) | 200 |
| QR kodu başka bilette | `conflict` | 409 |
| Bilet yok, iptal/geri al | `not_found` | 404 |
| Biçim hatası, etkinlik dışı gün | `invalid` | 400 |

- İptal edilmiş bilet, upsert ile **canlanmaz**; `reinstate` gerekir.
- İleri tarihli iptal (`effectiveAt` gelecekte) V1'de reddedilir; iptal hemen yürürlüğe girer.
- API biletleri istemciye bağlıdır: dosyadan (CSV/xlsx) veya kiosktan gelen biletlere dokunulamaz; dosyanın
  "eksikleri iptal et" yenilemesi de API biletlerini iptal etmez. QR kodu ise etkinlikte bütün kaynaklarda tekildir.
- Toplu istekte her öğe ayrı sonuç alır; geçersiz öğe diğerlerini durdurmaz. İstek tek veritabanı işlemidir.

**Dağıtım.** Kabul edilen değişiklik hemen yeni liste sürümü üretmez; `pendingListVersion` döner ve yaklaşık 2 saniye
içinde (birikenlerle birlikte) tek sürüm yayımlanır. Edge'ler bu sürümü bir sonraki eşitlemede alır.

Örnek:

```http
PUT /api/integration/v1/exhibitions/fuar-2027-03/tickets
X-Integration-Key: tki_3f2a9c1b7d4e_...
Idempotency-Key: kayit-88231-r3
Content-Type: application/json

{ "externalRef": "88231", "code": "0004471182", "revision": 3,
  "validDays": ["2027-03-10", "2027-03-11"], "gateGroups": ["main"] }
```

```json
{ "ticket": { "externalRef": "88231", "outcome": "created", "ticketId": "6c1e...", "revision": 3, "status": "Active", "error": null },
  "pendingListVersion": 42, "publishedListVersion": 41 }
```

## Sorgular

| Uç | Ne döner |
|---|---|
| `GET /exhibitions` | Erişilebilen etkinlikler |
| `GET /exhibitions/{id}/tickets?externalRef=...` | Bilet durumu: iptal/aktif, revizyon, yer aldığı liste sürümü, yayımlandı mı, bütün Edge'ler uyguladı mı, içeride/dışarıda ve kanıt türü, doğrulanmış/tahmini giriş-çıkış sayıları, son karar, son saha teması ve **veri yaşı (sn)** |
| `GET /exhibitions/{id}/distribution` | Yayımlanan sürüm, bekleyen yayın, her Edge için indirilen ve uygulanan sürüm, son temas |
| `GET /exhibitions/{id}/passes?after=<seq>&limit=<n>` | Karar ve geçiş olayları **kabul sırasıyla**; `next` bir sonraki `after` değeridir |

**Veri yaşı.** "İçeride" yanıtı her zaman son saha temasıyla birlikte okunmalıdır: saha bağlantısı kesikse cevap
eskidir ve bunu `dataAgeSeconds` gösterir (Master 13.3 örneği).

**Geçişleri kaçırmadan çekme.** Kabul sırası (`seq`) bulutta olayların işlendiği işlem bitiş sırasıyla aynıdır;
istemci `next` değerini saklayıp tekrar sorduğunda sonradan işlenen bir olayı atlamaz. Sahadan henüz gelmemiş olay
aralıkları `incompleteStreams` içinde (kutu, dönem, kesintisiz sıra, en yüksek sıra) görünür; bu liste boşalana kadar
dönem eksiksiz sayılmaz. Dış referans yalnız istemcinin kendi biletleri için döner.

## Webhook (dış bildirim)

Firma yöneticisi `POST /api/webhooks` ile hedef ekler: `url` (https), `categories` (`pass`, `ticket`, `list`,
`review`, `authority`), isteğe bağlı `exhibitions`. Gizli anahtar (`whsec_...`) yalnız bu yanıtta görünür ve bulutta
şifreli (AES-256-GCM) saklanır.

| Olay türü | Ne zaman |
|---|---|
| `pass.decision` | Sahadaki her giriş/çıkış kararı buluta ulaştığında |
| `pass.passage` | Sensör geçişi doğruladığında |
| `ticket.issued` | Kioskta (internetsiz) bilet üretildiğinde; kod dahil, kaynağa aktarım için |
| `ticket.revoked` | Panelden iptal |
| `list.published` | Yeni liste sürümü (dosya, API, kiosk, iptal) |
| `review.created` | İnceleme kuyruğuna yeni kayıt (ör. yetki çakışması) |
| `authority.changed` | Etkinliğin karar yetkisi başka kutuya veya yeni döneme geçti |
| `ping` | `POST /api/webhooks/{id}/ping` |

Gövde:

```json
{ "id": "<olay kimliği>", "type": "pass.decision", "tenantId": "...", "exhibitionId": "...",
  "occurredAt": "2027-03-10T09:14:03Z", "data": { ... } }
```

Başlıklar: `Turnike-Delivery` (teslimat kimliği, tekrarlarda aynı), `Turnike-Event` (olay kimliği), `Turnike-Category`
(olay türü), `Turnike-Key-Version`, `Turnike-Signature: t=<unix sn>,v1=<hex>[,v1=<hex>]`.

**Alıcı doğrulaması** (C# için `Turnike.Core.Security.WebhookSignature.Verify` hazır):

1. İmza = HMAC-SHA256(gizli anahtar, `"<t>.<ham gövde>"`), küçük harf hex. Başlıktaki `v1` değerlerinden biri eşleşmeli
   (sabit sürede karşılaştırma).
2. `t` alıcı saatine göre ±5 dakika içinde olmalı.
3. `Turnike-Delivery` daha önce işlendiyse 2xx dönüp yok sayılmalı (en az bir kez teslim edilir).

```python
import hmac, hashlib, time
def verify(header: str, body: bytes, secrets: list[str], tolerance=300) -> bool:
    parts = [p.split("=", 1) for p in header.split(",")]
    t = next(int(v) for k, v in parts if k == "t")
    if abs(time.time() - t) > tolerance: return False
    sigs = [v for k, v in parts if k == "v1"]
    for s in secrets:
        mac = hmac.new(s.encode(), f"{t}.".encode() + body, hashlib.sha256).hexdigest()
        if any(hmac.compare_digest(mac, x) for x in sigs): return True
    return False
```

**Teslim ve tekrar.** 2xx başarıdır. 408, 425, 429, 5xx, zaman aşımı ve bağlantı hataları 10 sn, 30 sn, 2 dk, 5 dk,
15 dk, 30 dk, 1 sa, 2 sa, 4 sa aralıklarla (±%10) tekrar denenir; 10 denemeden sonra `dead` olur. Diğer 4xx kalıcı
hatadır (`failed`), tekrar denenmez. Her iki durum da panelde (`GET /api/webhooks/deliveries`) görünür ve yetkili
`POST /api/webhooks/deliveries/{id}/redeliver` ile aynı olay kimliğiyle yeniden gönderebilir. Yönlendirme izlenmez.
Teslim sırası garanti değildir; sıra gereken yerde `passes` uç noktası esas alınır (eksik tamamlama yolu).

**Anahtar yenileme.** `POST /api/webhooks/{id}/rotate-secret` yeni anahtarı verir; 24 saat boyunca bildirimler hem yeni
hem eski anahtarla imzalanır (iki `v1`), alıcı bu sürede yeni anahtara geçer.

**Güvenlik.** Hedef adres teslim anında çözülür; özel, yerel, döngü ve bulut metadata adreslerine (10/8, 172.16/12,
192.168/16, 127/8, 169.254/16, 100.64/10, fc00::/7, fe80::/10 ...) bağlanılmaz (SSRF ve DNS yeniden bağlama koruması).
Bildirim kuyruğu, onu doğuran değişiklikle aynı veritabanı işleminde yazılır; webhook erişilemezliği hiçbir zaman
sahadaki kapı kararını veya bulutun veri kabulünü etkilemez.

## Yapılandırma (bulut)

| Ayar | Varsayılan | Not |
|---|---|---|
| `Cloud:Webhooks:SecretKeyPath` | — | **Üretimde zorunlu.** 32 bayt base64 (`turnike-tool backup keygen --out ...` ile üretilebilir) |
| `Cloud:Webhooks:TimeoutSeconds` | 10 | |
| `Cloud:Webhooks:MaxAttempts` | 10 | |
| `Cloud:Webhooks:PreviousSecretGraceHours` | 24 | |
| `Cloud:Webhooks:RetentionDays` | 30 | Sonuçlanmış teslimatlar silinir |
| `Cloud:Integration:PublishDelayMs` | 2000 | API değişikliklerini tek sürümde birleştirme süresi |
| `Cloud:Integration:IdempotencyHours` | 72 | |
| `Cloud:Integration:MaxBatchSize` | 1000 | |
| `Cloud:Integration:RequestsPerMinute` | 600 | İstemci başına |

## V1'de olmayanlar

- İleri tarihli iptal, sağlayıcıya özgü alan eşleme (örnek mesajla yapılacak, Master 17), değişiklik listesi (fark)
  biçiminde dosya.
- Webhook hedefi başına sıralı teslim garantisi.
- Gizli anahtar şifreleme anahtarının (KMS) döndürülmesi: anahtar dosyası değişirse eski kayıtlar okunamaz,
  hedeflerin anahtarı yenilenmelidir.

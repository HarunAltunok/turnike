# İmzalı QR profili (Master 12.3, 12.4)

Kutu imzalı QR'ı listede görmeden, internetsiz doğrular. Kullanım: liste dağıtıldıktan sonra (veya kutu buluttan
koptuktan sonra) eklenen bilet, ya da buluta bağlı olmayan yetkili bir kayıt cihazının ürettiği bilet.

## Biçim

JWS Compact, sabit **ES256** (P-256). Başlıkta yalnız `alg`, `kid`, `typ` olabilir; `typ` = `turnike-ticket+jws`.
`jku`, `jwk`, `x5u`, `crit` gibi alanlar ve başka algoritmalar reddedilir: QR, kendisini neyle doğrulayacağımızı
seçemez. Yük (kısa alan adları, kişisel veri yok):

| Alan | Anlam |
|---|---|
| `v` | profil sürümü (1) |
| `iss` | veren; anahtarın kayıtlı vereniyle aynı olmalı |
| `aud` | `turnike-edge` |
| `ten`, `exh` | firma ve etkinlik; kutununkiyle aynı olmalı |
| `tkt` | değişmez bilet kimliği |
| `cid` | kod kimliği; her basımda yeni, tek başına iptal edilebilir |
| `iat`, `nbf`, `exp` | üretim, başlangıç, bitiş (unix saniye); 2 dk saat sapması payı |
| `days`, `grp` | geçerli günler ve kapı grupları; boş = hepsi |

Ölçülen boy: yaklaşık 400 karakter. Uzun QR'ı her okuyucu okuyamaz; sahada en uzun kod telefonda, basılı kartta ve
okuyucuda denenmeli (Master 12.4). Yalnız kısa sayısal çıktı veren okuyucuda bu profil seçilmez.

## Kutuda karar

1. Kod bu profile ait değilse (üç parça değil veya `typ` farklı, örneğin başka sistemin JWT'si) olağan liste araması.
2. Profile ait ama geçersizse (bilinmeyen/iptal anahtar, imza, veren, hedef, firma, etkinlik, kapsam aşımı, bozuk biçim):
   **İmzalı QR geçersiz** (`SignatureInvalid`), liste aramasına düşmez. Çıkışta yine açılır, uyarı yazılır.
3. Süre dışındaysa `OutsideValidity`.
4. Kod kimliği iptal listesindeyse `Revoked` (bilet geçerli olabilir, bu kod değil).
5. Bilet listedeyse iptal ve durum listeden gelir, haklar listeyle imzanın kesişimidir.
6. Listede değilse imzadaki haklarla yeni bilet oluşur. Durumu ilk değiştiğinde (izinden önce) kutuya yazılır;
   saklanan "kod" yer tutucudur ve ham değerle aranamaz, her okutmada imza yeniden doğrulanır.
   Buluta `signed_ticket_seen` olayı gider.

## Anahtarlar

- **Bulut anahtarı**: `POST /api/signing-keys` (firma yöneticisi). Özel anahtar AES-256-GCM ile şifreli saklanır
  (`Cloud:Webhooks:SecretKeyPath` anahtarı, amaç etiketi ayrı: webhook sırrı imza anahtarı yerine konamaz).
- **Bağımsız üretici**: cihazda `turnike-tool qr keygen`, bulutta `POST /api/signing-keys/import` yalnız açık anahtarla.
  Kapı grubu veya gün kısıtı ve bitiş tarihi zorunlu. Veren kendisine tanınandan fazla hak üretemez.
- **Değişim**: yeni anahtar oluşturulur ve yeni liste sürümüyle kutulara gider (üretimde değil). Kutuların bu sürümü
  uyguladığı Saha sekmesinde görülünce `POST /api/signing-keys/{kid}/use`. Önceki anahtar emekli olur, kodları geçer.
- **Sızıntı**: `POST /api/signing-keys/{kid}/revoke`. Özel anahtar silinir, o anahtarla imzalı her kod reddedilir.
  Kutuya yeni listeyle ulaşır; aynı kid yapılandırmada sabit tanımlı olsa da iptal kazanır.
- Anahtar değişikliği, firmanın silinmemiş ve listesi olan bütün etkinliklerine yeni liste sürümü yayımlar.

## Kod üretimi

`POST /api/exhibitions/{id}/tickets/{ticketId}/signed-code` `{ "revokePrevious": true|false }` (operatör).
`revokePrevious` zorunlu: yeniden basımda eski kodun geçerliliği açıkça seçilir. Bilet etkin olmalı, haklar biletin
haklarıdır ve anahtarın kapsamını aşamaz. Bitiş, biletin (yoksa etkinliğin) son gününün sonu, etkinliğin saat diliminde.
Tek kod iptali: `POST /api/exhibitions/{id}/signed-codes/{codeId}/revoke`. Panel: Entegrasyon sekmesi.

## Sınırlamalar

- İmza içeriği şifrelemez, ekran görüntüsüyle kopyalanan kodu durdurmaz; durumu (içeride/dışarıda) kutu tutar.
- Panel kodu metin olarak verir; QR görseline çevirmek baskı sisteminin işi.
- Buluta bağlı olmayan üreticinin ürettiği bilet buluttaki bilet tablosuna eklenmez; yalnız olay olarak kaydedilir.
- Gerçek okuyucuyla uzun kod denemesi yapılmadı.

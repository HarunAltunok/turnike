# İlerleme günlüğü

Bu dosya kodun durumunu, tasarım belgelerinden bilinçli sapmaları ve neyin doğrulanıp neyin doğrulanmadığını kaydeder.
Tasarım belgeleri (Master, MIMARI-v0.1, SAHA-DONANIM) Harun'un 14 Aralık 2026 sürümleridir ve değiştirilmeden kopyalandı.

## 2026-12-14 · İlk uçtan uca dilim (V0.1–V0.3 kapsamının yazılım kısmı)

### Yapılanlar

- **Core**: saf karar motoru. Geçerlilik günleri etkinlik saat diliminde (Europe/Istanbul, başlangıç dahil), kapı grupları,
  tekrar giriş Off/Warn/Block, çıkışın her koşulda açılması (bilinmeyen, iptal, hazır değil, depolama hatası),
  sensörlü hatta bekleyen izin, süre dolunca **belirsiz** (önceki duruma dönmez), geç sensör, çift sensör, eskimiş iznin
  sensörü, iptal teyidi, teslim edilmemiş iznin geri alınması. Gerekçe sözlüğü Master 9.4.
- **CSV**: kodlar metin; baştaki sıfır, harf büyüklüğü, boşluk korunur. `;` ayırıcı (Türkçe Excel), BOM, tırnaklı alan,
  çok satırlı alan, Excel bilimsel gösterimi hata, `.0` eki uyarı, tekrarlı kod/referans hata. Hata varsa liste etkinleşmez.
- **Edge**: Minimal API + arka plan servisleri. Bellekte dizin, tek kilit altında sıralı karar. İzin kapıya dönmeden
  önce deneme + durum + izin + giden olay **tek SQLite işleminde** (WAL, `synchronous=FULL`). Yazma başarısızsa giriş
  reddi, çıkış açık, hazır durumu düşer, yazılabilir olunca geri gelir. Süre bütçesi aşılırsa izin gönderilmez ve
  geri alınır. Cihaz tekrarı (`requestId`) yeni hak doğurmaz; farklı içerikle aynı kimlik 409. Kiosk bileti 80 bit
  rastgele kod, istek kimliğine göre idempotent. Yeniden başlamada bekleyen izinler belirsize çekilir, saat geri
  gittiyse girişler görevliye. Başka etkinliğin veritabanı reddedilir. SQLite çevrimiçi yedek ucu.
- **Cloud**: PostgreSQL ham SQL. Firma, etkinlik, CSV içe aktarma (dış referans → kalıcı iç kimlik, aynı dosya
  etkisiz, eksik satır yalnız açık onayla iptal, kod takası), her sürüm değişmez tam liste + SHA-256 özet,
  304 desteği, idempotent olay kabulü (tekrar / çakışma ayrımı, olay başına kayıt noktası, kesintisiz sıra konumu),
  olaylardan son bilinen bilet durumu (yüksek revizyon kazanır), çevrimdışı kiosk biletlerinin sonraki sürüme girmesi,
  firma izolasyonu.
- **Panel** (`panel/`, React 19 + TypeScript + Vite, tek ekran): yerel Edge görünümü (hazırlık, doğrulanmış ve
  tahmini sayılar ayrı, karar gerekçeleri, hatlar, son kararlar, eşitleme kuyruğu, yanıt süresi) ve bulut görünümü
  (saha bağlantıları, kesintisiz sıra ve boşluk, aynı sayımlar). Veri eskidiğinde "ESKİ VERİ" etiketi.
  `npm run build:edge` paneli Edge'in `wwwroot` klasörüne koyar; böylece internet yokken de Edge adresinden açılır.
  Tailwind, shadcn, ECharts ve TanStack Query tek ekran için eklenmedi. Ekran görüntüleri: `docs/img/`.
- **Gerçek süreçlerle deneme**: Cloud ve Edge ayrı süreç (Release) olarak çalıştırıldı, 4.000 biletlik CSV curl ile
  yüklendi, Edge listeyi kendisi çekti, okutma/sensör/kiosk yapıldı, bulut kapatıldı (Edge karar vermeye devam etti,
  kuyruk birikti, panel hatayı gösterdi), Edge yeniden başlatıldı, bulut geri geldi, sayımlar eşitlendi.
- **Testler** (89, hepsi geçiyor, PostgreSQL 16 ile): çekirdek, CSV, Edge HTTP, bulut, uçtan uca demo akışı,
  kayıp onay, kesinti sırasında yeniden başlatma, bozuk/eski liste, iki yük senaryosu.

### Ölçümler (geliştirme konteyneri, 4 çekirdek, TestServer üzerinden, saha donanımı değil)

| Senaryo | Edge yanıtı p50 / p95 / p99 / max | Not |
|---|---|---|
| 2 kapı, 4.000 bilet, 4 eş zamanlı kaynak, 5.700 okutma | 1,8 / 3,0 / 4,6 / 28 ms | Kalıcı yazma dahil |
| 6 kapı, 10.000 bilet + 200 kiosk, 6 eş zamanlı kaynak, 14.700 okutma | 3,3 / 5,9 / 7,2 / 154 ms | Sensör olayları da aynı kilitte |

Edge ve bulut sayımları iki senaryoda da birebir eşit; 22.720 olay kesinti sonrası ~12 s'de aktarıldı.
Max değerlerdeki sıçramalar (WAL checkpoint / GC olabilir) incelenmedi. Gerçek SSD, mini PC ve güç kesintisinde
dayanıklılık **ölçülmedi** (Master 15.1 bunu cihaz üzerinde istiyor).

### Belgelerden bilinçli sapmalar ve belirsizlikte seçilen yol

1. **Fark paketi yok, her zaman tam liste + özet.** 10.000 bilet birkaç yüz KB. Master 11.3 fark zinciri,
   liste büyüyünce eklenebilir; sözleşme (`version`, `digest`) buna hazır.
2. **Tek outbox tablosu, JSON gövde.** Deneme ve karar tek olay (Master 8.1 buna izin veriyor). Yetki dönemi
   yapılandırmadan gelen sabit (varsayılan 1); soğuk yedek devrinde elle artırılır.
3. **Yan kapı kuralı her modda.** Sensörlü hatta açık izin varken aynı bilete ikinci izin verilmez (MIMARI §4).
   Sensörsüz hatta bekleyen izin oluşmadığı için bu kural orada devreye girmez.
4. **Engelleme modunda tahmini "içeride" de ret.** Belge "güvenilir içeride" diyor; operatör Block seçtiyse
   güvenilirliği kabul etmiş sayıldı. Belirsiz durumda görevli incelemesi.
5. **Sensörsüz hatta "uygulanmadı" bildirimi reddedilir (409).** Önceki durumu güvenle geri kurmak için ek veri
   gerekir; görevli düzeltmesi ayrı iş.
6. **Yeniden açılışta bütün bekleyen izinler hemen belirsiz.** Master 8.4 "eski monoton değerle karar alınmaz".
7. ~~**Cihaz kimliği**: mTLS yerine Edge başına API anahtarı; bulutta RLS yok.~~ Tur 2'de çözüldü (aşağıda).
8. **Ham QR günlüğe yazılmaz**, bilinmeyen kodlarda 16 hanelik SHA-256 öneki taşınır. Kısa kodlar için anahtarlı
   özet gerekir (Master 7.2), yapılmadı.
9. ~~**Excel (.xlsx) doğrudan okunmuyor.**~~ Tur 2'de çözüldü.
10. **SignalR yok**, panel durum ucunu 2 saniyede bir sorgular. Master K06 SignalR'ı canlı bildirim için öngörüyor; kalıcı
    aktarım zaten HTTPS.
11. Varsayılan dal `master` (repo boştu, ilk commit README ile açıldı).

### Doğrulanmayanlar

- Gerçek okuyucu, panel, turnike (V0.2). HTTP adaptörü genel bir sözleşme; hiçbir marka ile denenmedi.
- Gerçek ağ kesintisi ve salonlar arası bağlantı; testlerde WAN, HTTP işleyicisinde taklit edildi.
- Güç kesintisinde SQLite dayanıklılığı (fsync gerçekten diske gidiyor mu) ve 72 saat uzun çalışma.
- Soğuk yedekle devralma ve eski sisteme dönüş provaları (yalnız yedek alma ucu var).
- Windows hizmeti / systemd kurulumu (kod hazır, kurulum denenmedi).

### Sıradaki adımlar

1. Saha görüşmesi ve V0.2 masa testi: gerçek okuyucunun ne gönderdiği. Kod bunu bekliyor.
2. Güç kesintisi testi gerçek cihazda (mini PC veya hedef dizüstü), 10.000 biletle açılış süresi.
3. Soğuk yedek devri için yetki dönemi artırma prosedürü ve testi (T19).
4. mTLS + RLS (V0.4), xlsx okuma, anahtarlı kod özeti.

## 2026-12-14 · Tur 2: güvenlik, devralma, paketleme, kayıt entegrasyonu

### Yapılanlar

- **Güvenlik (Master 12)**: PostgreSQL satır düzeyi güvenlik, `ENABLE + FORCE` (tablo sahibi de tabi), her işlemde
  `set_config('turnike.tenant_id', ..., true)`. Uygulama ayrı, en az yetkili rolle bağlanır; süper kullanıcı,
  BYPASSRLS veya tablo sahibi rolle açılış reddedilir. Sıralı şema göçleri (danışma kilidi). Panel girişi
  (PBKDF2-SHA256 600k, kilitleme, IP başına sınır, oturum boşta/mutlak süre, çıkış ve parola değişiminde oturum iptali),
  roller platform_admin > tenant_admin > operator > viewer, denetim kaydı. Edge cihaz kimliği mTLS: kendi kök
  sertifikamız, parmak izi kaydı, iptal; sunucu sertifikası sabitleme. Edge yerel girişi ve rolleri.
- **Yedek ve devralma (Master 15.3)**: SQLite çevrimiçi yedeği ayrı okuma bağlantısıyla, `quick_check` sonrası başarı,
  isteğe bağlı AES-256-GCM parçalı şifreleme, manifest + SHA-256, saklama sayısı. `turnike-tool backup restore`
  soğuk yedeğe yeni kimlik ve daha yüksek dönemle geri yükler (eski kutunun ayrıldığı onaylanmadan çalışmaz).
  **Yetki dönemi**: etkinlik başına en yüksek dönem kazanır; geride kalan kutu girişleri reddeder (çıkış açık),
  kiosk kapanır, hazır değildir. Devir öncesi olayları yeni sahip özgün kimlikleriyle iletir; devirden sonra eski
  dönemde verilmiş karar inceleme kuyruğuna düşer. Devralma boşluğu onaylanana kadar Block kuralı uyarıya iner.
- **Paketleme (Master 6.3, 14.3)**: systemd birimleri (`Type=notify`, karar kilidine bağlı bekçi, sertleştirme),
  `install.sh` (özet doğrulama, yükseltme öncesi veritabanı kopyası, geri dönüş), Windows `install.ps1` (sanal servis
  hesabı, gecikmeli başlatma, çökmede yeniden başlatma, ACL, yalnız özel ağ için güvenlik duvarı), kendi içinde .NET
  taşıyan paketler (`deploy/publish.sh`, linux-x64/arm64, win-x64, SHA256SUMS, SSH imzası). Ayrıntı: PACKAGING.md.
  Edge örnek/kısa anahtarla ve düz parola özetiyle **başlamaz**.
- **xlsx içe aktarma (Master 13.1)**: CSV ile aynı doğrulama (`TicketTable`). Formül çalıştırılmaz (kayıtlı değer +
  uyarı, değer yoksa hata), makro yok sayılır, sayıya dönmüş kod: hücre biçimi "000000" ise görünen haliyle, değilse
  uyarıyla, ondalık/15+ hane hata. Tarih hücreleri (1900 ve 1904 sistemleri) ISO güne çevrilir. İlk görünür sayfa,
  Excel satır numarasıyla hata. Biçim içerikten tanınır; UTF-8 olmayan CSV Windows-1254 olarak okunup uyarılır.
- **Kayıt firması API'si ve webhook (Master 13.3)**: sözleşme INTEGRATION-API.md'de. İstemci anahtarı (yalnız özet
  saklanır, yenileme, iptal, kapsam), `Idempotency-Key` (aynı istek aynı yanıt, farklı içerik 409), kaynak revizyonu
  (stale / unchanged / conflict), açık iptal ve geri alma, toplu işlem, kaynak sınırı (dosya/kiosk biletlerine
  dokunmaz). Ertelenmiş tek sürüm yayını. Dağıtım durumu (yayımlanan / Edge'in indirdiği / uyguladığı). Bilet durumu
  veri yaşıyla. Geçişleri kabul sırasıyla çekme: sıra sayacı işlem sonunda kilitlenir, böylece devam konumu geç
  işlenen olayı atlamaz; eksik akışlar raporlanır. Webhook: işlemsel giden kutusu, HMAC-SHA256 imza (zaman bağlı,
  anahtar yenilemede çift imza), artan aralıkla tekrar, kalıcı hata/ölü durumları, yeniden teslim, gizli anahtar
  veritabanında şifreli, SSRF koruması (bağlantı anında adres denetimi), saklama temizliği.
- **Panel (Master 6.4, 14.1)**: tek uygulama hem Edge'de hem bulutta sunulur (`/health/live` hangisi olduğunu söyler).
  Bulut: giriş, firma/etkinlik seçimi, SignalR canlı özet (bağlantı yoksa yoklamaya düşer, "eski veri" uyarısı),
  liste yükleme (önce kontrol, sonra onay; eksik biletleri iptal ayrıca seçilir), bilet arama/iptal (QR kodu hiç
  gösterilmez, yalnız son 4 karakter), inceleme kuyruğu, dağıtım ve karar yetkisi devri, kapanış raporu (yerel gün,
  hat, yön, ret gerekçeleri, eksik sıra uyarısı) ve Excel indirme (kodlar metin, formül gibi başlayan değer etkisiz,
  her indirme denetim kaydında), entegrasyon anahtarları ve webhook teslimatları, kullanıcı/cihaz, denetim kaydı,
  platform ekranı. Edge: yerel giriş, eşitleme, yedek, saat onayı, devralma boşluğu onayı, yerel liste yükleme.
  Gerçek bulut + Edge üzerinde tarayıcıyla denendi (canlı güncelleme sayfa yenilemeden geldi).
- **HTTP okuyucu adaptörü (Master 10)**: hat anahtarı, hat başına hız ve gövde sınırı, cihaz bekleme sınırına göre
  bütçe, basit okuyucu profili ve kimliksiz cihazlarda kısa pencereli tekrar bastırma, ayrı kapı komutu (yalnız
  bağlantı kurulamazsa yeniden dener, belirsizlikte asla yeniden göndermez, uygulanmayan izin geri alınır). Hat
  sağlığı durumda. Ayrıntı: DEVICES.md.
- **MQTT (isteğe bağlı)**: bulut → kutu "değişiklik var" haberi (kutu HTTPS ile hemen eşitler), kutu telemetrisi ve
  çevrimiçi işareti, konu/firma doğrulaması, geliştirme için Mosquitto. HTTPS asıl kaynak. Ayrıntı: MQTT.md.
  Bu iş sırasında bulunan hata düzeltildi: her eşitlemedeki olağan yetki teyidi de "değişti" bildirimi üretiyordu;
  MQTT ile birleşince kutular sonsuz eşitleme döngüsüne girerdi. Artık yalnız gerçek yetki değişikliği bildirilir.
- **Edge içine gömülü MQTT aracısı (ESP32 kapı kartları için, Harun'un kararı)**: ayrı Mosquitto yok. Hat anahtarıyla
  kimlik, yalnız kendi hattının konuları, kalıcı oturum yok. Açma kararı QoS 0, saklanmaz, MQTT 5 ömrü + payload'da
  `grantId` ve `expiresAt` (varsayılan 3 sn); cihaz süresi geçmiş veya tekrar eden izni uygulamaz. Teyit
  (`applied/expired/rejected/duplicate`) gelmezse sonuç "bilinmiyor", uygulanmadıysa izin geri alınır. Geçişler QoS 1,
  tekrar gönderilebilir, `sensorEventId` ile tek sayılır, diske yazılmadan PUBACK yok. Son vasiyetle çevrimdışı işareti.
  HTTP ve MQTT yolları ortak hat hız sınırını kullanır. Sanal ESP32: `turnike-tool device simulate`. Panel hat
  tablosunda cihaz bağlantısı ve komut teyitleri. Ayrıntı: MQTT.md.
- **Bulut → Edge canlı kanalı SignalR'a taşındı** (`/hubs/edge`, Harun'un tablosu: Cloud ↔ Edge HTTPS + SignalR).
  Yalnız kutu kimliği bağlanır, yalnız kendi firmasının etkinliği. Bulut tarafı MQTT köprüsü isteğe bağlı ikinci yol
  olarak kaldı, varsayılan kapalı.
- **İzleme ve alarm (Master 14.2)**: kutudan 10 sn'de bir HTTPS sağlık sinyali, bulutta 13 alarm kuralı (kutu
  sessiz, hazır değil, depolama, saat, eşitleme gecikmesi, eski liste, disk, yedek, yanıt süresi, kapı kartı kopuk,
  kapı komutu sorunu, sensör şüpheli, kutu yok), alarm kaydı (ilk görülme, yer, sorumlu, aksiyon, kapanış), imzalı
  webhook, panelde Alarmlar sekmesi ve kutu sağlık tablosu. Gerçek bulut + kutuyla denendi: kutu kapatılınca 30 sn
  sonra kritik alarm açıldı, panelden üstlenildi, kutu açılınca kendiliğinden kapandı. Ayrıntı: MONITORING.md.
- **KVKK saklama ve silme (Master 12.5)**: etkinlik başına silme tarihi + onaylayan, tarih gelince otomatik silme
  (etkinliğin saat dilimine göre), elle silmede etkinlik kimliğiyle teyit. Biletler, kod listeleri, içe aktarma
  hataları, webhook kayıtları silinir; olay gövdelerinde yalnız hat/zaman/sonuç kalır; kapanış raporu silmeden önce
  saklanır ve aynen döner. Silinen etkinliğe veri girmez, kutuya liste verilmez. Kutu tarafı için
  `turnike-tool edge wipe` (gönderilmemiş veri varsa reddeder). Ayrıntı: RETENTION.md.
- **İmzalı QR profili (Master 12.3, 12.4)**: ES256 JWS, sabit algoritma, önceden dağıtılan açık anahtarlar, veren
  kapsamı, kod kimliğiyle tek kod iptali, iki adımlı anahtar değişimi, acil anahtar iptali. Kutu listede olmayan imzalı
  bileti internetsiz doğrular; bozuk imza liste aramasına düşmez, çıkış yine açık. Bulut anahtar yönetimi, kod üretimi,
  panel bölümü, `turnike-tool qr keygen/sign`. Bulunan hata: aynı saniyede üretilen anahtar ve kod reddediliyordu
  (anahtar başlangıcı saniye altı, `iat` saniye); karşılaştırma saniyeye indirildi. Ayrıntı: SIGNED-QR.md.
- **Gölge pilot (Master 19.1, 19.2)**: `turnike-tool shadow replay` (geriye dönük tekrar, durum eski sistemin kabulleriyle
  ilerler) ve `shadow compare` (gölge kutusunun kayıtları ile eski sistem; işlem kimliği, yoksa hat + kod özeti +
  pencere, birden çok aday eşlenmez). Kapsam, uyum ve 19.2 hücreleri; ham QR rapora yazılmaz. Edge'de gölge hattı
  (`Shadow: true`): karar kaydedilir, açma, izin ve durum yok, komut tanımlanamaz. Ayrıntı: SHADOW-PILOT.md.
- **Etkinlik kontrol listesi (Master 19.3, 19.4)**: canlı pilot öncesi (10 madde), açılıştan önce ve kapanış.
  Durumu yetkili kişi işaretler (tamam için kanıt, kabul edilen risk için gerekçe zorunlu; gerekli madde "uygulanmaz"
  olamaz). Karar sahibi, liste sürümü, yedek, saat/disk, kuyruk, alarm, belirsiz geçiş ve saklama için sistem kendi
  verisinden kanıt gösterir ama durumu değiştirmez. Panelde "Kontrol listesi" sekmesi, indirilebilir tutanak,
  her değişiklik denetim kaydında. Ayrıntı: CHECKLIST.md.
- **Kararsız iki test sağlamlaştırıldı**: SignalR testi geç gelen haberleri beklemeden sayıyordu; saklama testi arka
  plan silme servisiyle yarışıyordu (testlerde otomatik silme kapalı).
- **Küçük düzeltmeler**: geliştirme ayarlarındaki ilk yönetici parolası kendi parola kuralına takılıp bulutu
  başlatmıyordu; karar olayında `reason` yoksa veri kabulü 500 veriyordu (artık "Unspecified").

### Belgelerden sapmalar (Tur 2)

1. **Edge API anahtarı geliştirmede hâlâ var** (`Cloud:AllowEdgeApiKeys`), üretim örneğinde kapalı. Sahada mTLS.
2. **Ters vekil arkasında mTLS** için `Cloud:Mtls:ForwardedHeader` var ama yalnız birim testle sınandı.
3. **Webhook teslim sırası garanti değil.** Sıra gereken tüketici `passes` ucunu kullanır (Master'ın "veri çekerek
   eksik tamamlama" yolu).
4. **İleri tarihli iptal yok**; `effectiveAt` gelecekteyse 400.
5. **API değişiklikleri ~2 sn gecikmeyle** yayımlanır (her kayıtta 10.000 biletlik tam liste üretmemek için).
6. **Geçiş olaylarının kabul sırası** firma başına tek sayaç satırıyla verilir; aynı firmanın eşzamanlı veri kabulleri
   yalnız son adımda (sayaç güncellemesi → commit) sıralanır.

7. **Edge paneli canlı bağlantı kullanmaz**; yerel ağda 2 sn yoklama yeterli ve daha basit (Master 6.4 SignalR'ı bulut
   ekranı için tanımlar).
8. **Hat tanımları panelden düzenlenmez**; kutunun yapılandırma dosyasındadır (servis yeniden başlatılır). Saha
   sırasında hat değişikliği nadir ve kontrollü olmalı.
9. **MQTT telemetrisi bulutta bellekte**; kalıcı rapor verisi değildir. Birden çok bulut örneğinde her örnek kendi
   aboneliğinden görünüm kurar.
10. **Basit okuyucu profilinde tekrar bastırma** gerçek ikinci okutmayı da yutabilir (pencere 1,5 sn); bilinen sınırlama.
11. **MQTT cihazında karar ve açma aynı mesajdır** (`decision`, `open=true` + `grantId`). ESP32 hem okuyucu hem röle
    denetleyicisi olduğu için ayrı komut konusu gerekmedi.
12. **Cihaz saati**: `expiresAt` mutlak zamandır; cihaz saati senkron değilse `ttlMs` (alındığı andan itibaren) esas
    alınmalı. ESP32 yazılımı ikisinden erken dolanı kullanmalı.

13. **Sabit yasal saklama süresi varsayılmadı.** Master belgesi süreyi organizatörle belirlemeyi söylüyor; tarih
    girilmemiş etkinlik otomatik silinmez, panel bunu "canlıya geçiş koşulu" uyarısıyla gösterir.
14. **Kutu silmesi dosya silmedir**, güvenli üzerine yazma değil; sahada disk şifreleme önerilir.

15. **İmzalı QR anahtarları liste içinde dağıtılır** (ayrı kanal yok). Anahtar değişikliği firmanın bütün etkin
    listelerine yeni sürüm yayımlar; "kutu anahtarı aldı mı" sorusunun cevabı "o liste sürümünü uyguladı mı"dır.
16. **Bağımsız üreticinin bileti buluttaki bilet tablosuna girmez**, yalnız `signed_ticket_seen` olayı olarak
    kaydedilir. Kayıt firmasına iletilmesi gerekirse webhook olarak eklenecek.
17. **Kontrol listesi maddeleri sabit katalogdur** (Master 19.3/19.4 tablosundan); firmaya özel madde eklenmez. Ek
    ihtiyaç not alanına yazılır; sık tekrar ederse kataloğa alınır.

### Doğrulanmayanlar (Tur 2)

- Gerçek systemd altında `install.sh`, gerçek Windows'ta servis kurulumu, ARM paketinin gerçek cihazda çalışması.
- Gerçek bir kayıt firmasının sistemiyle uçtan uca deneme ve sağlayıcıya özgü alan eşleme.
- İnternete açık bulutta webhook SSRF korumasının gerçek DNS ile davranışı (testler döngü adresiyle, koruma kapalı).
- Gerçek okuyucu ve röle denetleyicisiyle HTTP adaptörü; gerçek Mosquitto ile TLS + ACL.
- Gerçek ESP32 + Espressif MQTT istemcisiyle gömülü aracı; aracının TLS ucu; SignalR'ın gerçek ağda WebSocket + mTLS ile
  çalışması (testler uzun yoklamayla).
- Panelin mobil/tablet görünümü ve ekran okuyucu erişilebilirliği ayrıca denenmedi.

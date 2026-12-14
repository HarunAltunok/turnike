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
7. **Cihaz kimliği**: mTLS yerine Edge başına API anahtarı; bulutta RLS yok, sorgular firma kimliğiyle süzülüyor.
   V0.4'e bırakıldı. Yerel API HTTP (HTTPS sertifikası saha kurulumunda).
8. **Ham QR günlüğe yazılmaz**, bilinmeyen kodlarda 16 hanelik SHA-256 öneki taşınır. Kısa kodlar için anahtarlı
   özet gerekir (Master 7.2), yapılmadı.
9. **Excel (.xlsx) doğrudan okunmuyor**, yalnız CSV. Excel'den "CSV UTF-8" olarak kaydedilmeli, kod sütunu metin.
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

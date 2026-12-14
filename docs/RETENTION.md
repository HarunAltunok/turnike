# KVKK saklama ve silme (Master 12.5)

Ziyaretçi verisi etkinlik bittikten sonra süresiz tutulmaz. Her etkinlik için bir **silme tarihi** ve bu tarihi
onaylayan kişi (veri sorumlusu adına) kaydedilir. Tarih gelince bulut kişisel veriyi siler; kimliksiz sayılar kalır.

## Akış

1. Firma yöneticisi panelde **Etkinlikler → Saklama ve silme** bölümünden silme tarihini ve onaylayanı girer
   (`PUT /api/exhibitions/{id}/retention`). Tarih etkinliğin son gününden sonra olmalı; onaylayan zorunlu. Denetim
   kaydına `retention_set` düşer.
2. Tarih geldiğinde (etkinliğin kendi saat dilimine göre) bulut servisi silmeyi kendisi yapar
   (`Cloud:Retention:AutoPurge`, saatte bir kontrol). İstenirse yönetici tarihten önce, etkinlik bittikten sonra elle
   siler: `POST /api/exhibitions/{id}/purge` gövdesinde `confirm` = etkinlik kimliği (yanlışlıkla silmeye karşı).
3. Silmeden hemen önce kapanış raporu (hat/saat bazlı sayılar) saklanır; silmeden sonra `/report` bu raporu döner.
   Denetim kaydına `exhibition_purged`, kanıt tablosuna (`exhibition_purges`) silinen satır sayıları düşer.

## Ne silinir, ne kalır

| Silinir / boşaltılır | Kalır |
|---|---|
| Biletler, bilet durumu görünümü, çakışma kayıtları | Etkinlik adı, tarihleri, hatlar |
| Liste anlık görüntüleri (kod listesi) | Liste sürüm numaraları |
| İçe aktarma sonuçları (satır hataları) | Kapanış raporu (kimliksiz sayılar) |
| Webhook teslim kayıtları | Kararların sayıları (bilet bağlantısı kesilir) |
| Olay gövdelerindeki bilet/kod/izin alanları (yalnız hat, zaman, sonuç, neden kalır) | Denetim kaydı, alarm kaydı |

Silinmiş etkinliğe yeni veri alınmaz (409), kutular liste isteyince 410 alır, ikinci silme 409 döner.

## Sahadaki kutu

Bulut silmesi sahadaki kutunun diskine dokunamaz. Etkinlik sonunda kutu kapatılmadan önce:

```
turnike-tool edge wipe --db /var/lib/turnike/edge.db --backups /var/lib/turnike/backups
```

Araç buluta gönderilmemiş olay varsa reddeder (`--force-unsynced` ile bilerek geçilir), veritabanını ve WAL/SHM
dosyalarını, verilirse yedekleri siler ve kanıt olarak silinen dosyaları ve zamanı yazar.

## Sınırlamalar

- PostgreSQL silinen satırları hemen diskten atmaz (VACUUM); bulut yedekleri kendi saklama süresine göre döner.
  Yedek saklama süresi sözleşmede yazılmalı.
- Kutu silmesi dosya silmedir, güvenli üzerine yazma değildir. Disk şifreleme (LUKS/BitLocker) sahada önerilir.
- Silme tarihi girilmemiş etkinlik otomatik silinmez; panel bunu uyarı olarak gösterir.

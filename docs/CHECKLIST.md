# Etkinlik kontrol listesi

Master 19.3 (canlı pilot öncesi) ve 19.4 (açılış ve kapanış) tablolarının uygulanmış hali. Amaç: "hazırız" sözünü
imzalı kanıta bağlamak. Belge hazırlandı diye madde tamamlanmış sayılmaz.

## Aşamalar

| Aşama | Ne zaman | Madde |
|---|---|---|
| Canlı pilot öncesi | Gerçek ziyaretçiye kapı açmadan önce bir kez | Cihaz uyumu, hatlar, gölge sonuçları, ağ, kiosk, çıkış, KVKK, güç ve kurtarma, eski yola dönüş, başarı ve durdurma ölçüleri |
| Açılıştan önce | Her etkinlik günü | Test biletiyle her hat, son liste sürümü, yedek zamanı, saat ve disk, kiosk ve yerel ekran, geri dönüş sorumlusu, deneme verisi (isteğe bağlı) |
| Kapanış | Etkinlik bitiminde | Yeni giriş kapalı ve çıkış açık, kuyruk boş, açık alarm yok, farklar, rapor, organizatör kabulü, saklama planı |

## Kurallar

- Durumlar: **Açık**, **Tamam**, **Kabul edilen risk**, **Uygulanmaz**.
- "Tamam" için kanıt yazılır (ne denendi, nerede kayıtlı). Otomatik kontrolü olan maddede not isteğe bağlıdır.
- "Kabul edilen risk" ve "Uygulanmaz" gerekçesiz kaydedilmez. Gerekli madde "uygulanmaz" yapılamaz; riski kabul eden
  kişi gerekçesiyle kayda geçer.
- Gerekli maddelerin hepsi "tamam" veya "kabul edilen risk" olunca aşama **hazır** görünür. Biri yeniden açılırsa aşama
  tekrar "hazır değil" olur.
- İşaretleme operatör yetkisi ister, görüntüleme izleyici yetkisiyle yapılır. Her değişiklik denetim kaydına yazılır
  (`checklist_done`, `checklist_accepted_risk` ...).

## Otomatik kontroller

Sistem kendi verisinden kanıt gösterir, **durumu değiştirmez**:

| Kontrol | Bakılan |
|---|---|
| Karar sahibi | Etkinliğin karar yetkisi bir kutuda mı (kutu ve dönem) |
| Liste sürümü | Kutuların sağlık sinyalindeki liste sürümü bulutta yayımlanan son sürüm mü, sinyal taze mi |
| Yedek | Yedek açık ve son yedek, aralığın iki katından eski değil |
| Saat ve disk | Saat güvenilir, depolama sağlıklı, açık saat/disk alarmı yok |
| Kuyruk | Kutuda buluta gönderilmemiş olay yok ve sinyal taze (eski sinyal "boş" sayılmaz) |
| Alarm | Etkinliğin açık alarmı yok |
| Belirsiz geçiş | Geçişi belirsiz bilet yok |
| Saklama | Silme tarihi ve onaylayan girilmiş (RETENTION.md) |

## Kullanım

- Panel: **Kontrol listesi** sekmesi. "Tutanağı indir" basılabilir Markdown tutanak verir (aşama durumu, sorumlu,
  kanıt, kim ve ne zaman, otomatik kontrol sonucu).
- API: `GET /api/exhibitions/{id}/checklist`, `PUT /api/exhibitions/{id}/checklist/{madde}` (`status`, `note`,
  `owner`), `GET /api/exhibitions/{id}/checklist.md`.

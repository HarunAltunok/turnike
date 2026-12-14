# İzleme ve alarm (Master 14.2)

## Sağlık sinyali

Her kutu buluta `Edge:Cloud:HeartbeatSeconds` (varsayılan 10 sn) aralıkla `POST /api/edge/heartbeat` gönderir.
Eşitlemeden bağımsızdır. İçerik: hazır mı (ve neden değil), saat güveni, depolama, dönem ve yetki durumu, liste sürümü,
bekleyen olay sayısı ve en eskisinin zamanı, son başarılı gönderim, yedek durumu, boş disk, yanıt süresi p95 ve hat
bazında cihaz bağlantısı, kapı komutu sorun sayacı, sensörlü hatta "son doğrulanmış geçişten beri geçişsiz dolan izin"
sayısı. Bulut her kutunun yalnız son sinyalini tutar (`edge_health`, firma izolasyonlu). Kutu başka kutu adına veya
başka firmanın etkinliği için sinyal gönderemez.

## Alarm kuralları

Yalnız **bugün etkin** etkinlikler (etkinliğin saat dilimindeki gün, `days` içinde) izlenir. Karar yetkisini tutan kutu
beklenen kutudur.

| Alarm | Önem | Koşul (varsayılan eşik, `Cloud:Monitoring`) |
|---|---|---|
| Kutu yok | uyarı | Etkinlik günü ama yetkiyi alan kutu yok |
| Kutu sessiz | kritik | 3 ardışık sinyal yok (`HeartbeatSeconds` × `MissedHeartbeats` = 30 sn). WAN mı kutu mu sahada yerel panelle ayrılır. Sessizken eski sinyalin içeriğinden alarm üretilmez |
| Girişe hazır değil | kritik | Kutu hazır değil (çıkışlar serbest) |
| Depolama hatası | kritik | Kutu SQLite'a yazamıyor |
| Saat sorunu | uyarı | Saat güvenilmez veya bulutla fark > `MaxClockSkewSeconds` (5) + sinyal aralığı |
| Eşitleme gecikmesi | uyarı | En eski gönderilmemiş olay > `BacklogMinutes` (5 dk) |
| Eski liste | uyarı | Yayımlanan sürüm `StaleListMinutes` (3 dk) sonra hâlâ kutuda değil |
| Disk az | uyarı | Boş disk < `MinDiskFreeMb` (1024) |
| Yedek eski | uyarı | Otomatik yedek açıkken son başarılı yedek > 2 × aralık + `BackupGraceMinutes` |
| Yanıt süresi yüksek | uyarı | p95 > `LatencyP95WarnMs` (50 ms) |
| Kapı kartı kopuk | uyarı | MQTT cihazı bağlı değil (son vasiyet veya kopma) |
| Kapı komutu sorunu | uyarı | Komut teyidi/uygulanması sorun sayacı son `LaneCommandWindowMinutes` (5 dk) içinde arttı |
| Sensör şüpheli | uyarı | Sensörlü hatta son doğrulanmış geçişten beri ≥ `SensorMissThreshold` (5) izin geçişsiz doldu |

Trafik olmaması tek başına arıza sayılmaz; sessiz HTTP okuyucu için alarm yoktur.

## Yaşam döngüsü

Gözlemci `EvaluateSeconds` (5 sn) aralıkla çalışır. Yeni koşul alarm açar (ilk görülme), süren koşul son görülmeyi
günceller, koşul geçince alarm kendiliğinden kapanır. Operatör alarmı **üstlenir** ve aldığı aksiyonu yazar
(`POST /api/alarms/{id}/ack`, denetim kaydına geçer). Açılış ve kapanış `alarm` kategorili imzalı webhook
(`alarm.raised`, `alarm.cleared`) olarak gider; nöbetçi telefon bildirimi bu webhook'u alan bir servisle kurulur.
Panelde **Alarmlar** sekmesi ve her sekmenin üstünde açık alarm şeridi; **Saha ve yetki** sekmesinde kutu sağlık tablosu.

## Doğrulanmamış / kapsam dışı

- Eşikler öneridir, pilotta ayarlanacak.
- "İnternet de kesikken bağımsız yerel cihazdan uyarı" (Master 14.2) donanım gerektirir; kapsam dışı. Sahada kutunun
  yerel paneli durumu gösterir.
- Bulut yeniden başlarken kutunun ilk sinyali gelene kadar kısa süreli "kutu sessiz" alarmı açılıp kapanabilir.
- Birden çok bulut örneği aynı anda gözlemci çalıştırırsa alarmlar tekil indeksle korunur ama kapı komutu sayaç
  penceresi örnek başına bellektedir.

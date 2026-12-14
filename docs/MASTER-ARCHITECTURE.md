# Master Architecture
## Fuar ve kongreler için çevrimdışı QR geçiş sistemi

**14 Aralık 2026 · Tasarım revizyonu 1 · Saha doğrulaması bekliyor**

| Belgenin konusu | Karar |
|---|---|
| Ürün | Mevcut kayıt firmaları, okuyucular ve turnikelerle çalışabilen yerel geçiş ve kayıt hizmeti |
| İlk pazar | İstanbul'daki fuar ve kongreler. Sonra başka şehirler, festivaller ve lisanslı kurulumlar |
| Referans saha | Ortalama 4.000, üst planlama noktası 10.000 ziyaretçi. İlk model 4 giriş ve 2 çıkış hattı |
| Ana ilke | **Kapsamlı tasarla, modüler geliştir, aşamalı devreye al.** Değişikliği pahalı kararları şimdi ayrıntılandır. Diğerleri için sorumluluk sınırını ve yeniden ele alma koşulunu kaydet. |
| İlk ürün | C# ve .NET, yerel Edge, bulutta PostgreSQL, React ve TypeScript panel. Aynı geçiş hakkı için bir aktif karar sahibi |
| İlk kanıtlar | İlk günden saha araştırması, V0.2'de gerçek okuyucu, V0.5'te gölge pilot, V0.6'da koşullu canlı deneme |
| Bugünkü durum | Mimari tasarım ve kamuya açık kaynak incelemesi. Yazılım, fiziksel uyumluluk, kapasite ve satış henüz kanıtlanmadı. |

**Kısa karar.** Altı mevcut turnikenin aynı yerel bilgisayardan yönetilebilmesi için her hattın karar öncesi verisini alabilmemiz, doğru hatta zamanında yanıt verebilmemiz ve üreticinin bu çalışma biçimini desteklemesi gerekiyor. Bu sağlanırsa altı Raspberry Pi, altı yeni okuyucu veya altı yeni röle satın alma zorunluluğu yok. Birleşme noktasının yalnızca ağ anahtarı ya da raporlama sunucusu çıkması halinde entegrasyon yolunu değiştiririz.

İnternet varken de geçiş kararını sahada veririz. İnternet kesilince önceden alınmış biletler ve aynı yerel ağa bağlı kayıt masası çalışmaya devam eder. İnternet kesintisi, salon bağlantısının kopması ve ana bilgisayarın kaybı ayrı vakalardır. Her birinin kabul testi vardır.

**Belgenin kullanımı.** Bu metin ürün kararları için ana başvuru kaynağıdır. [İlk mimari ve saha planı](MIMARI-v0.1.md) ile [fotoğraflı donanım araştırması](SAHA-DONANIM.md) korunur. Sürüm sırası ve tasarım derinliği bakımından bu metin esas alınır. Bölümlerdeki alan listeleri mantıksal anlamları tanımlar. Bunlar fiziksel tablo sayısı, cihaz üreticisine dayatılan mesaj biçimi veya uygulama kodu değildir.

### İçindekiler

| Ürün ve saha | Kalıcı sözleşmeler | İşletme ve doğrulama |
|---|---|---|
| [01 · Ürün ve sınırlar](#01-ürün-ve-sınırlar) | [07 · Bilet ve kimlik](#07-bilet-ve-kimlik) | [15 · Kesinti ve kurtarma](#15-kesinti-ve-kurtarma) |
| [02 · Mimari görünüm](#02-mimari-görünüm) | [08 · Geçiş olayları](#08-geçiş-olayları) | [16 · Kapasite ve ölçüm](#16-kapasite-ve-ölçüm) |
| [03 · Modül haritası](#03-modül-haritası) | [09 · Karar ve durum](#09-karar-ve-durum) | [17 · Test ve simülasyon](#17-test-ve-simülasyon) |
| [04 · Saha araştırması](#04-saha-araştırması) | [10 · Cihaz sözleşmesi](#10-cihaz-sözleşmesi) | [18 · Sürüm planı](#18-sürüm-planı) |
| [05 · Fiziksel kurulum](#05-fiziksel-kurulum) | [11 · Senkronizasyon](#11-senkronizasyon) | [19 · Pilot dosyası](#19-pilot-dosyası) |
| [06 · Teknoloji kararları](#06-teknoloji-kararları) | [12 · Firma izolasyonu ve QR](#12-firma-izolasyonu-ve-qr) | [20 · Maliyet ve gelir](#20-maliyet-ve-gelir) |
| [21 · Karar günlüğü](#21-karar-günlüğü) | [13 · Kayıt ve entegrasyon](#13-kayıt-ve-entegrasyon) | [14 · Panel ve işletim](#14-panel-ve-işletim) |
| [22 · Açık kararlar](#22-açık-kararlar) | [23 · Sözlük](#23-sözlük) | [24 · Başlangıç çalışmaları](#24-başlangıç-çalışmaları) |

## 01 Ürün ve sınırlar

### 1.1 Hangi soruna para ödenir?

Ziyaretçi telefondaki QR'ı okutuyor. Okuyucu ses veriyor ama turnike hemen serbest kalmıyor. Görevli ikinci kez okutuyor. Ziyaretçi yan hatta geçiyor. Bir süre sonra ilk izin de gelebiliyor. Kuyruk, mükerrer karar ve güvenilmez sayaç aynı olayın farklı sonuçları olabilir. Bu anlatım ilk problem hipotezimizdir. Henüz ölçülmüş bir müşteri vakası yok.

| Paydaş | Yapmak istediği iş | Satın alma veya kabul ölçüsü |
|---|---|---|
| Organizatör | Açılışta ziyaretçiyi bekletmeden almak, katılımı raporlamak | Benzer yoğunlukta bekleme, müdahale sayısı, etkinlik sonunda açıklanabilen farklar |
| Kayıt firması | Mevcut QR'ları, son dakika kayıtlarını ve iptalleri korumak | Tekilleştirilmiş kayıt, ulaşan liste sürümü, hızlı uzlaştırma |
| Turnike kiralama firması | Filoyu ve teknik ekibi değiştirmeden hizmet vermek | Uyumluluk kanıtı, kurulum zamanı, eski sisteme dönme becerisi |
| Mekân ve BT | Salonlar arası erişimi, yetkileri ve çıkış düzenini korumak | Onaylı ağ ve cihaz listesi, müdahale sorumlusu, kesinti provası |
| Görevli | Bir ret aldığında ne yapacağını bilmek | Anlaşılır sebep, bağlı kayıt masası, yetkili düzeltme |
| Ziyaretçi | Aynı biletle geçerli günlerde giriş, çıkış ve yeniden giriş yapmak | Bekleme, tekrar okutma ve gereksiz kişisel bilgi taleplerinin azalması |

**Satış hipotezi.** Mevcut düzenle bütünleşme, internetten bağımsız yeni kayıt ve ölçülebilir geçiş kalitesi birlikte değer yaratabilir. [Wibilet](https://wibilet.com/tr/qr-kodlu-giris-sistemi) turnike entegrasyonunu, [eventIQ](https://www.eventiq.com.tr/tr/features/onsite-check-in) kayıt ve yaka kartı akışını, [pretixSCAN](https://pretix.eu/about/en/scan) çevrimdışı kontrolü zaten sunuyor. Ürünün farkını sahadaki karşılaştırma gösterecek. Rakiplerin belirli müşterilerde nasıl kurulduğu bilinmiyor.

### 1.2 Gecikmeyi nerede arayacağız?

| Gözlem noktası | Aranan kanıt | Muhtemel iyileştirme |
|---|---|---|
| Kuyruğa katılma → QR'ı hazır etme | Dakikada gelenler, bilet arama, kayıt ve baskı kuyruğu | Yönlendirme, kayıt masası kapasitesi |
| QR gösterimi → okuyucunun kodu çözmesi | Telefon ve kâğıt farkı, ışık, açı, odak, ilk denemede başarı | Okuyucu seçimi ve konumlandırma |
| Okuyucu → isteği gönderen uygulama | Kodun tamamı, sonlandırıcı, cihaz tamponu, uygulama beklemesi | Uygulama veya adaptör düzeltmesi |
| Uygulama → karar → yanıt | Aynı işlem kimliğiyle istemci ve sunucu süreleri, tekrar ve zaman aşımı | Yerel karar, veri erişimi ve kuyruk iyileştirmesi |
| Yanıt → mekanizmanın serbest kalması | Uygulandı bildirimi veya izinli fiziksel gözlem | Üretici ayarı ve servis incelemesi |
| Serbest kalma → fiziksel geçiş | Dönüş, vazgeçme, sıkışma, hat başına çevrim | Hat kapasitesi ve saha düzeni |

Okuyucunun sesi yalnızca optik okumayı gösterebilir. Yetkili erişimle uygulama günlüklerini, mevcut sunucu istek kimliğini ve cihaz ekranını sentetik bir bilet üzerinden karşılaştırırız. Ağ geçidinin adresi gerçekte isteği başlatan cihazı tek başına tanımlamaz. Ölçemediğimiz aralığı toplam süre içinde bırakırız. Yerel karar zaten mevcutsa önce dar boğazı tekrar belirleriz.

### 1.3 Değişmeyecek ürün ilkeleri

1. Bulut erişimi, geçiş isteğinin tamamlanması için ön koşul olamaz. Yerel listede bulunmayan bilet için otomatik bulut beklemesi yoktur.
2. Her kararın kaynağı, sürümü, gerekçesi ve kanıt seviyesi izlenebilir. Fiziksel geçiş ile verilen iznin sayıları ayrı kalır.
3. Giriş hataları çıkışı kısıtlayamaz. Bağımsız kaçış düzenini mekân işletir.
4. Bir biletin aynı alana eş zamanlı iki girişini kesin engellemek için ortak ve erişilebilir bir karar sahibi gerekir.
5. Fiziksel cihazın desteklemediği bilgi üretilmez. Uyum iddiası model, sürüm, bağlantı ve test tarihiyle sınırlıdır.
6. Veri kaybı, geç gelen iptal, tahmin ve insan müdahalesi raporda görünür. Operatör geçmişi sessizce değiştiremez.
7. Bir görevin fonksiyonel kapsamı geniş olabilir. Yeni süreç, sunucu veya donanım eklemek için ölçülmüş ihtiyaç aranır.

## 02 Mimari görünüm

### 2.1 Sistem bağlamı

    Kayıt firması / organizatör                 Merkez operasyonu
         Excel · CSV · API                       Web paneli
                 ↓                                   ↕
    ┌────────────────────── BULUT ─────────────────────────┐
    │ Firma · etkinlik · bilet · politika · entegrasyon    │
    │ ASP.NET Core             PostgreSQL                  │
    └─────────────────────────┬────────────────────────────┘
                   HTTPS ↕    │    SignalR bildirimi
           Mekân interneti veya 4G yönlendirici
    ─────────────────────── WAN sınırı ─────────────────────
    ┌─────────────────────────┴────────────────────────────┐
    │ SAHA · Tek aktif Edge                                │
    │ Yerel API → karar çekirdeği → kalıcı karar ve kuyruk │
    │ Bellekte dizin · SQLite · eşitleme · yerel panel     │
    └─────────┬──────────────────┬───────────────────┬─────┘
              ↕                  ↕                   ↕
       Kayıt masası      Desteklenen adaptör    Yerel gözlemci
       veya kiosk                ↕              ve görevli
                     Panel / uygulama / okuyucu
                                 ↕
                   G1  G2  G3  G4  Ç1  Ç2
       Ayrı konumda tutarlı yedek ve pasif kurtarma kutusu

Şema mantıksal veri akışını gösterir. G1–G4 giriş, Ç1–Ç2 çıkış yönünde çalışan örnek hatlardır. Ortak bir fiziksel panel bulunduğu varsayılmıyor. Gözlemci ana kutudan bağımsız bir görevli bilgisayarında da olabilir.

### 2.2 Karar yetkisi

| Konu | Asıl kayıt ve yetki | Diğer tarafın gördüğü |
|---|---|---|
| Firma, etkinlik, izin grupları, politika | Yetkili bulut yönetimi | Edge'in doğrulayıp etkinleştirdiği son sürüm |
| Harici kayıt ve iptal | Yetkili kayıt kaynağı üzerinden bulut | Edge'in uyguladığı son kaynak sürümü, varsa ayrıca yerel engel |
| İnternetsiz yeni bilet | Atanmış yerel Edge | Bulut kabul edince aynı kimlikli bilet |
| İzin, bekleyen hak, içeride durumu | Etkinlik ve kontrol alanı için aktif karar sahibi | Bulutun son bildiği durum ve güncellik |
| Fiziksel dönüş | Cihazın sağladığı gözlem | Edge'de ilişkilendirilmiş kanıt veya ilişkisiz olay |
| Cihaz eşlemesi | Yetkili saha kurulumu ve doğrulanmış yapılandırma | Merkezde sürüm ve uygulanma durumu |
| İstisna ve düzeltme | Yetkili görevlinin gerekçeli işlemi | Önceki kaydı koruyan yeni olay |

V1'de bir etkinlikte tek karar alanı ve tek aktif Edge kullanılır. Aynı alana açılan farklı kapı grupları ortak bilet durumunu paylaşır. Bir girişe VIP etiketi koymak tek başına yeni bir durum alanı yaratmaz. Ayrı salonlarda bağlantı sağlayan bilgisayarlar yalnızca iletici olabilir. Bulutun en son kopyası, ağ kaybında karar sahibine dönüşmez.

### 2.3 Tek biletin yolculuğu

Kayıt firması etkinlik için başında sıfır bulunan bir kod verir. Bulut içeri alır ve 84 numaralı listeyi yayımlar. Edge bu listeyi etkinleştirir. Ziyaretçi G3'te okutunca cihazdan gelen metin, G3'ün atanmış etkinliği ve kaynakları içinde çözülür. Çekirdek karar verir. Edge izin ve bekleyen geçişi kalıcı kaydettikten sonra yalnız G3'e cevap verir. Sensör ilgili dönüşü bildirince içeride durumu kesinleşir.

İnternet kesilir. Aynı bilet G1'de yeniden görünürse Edge mevcut durumu bilir. Ç1'de kimlikli çıkış gözlenirse G1'den tekrar giriş mümkün olur. Aynı sırada yerel kayıt masasından yeni bilet verilebilir. Bağlantı dönünce Edge eksik liste sürümlerini ve bulut eksik olayları alır. Kesinti sırasında merkezde yapılmış bir iptalin etkisi geçmişe dönük ayrı raporlanır.

### 2.4 Çalışma kipleri

| Kip | Kim açma kararı verir? | Bizim yazabildiğimiz |
|---|---|---|
| Laboratuvar | Sanal veya izole test düzeneği | Sentetik kayıtlar ve ölçüler |
| Gölge | Mevcut sistem | Ayrı veri alanında karşılaştırma kararı. Fiziksel çıkış kanalı kapalı |
| Sınırlı canlı | Önceden ayrılmış hak ve hatlarda Edge | Yetkili alanın gerçek kararları ve geçişleri |
| Normal canlı | Tanımlı alanın tümünde Edge | Tüm saha olayları |
| Geri dönüş | Eski işletmeci sistemi veya onaylanmış görevli süreci | Kesinti aralığı ve sonradan uzlaştırma |

Aynı bilet hem eski hem yeni sistemin yönettiği hatlarda kullanılabiliyorsa sınırlı canlı pilotta ortak yetki boşluğu oluşur. Pilot biletlerini veya alanı ayırırız. Ayrım mümkün olmuyorsa gölge kipinde kalırız.

## 03 Modül haritası

**Derin** işaretli alanların veri anlamı, hata davranışı ve test şartları burada belirlenir. **İlk akış** işaretli alanlarda çalışan bir iş akışını tamamlayacak kadar tasarım yapılır. **Yer ayrıldı** işaretli alanlarda hangi veriye ihtiyaç duyulacağı ve hangi kanıtla tasarıma başlanacağı belirtilir. On sekiz başlık on sekiz servis, proje veya satın alma anlamına gelmez.

| No | Sorumluluk | Derinlik | Bugünkü sınır ve sonraki tetikleyici |
|---|---|---|---|
| 1 | Cloud | İlk akış | Firma, etkinlik, bilet kaynağı, dağıtım, kayıt kabulü. Bağımsız ölçek ihtiyacında ayrıştırma |
| 2 | Edge | Derin | Tek yetkili karar, dayanıklılık, yeniden başlama, yerel API |
| 3 | Access Control Core | Derin | Bilet, kurallar, karar gerekçeleri, durum geçişleri |
| 4 | Device Adapters | Derin | Okuma, yanıt, gözlem, yetenek ve tekrar sözleşmesi. Üretici ayrıntısı kanıtla |
| 5 | Multi-tenant | Derin | Firma sınırı, kimlik kapsamı, yetki ve izolasyon testleri |
| 6 | Multi-edge | Derin sınır | Kaynak, karar alanı, dönem, sıra ve çatışma anlamı bugün belirlenir. Dağıtık çalışma algoritması gerçek saha gereksinimiyle seçilir |
| 7 | Offline Synchronization | Derin | Liste, fark, sürüm, kalıcı kuyruk, kabul ve uzlaştırma |
| 8 | High Availability | Yer ayrıldı | V1'de elle yedek devri ve geri dönüş zorunlu. Otomatik devralma, kesinti hedefi gerektirirse tasarlanır |
| 9 | QR Security | Derin | Harici kodun anlamı, yerel kimlik, imzalı profil, anahtar sorumluluğu |
| 10 | Registration | Derin işlem, arayüze yer ayrıldı | Çevrimdışı bilet oluşturma ve tekrar sözleşmesi şimdi. Kiosk ekran akışı ve yazıcı entegrasyonu gerçek cihazla |
| 11 | Simulation | İlk akış | Test projesinde senaryolar. Bağımsız ürünleşme için tekrarlayan müşteri ihtiyacı aranır |
| 12 | Monitoring | İlk akış | Hazırlık, alarm, süreler, liste yaşı, kuyruk. Geniş filo araçları sonraki ihtiyaç |
| 13 | Analytics | Yer ayrıldı | Deneme, karar, geçiş ve güven düzeyini tüketir. V1'in temel raporları korunur |
| 14 | Mobile | Yer ayrıldı | Yetkili görevli işlemleri ve durum bilgisi. Cihaz ve görev doğrulanınca çevrimdışı ihtiyaç incelenir |
| 15 | Firmware | Yer ayrıldı | Desteklenen cihaz yolu bulunamaz ve özel kartın maliyeti doğrulanırsa başlar |
| 16 | Remote Management | İlk akış | Kimlik, sürüm envanteri, onaylı güncelleme ve geri alma. Filo otomasyonu daha sonra |
| 17 | Integration API | Derin sınır | Kayıt ve iptal tekilleştirme, veri güncelliği, olay teslimi. Sağlayıcı eşlemesi örnek mesajla |
| 18 | Billing | Yer ayrıldı | Müşteri ve etkinlikle ilişki korunur. Fiyat modeli satışlarla doğrulanmadan sayaç veya faturalama şeması kurulmaz |

Yeni bir alanı derinleştirmeden önce hangi müşteri akışını açtığı, hangi kararı geri almanın pahalı olduğu ve ölçülebilir testinin ne olduğu kaydedilir. Bir adaptördeki farklılık ortak sözleşmenin anlamını değiştiriyorsa karar günlüğü güncellenir. Bir üreticiye özgü alan diğer cihazlara zorunlu hale getirilmez.

## 04 Saha araştırması

### 4.1 Bugünkü kanıt düzeyi

[Detaylı görsel inceleme](SAHA-DONANIM.md) iki potansiyel teknik ortağı kapsıyor. Aşağıdaki kaynaklar ürün seçimi öncesi görüşmeyi yönlendirir. İki firmanın da internet kesildiğinde durduğu, belirli bir İstanbul fuarını işlettiği veya dışarıdan karar kabul ettiği doğrulanmadı.

| Kaynak | Gözlem | Sorulacak teknik soru |
|---|---|---|
| [TGS Şanlıurfa fotoğrafı](https://turnikesistem.com/api/medya/file/WhatsApp%20Image%202026-10-10%20at%2016.51.30%20%2813%29.jpg) | Windows oturumu, “TURNİKE DENETİM” ekranı, gömme optik pencere | Uygulama her hat üzerinde mi, ortak bilgisayarda mı? Karar öncesi yerel servise başvurabiliyor mu? |
| [TGS fuar](https://turnikesistem.com/galeri/fuar) ve [kongre](https://turnikesistem.com/galeri/kongre) | Tripod gövde ve başka bir kurulumda harici USB kart okuyucu | Kullanılan QR modülünün etiketi ve bağlantısı nedir? Kart okuyucu fotoğrafı QR'ın bağlantısını göstermiyor. |
| [TGS kayıt](https://turnikesistem.com/hizmetler/kayit-yazilimi) ve [terminal çözümleri](https://turnikesistem.com/urunler/baski-ve-veri-terminali-cozumleri) | Kiosk, baskı ve kayıt ile geçiş arasında ortak veri kullanımı anlatılıyor | Ortak veri nerede tutuluyor? İnternet yokken oluşturulan bilet diğer salonda ne zaman geçiyor? |
| [Setkart / Turnike Kirala](https://www.turnikekirala.com/) | Bilgisayar destekli dokunmatik sistem, QR, barkod, proximity ve kart baskısı tarif ediliyor. [Gövde çizimi](https://www.turnikekirala.com/images/turnike-1.svg) ürün etiketi içermiyor | Kaç hat bir bilgisayara bağlı? Desteklenen dış karar veya yerel liste aktarımı var mı? |
| [TGS büyük etkinlik örneği](https://turnikesistem.com/rehber/teknofest-2026-turnike-kayit-ve-ag-altyapisi) | Firma Şanlıurfa'da altı giriş noktasında toplam 120 turnike bildirmiş | Kaç bağımsız ağ ve kontrol noktası vardı? Bu sayı bizim kapasite ölçümümüz değildir. |

TGS'nin yedi albümünde taranan 124 küçük görselden seçilen karelerle [Rakinda RD4500-20](https://www.rakinda.com/en/productdetail/83/118/145.html) ve [Newland FM3051 Grouper](https://www.newland-id.com/en/products/fixed-mount-scanners/fm3051-grouper) arasında görsel benzerlik var. [Tansa LTT 303 AS](https://tansa.com.tr/wp-content/uploads/2025/04/LTT_303_AS.pdf) benzer gövde sınıfı örneği. Hiçbiri teşhis edilmiş model değil. Setkart sitesindeki Zebra, Datacard ve Fargo isimleri yazıcılarla ilişkili. Önceki konuşmada geçen Perkotek, Buhur ve Hursoft isimleri de hedef kurulum kanıtı sayılmıyor.

### 4.2 İlk iki hafta

| Zaman | Ticari ve teknik çalışma | Elde edilmek istenen kanıt |
|---|---|---|
| Gün 1–3 | [TGS Bilişim](https://turnikesistem.com/iletisim) ve [Setkart](https://www.turnikekirala.com/) ile teknik görüşme planla. 3–5 organizatör, kayıt firması veya operasyon sorumlusuyla son etkinliklerini konuş | Gerçek kuyruk, maliyet, bütçe sahibi, teknik yetkili ve pilot isteği |
| Gün 4–7 | İzinli saha ziyareti, olmazsa üretici demosu. Gövde, okuyucu, panel ve uygulamayı ayrı ayrı tanımla | Model ve sürüm, kişisel verisiz örnek mesaj, ağ şeması, ayar sahibinin onayı |
| Gün 8–14 | İki sahte biletle kabul, ret, kesinti, tekrar ve geri dönüşü ayrılmış ortamda gözle. İlk masa testini planla | Hangi bileşenin karar beklediği, yanıt süresi sınırı, geçiş kanıtı ve desteklenen geri dönüş |

**İlk görüşme taslağı**

> Merhaba, mevcut QR biletlerle fuar girişlerinin internet kesintisinde de sürmesi üzerine çalışıyoruz. Son kurulumunuzdaki geçiş ve kapıda kayıt sürecini teknik ekibinizle 20 dakika konuşabilir miyiz? Uygunsa bir test biletiyle hangi uygulamanın karar verdiğini, yerel servis veya liste aktarımı seçeneklerini görmek isteriz. Gerçek ziyaretçi verisine ihtiyacımız yok.

Görüşme veya mesaj gönderimi yapılmış kabul edilmez. İletişim bilgileri ve firmaya özel sorular [ilk saha planında](MIMARI-v0.1.md) yer alır.

### 4.3 QR'ı sunucuya hangi cihaz gönderiyor?

1. İşletmeciyle çalışan akışı çiz. Okuma penceresi, QR çözme modülü, yerel uygulama, panel, ağ cihazı, kayıt servisi ve mekanizmayı ayır.
2. Kendi test biletini tanımla. İçinde harf, başta sıfır ve bilinen uzunluk olsun. Hangi bileşenin hangi değeri gördüğünü izinli tanılama ekranlarından kaydet.
3. Mevcut sunucuda desteklenen istek günlüklerini uygulama ve panel kayıtlarıyla işlem kimliği üzerinden eşleştir. Ortak IP veya benzer saat tek başına yeterli olmaz.
4. Test ortamında üreticinin desteklediği yöntemle bir kabul ve bir ret uygula. Yanıtın fiziksel izin öncesinde etkili olduğunu göster. Sonradan gönderilen rapor karar isteğiyle karıştırılmamalı.
5. İşletmeci onayıyla yalnız test hattında WAN erişimini kes. Yerel liste, tekrar deneme, zaman aşımı ve dönüşte kuyruk davranışını kaydet. Canlı ziyaretçi trafiği üzerinde kesinti deneyi yapılmaz.
6. Kanıt paketine cihaz etiketi, sürüm, anonim örnekler, zaman çizelgesi, veri kaybı ve geri dönüş sonucunu ekle. Üreticinin izin vermediği kablo veya yazılım değişikliğine dayalı çözümü satış kapsamına alma.

## 05 Fiziksel kurulum

### 5.1 Altı turnikenin birleştiği yer

| Bulunan yapı | Mini PC'nin fiziksel ve mantıksal yolu | Karar |
|---|---|---|
| Ağ anahtarı | Mini PC'nin Ethernet bağlantısı izinli saha ağına gider. Ağ anahtarı paket taşır. Her istemcide desteklenen servis hedefi veya ortak uygulama gerekir. | Sadece aynı anahtara takılmak istekleri Edge'e yönlendirmez. |
| Tek kontrol paneli, ağ üzerinden dış karar | Panel ve Edge yetkili LAN üzerinde birbirine erişir. Üretici yapılandırmasında yerel servis, kimlik, kapı eşlemesi ve süre sınırı tanımlanır. | Panel altı hattı ayrı tanımlıyor ve yanıtı bekliyorsa tek entegrasyon yeterli olabilir. |
| Ortak Windows bilgisayarı | Mevcut yazılımın desteklediği API, eklenti veya SDK ile Edge'e bağlanır. Üretici izin verirse Edge o bilgisayarda da çalışabilir. | Ek kutu ihtiyacını azaltır. Ortak bilgisayarın yeniden başlama, destek ve kaynak riski ölçülür. |
| Her turnikede gömülü bilgisayar | Her uygulama ayrı cihaz kimliğiyle aynı Edge'e başvurur. | Altı istemci için bir karar servisi yeterli olabilir. |
| Panel yalnız seri veya USB bağlantılı | Üreticinin belgeli arayüzü ve desteklenen sürücüsü bulunan yerel bilgisayar kullanılır. Fiziksel dönüştürücü protokolün yerini tutmaz. | Kanal kimliği ve çift yönlü komut desteği kanıtlanır. |
| Panel kendi listesinden karar veriyor | Desteklenen toplu liste, değişiklik ve log alışverişi bağlanır. | Karar panelde kalır. Güncelleme gecikmesi ve kapılar arası tutarlılık ayrıca satılır. |
| Sadece rapor veya kapalı sistem | Rapor aktarımıyla geçmiş geçişler alınabilir. Üreticiden karar arayüzü istenir. | Gecikme vaadi verilmez. Alternatif ekipman veya farklı pilot değerlendirilir. |

**Örnek eşleme.** İlk dört panel kanalı G1–G4'e, sonraki ikisi Ç1–Ç2'ye atanır. Cihazın gönderebildiği kanal bilgisi yetkili envanterle eşleşmelidir. G3 için üretilen yanıt diğer beş hatta uygulanamaz. İki kanalda eş zamanlı farklı sonuçla bu özellik test edilir.

### 5.2 Turnikede Ethernet yoksa

Ethernet ihtiyacı, geçiş isteğini taşıyan bileşendedir. Mekanik gövde ağsız kalabilir. Mevcut kontrol paneli veya ortak bilgisayarın desteklediği bağlantı yeterliyse 20 gövdeyi tek tek PC'ye bağlamayız. Böyle bir ortak nokta yoksa bağımsız okuyucu, komut ve sensör kanallarını tanımlamak gerekir.

| Seçenek | Ne zaman mantıklı? | Sınır |
|---|---|---|
| Mevcut okuyucu ve kontrol yazılımı | Tam QR, kapı ve karar yanıtı desteklenirse | Uyum ve lisans onayı |
| Çok kanallı üretici kontrolörü | Birden fazla hattı kimlikleriyle yönetebiliyorsa | Her kanalın gecikmesi ve ortak arıza alanı |
| Hat grubuna yerel bağlantı kutusu | Uzak veya ağsız 2–4 yakın hat için yeterli port ve yalıtım varsa | Bağımsız kanallar ve yerleşim keşfi. Tek kutu bu grubun tamamını etkileyebilir |
| Hat başına ESP32 veya benzeri kart | Mevcut panel entegrasyonu mümkün olmadığında özel donanım ekonomikse | Saha bakımı, güç, muhafaza ve yazılım güncellemeleri |
| Kendi QR okuyucusu | Mevcut okuyucu kapalı veya veriyi bozuyorsa | Montaj, çift okuma, taşıma ve tekrar kurulum maliyeti |

Bir Raspberry Pi'nin işlem kapasitesi ile 20 fiziksel giriş ve çıkış kanalını güvenilir biçimde taşıma kapasitesi ayrı konulardır. Uzun USB kabloları ve tek bir bütünleşik klavye akışıyla 20 hattın kimliğini koruyacağımızı varsaymayız. Uygun dağıtık bağlantı birimleriyle tek karar servisi hâlâ kullanılabilir.

### 5.3 QR'ı kim çözer?

- Hazır iki boyutlu okuyucu çoğunlukla optik çözmeyi kendi üzerinde yapar. USB HID klavye görünümü, sanal seri port veya üretici arabirimi üzerinden veri sunabilir. HID için odak, klavye dili, ayraç ve bağımsız cihaz kimliği sınanır.
- UART, RS-232 ve RS-485 aynı elektriksel arayüz değildir. RS-485 üzerinde taşınan uygulama protokolü üreticiden öğrenilir. OSDP desteği varsa sağladığı veri ve yetenekler ayrıca doğrulanır.
- Wiegand çıkışında kısaltılmış sayısal değer gelebilir. Harfler, baştaki sıfırlar, uzun bilet veya imzalı içerik kayboluyorsa doğrulanmış tekil eşleme olmadan bu yol kullanılmaz.
- Kamera ve OpenCV veya pyzbar ile çözüm bir laboratuvar alternatifi. Işık, parlaklık, odak, açı ve yük testleri geçmeden hız varsayımı yapılmaz.
- Mevcut okuyucu gövdeye gömülü olsa da ayrı bir modül olabilir. Fotoğraf kablo erişimi veya değiştirme izni sağlamaz. İkinci okuyucu kararı ancak mevcut yol doğrulandıktan sonra verilir.

Röle yalnız üreticinin desteklediği izole geçiş arayüzü gerektiğinde gündeme gelir. Kuru kontak, tetik süresi, yön ve dönüş sinyali modele göre belgelenir. Evrensel yarım saniye değeri varsayılmaz. Elektriksel uyumluluğu ve kurulumu yetkili teknisyen doğrular. Masa düzeneğinde LED veya güvenli test göstergesi kullanılır. Gerçek turnike izni, mekanizmanın kendiliğinden döndüğünü kanıtlamaz.

### 5.4 Saha ağı ve ekipman

Birincil aday izinli kablolu ağ. Mevcut ağ uygunsa onu kullanırız. Gerekirse mekân onayıyla ayrı anahtar, kablo, uygun erişim noktası veya salonlar arası kablosuz köprü kurulur. Aynı alt ağ şartı yoktur. İzinli yönlendirme, cihazlar arası erişim, yerel ad çözümü ve kimlik doğrulama internet kesikken de çalışmalıdır.

- **Yerel hizmetler** için adres rezervasyonu, servis adı, sertifika eşleşmesi, yerel saat kaynağı, çevrimdışı operatör girişi ve DNS bağımlılıklarını kontrol et. Misafir Wi-Fi'sindeki cihaz izolasyonunu saha ağı sanma.
- **Merkez bağlantısı** için mekân interneti veya SIM kartlı 4G yönlendirici kullanılır. Edge merkez bağlantısını dışarı doğru başlatır. Özel GSM sunucusu, her kapıya SIM veya kamuya açık Edge portu gerekmez.
- **Güç** için ana bilgisayar, ağ anahtarı, gerekli ağ cihazları ve kayıt masasının birlikte çalışmasını prova et. UPS süresini gerçek yükte ölç. Yedek kablo, güç kaynağı, anahtar ve geri yükleme ortamını envantere koy.
- **Salon kabulü** için internet kapalıyken A'da bilet üret, B'de okut, A'da tekrar dene. Sonra yalnız salon bağlantısını kaybet. Etkilenen kapıları ve yönlendirilecek görevli masasını önceden belirle. Ağ kurulamıyorsa tek erişilebilir alanla başla.

### 5.5 Cihaz seçeneklerinin kaydı

| Aday | Rol | Değerlendirme |
|---|---|---|
| Mevcut saha PC'si | Edge ve üretici uygulaması | En düşük ek donanım adayı. Kurulum izni, yeniden başlatma ve destek riski var |
| İkinci el ofis PC'si veya N100 sınıfı mini PC | Ayrı Edge | İlk ölçüm için 4–8 GB RAM ve SSD aday. Hedef yükte ve elektrik kesintisinde sınanır |
| Raspberry Pi 5 veya benzeri Linux kart | Küçük yerel sunucu | ARM paket ve üretici sürücü desteği, depolama dayanıklılığı ve toplam set maliyeti kontrol edilir |
| Pi Zero veya Orange Pi | Sınırlı adaptör veya deney | Port, güç, işletim sistemi ve sürücü desteği görülmeden üretim kararı yok |
| Arduino Uno sınıfı | Basit giriş ve çıkış prototipi | Tüm liste, ağ güvenliği ve dayanıklı günlük için seçilmedi |
| ESP32-S3 N16R8 | Gelecekte hat adaptörü veya bağımsız kontrolcü adayı | Kart varyantında 16 MB flash ve 8 MB PSRAM teyit edilir. Tam karar sahibi olması ayrı mimari karar gerektirir |

### 5.6 Daha önce değerlendirilen dağıtık kurulum

İlk fikir her hatta yerel listesi olan bir Raspberry Pi koymak, kayıtları internet geri gelince göndermek ve yeni etkinliği merkezi olarak hazırlamaktı. Maliyet tartışması bizi tek saha bilgisayarına, ardından da alternatif bir ürün olarak hat başına ESP32'ye götürdü. Birden çok hattı aynı karar sahibine bağlamak ve mevcut okuyucuları korumak bugün ilk tercihimiz.

Dağıtık seçenekte kayıt firmaları buluta bilet verir, 4G yönlendirici üzerinden her kart tam listeyi HTTPS ile alır, küçük değişiklikleri MQTT gibi bir kanaldan izler. Kart kodu çözen okuyucudan veri alır, gerekliyse imza ve izin listesini denetler, desteklenen geçiş arayüzüne yanıt verir, yön ve sensör bilgisini saklar. Yerel ışık, ses veya ekran geri bildirimi donanıma bağlıdır. Bağlantı geri gelince kalıcı kayıtlar merkeze aktarılır. Uzaktan güncelleme için imzalı paket, kontrollü dağıtım ve başarısız güncellemeden dönüş gerekir.

Bu yaklaşım bir kart arızasını ilgili hatla sınırlayabilir. Buna karşılık aynı biletin eş zamanlı kullanımı, iptal yayılımı, ortak erişim noktası arızası ve kart başına anahtar yönetimi ayrı riskler getirir. İlk özel kart deneyi gerekirse kart yalnız okuma ve komut taşıyarak başlar. Tam bağımsız karar yetkisi için bölüm 11'deki tutarlılık tercihi yeniden yapılır. Kart pinleri, sürücü protokolü ve ürün yazılımı paket biçimi bu aşamada açık bırakılır.

## 06 Teknoloji kararları

| Katman | Tercih | Gerekçe ve sınır |
|---|---|---|
| Çekirdek | C# ve .NET 10 LTS | Aynı kural setini test, Edge ve gerektiğinde bulut önizlemesinde çalıştırma. [Destek takvimi](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core) 14 Kasım 2028'e kadar. Yama ve yükseltme planı tutulur |
| Bulut | ASP.NET Core modüler monolit, PostgreSQL, EF Core ve Npgsql | Tek dağıtım ve işlem yönetimi. Modül sınırları iş sorumluluklarıyla ayrılır |
| Edge | ASP.NET Core Minimal API ve [arka plan servisleri](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/host/hosted-services?view=aspnetcore-10.0) | Okuyucu ve kiosk isteklerini karşılar. Liste çekme, gönderim ve sağlık izleme aynı hizmette yürür |
| Yerel veri | RAM dizini ve Microsoft.Data.Sqlite | Bilet araması bellekte, kalıcı yazma kısa ve sıralı. Edge'de EF Core planlanmıyor |
| Web | React, TypeScript. Aday araçlar Vite, TanStack Query, Tailwind, shadcn/ui ve ECharts | Ortak ekranlar için yerel ve bulut veri kaynakları. Çevrimdışı gerekli dosyalar yerel pakette olur |
| Haberleşme | HTTPS ve SignalR | Kalıcı aktarım HTTPS, canlı bildirim SignalR. İlk sürümde ayrı MQTT broker işletilmeyecek |
| Kalite | OpenAPI, xUnit, yapılandırılmış günlükler için Serilog, yük deneyi için NBomber aday | Üretici sözleşmesi, senaryo testi ve ölçüm. Araç isimleri ürün vaadi oluşturmaz |

### 6.1 Proje sınırları ve bağımlılıklar

**Core** karar için gereken girdileri alır, gerekçeyi ve önerilen durum değişimini üretir. Ağ bağlantısı açmaz, saat okumaz, veri tabanı kullanmaz. Zaman ve politika girdi olarak verilir. **Edge** yetkiyi, işlem sırasını, süre sınırını ve kalıcılığı uygular. **Cloud** dağıtımı, müşteri yönetimini ve raporlamayı yürütür. **Tests** içinde simülatör ve sözleşme testleri yaşar. **Dashboard** web istemcisidir. Simülatör gerekirse ileride ayrılır.

İlk aşamada her özelliği Domain, Application, Infrastructure ve Contracts projelerine bölmek gerekmiyor. Ortak anlam taşıyan sözleşmelerin bir sahibi ve sürümü olur. Bulutun Edge veri tabanına, panelin de doğrudan PostgreSQL veya SQLite'a erişimi yoktur.

### 6.2 Go ve C++ seçenekleri neden konuşuldu?

Go, sade dağıtım ve eş zamanlı sanal kapılar için uygun bir seçenekti. C# tercihinde karar motorunu tek dilde paylaşabilmek, mevcut Windows yazılımlarına uyum ihtimali ve aynı servisleri Linux üzerinde çalıştırabilmek ağır bastı. İki dil arasında ölçülmüş bir hız sıralaması yapmıyoruz. Bir goroutine ile bir C++ çekirdeğini birlikte kullanmak teknik olarak mümkün. Ayrı süreçler arıza yalıtımını, dil bağlayıcıları ise bellek ve hata yönetimini değiştirir.

İleride ESP32 yalnızca okuma ve komut taşırsa C# karar motoru değişmez. Kartın tamamen bağımsız çalışması istenirse ESP-IDF ve C++ ile kural alt kümesini taşıma maliyeti doğar. Aynı giriş ve beklenen sonuç örnekleri iki motoru karşılaştırır. Gerekirse taşınabilir C++ kütüphanesi ve C uyumlu arayüz üzerinden P/Invoke değerlendirilir. TinyGo veya .NET nanoFramework seçeneği masaüstü uygulamasını aynen taşıma garantisi vermez. Bugün ikinci çekirdek yazılmayacak.

### 6.3 Paketleme

Mac geliştirme ve simülasyon ortamıdır. Docker Compose geliştirme ve bulut için isteğe bağlıdır. Saha uygulaması Ubuntu'da systemd, Windows'ta Windows hizmeti olarak çalışır. İşletim sistemi ve işlemciye uygun, çalışma zamanını içeren imzalı kurulum paketi tercih edilir. Üretici sürücüleri ayrı bağımlılık olarak kaydedilir. Tek kurulum deneyimi bütün bileşenlerin aynı ikili dosyada olmasını gerektirmez. Windows'a özgü SDK gerektiğinde yalnız adaptörün o platformda çalışması değerlendirilir.

## 07 Bilet ve kimlik

### 7.1 Kalıcı kavramlar

| Kavram | Kimlik ve ilişki | Değişmez kural |
|---|---|---|
| Firma · Tenant | Platform müşterisi. Birden çok etkinliğe sahip olabilir | Her müşteri kaydı bir firma sınırı taşır. Aynı fuara hizmet veren tedarikçilerin erişimi ayrıca yetkilendirilir |
| Etkinlik · Exhibition | Bir firma, bir veya daha fazla yerel gün, saat dilimi ve politika sürümü | Adı veya tarihinin değişmesi kimliğini değiştirmez. Yeni yılın fuarı yeni etkinliktir |
| Ziyaretçi · Visitor | Gerekirse firma kapsamında tutulan kişi veya harici başvuru referansı | Bilet sahibi bilinmeyebilir. Telefon, isim veya e-posta birincil anahtar olmaz |
| Bilet · Ticket | Tek etkinlik, sıfır veya bir atanmış ziyaretçi, bir kaynak ve geçiş hakkı | Aynı ziyaretçinin birden çok bileti olabilir. Geçiş hakkı bilet düzeyinde izlenir |
| Sunulan kimlik · Credential | Belirli bilete bağlanan QR değeri, kart eşlemesi veya imzalı kimlik | Biletin zaman içinde birden çok kodu olabilir. Her aktif kod belirlenmiş kapsamda tek bilete çözülür |
| Kayıt kaynağı · Source | Firma tarafından etkinliğe yetkilendirilen sağlayıcı, dosya akışı veya yerel masa | Aynı sağlayıcının dosya ve API akışları aynı kayıtları taşıyorsa ortak kaynak kimliği kullanır |
| Kapı grubu · GateGroup | Etkinliğe atanmış izin kümesi | Hangi biletin hangi kapıları kullanabildiğini belirler |
| Karar alanı · AuthorityScope | Ortak içeride durumunu paylaşan kapılar ve atanmış aktif sahip | Durum anahtarı firma, etkinlik, alan ve bilet birleşimidir. V1'de etkinlik başına tek alan |
| Hat · Lane | Fiziksel geçiş yolu ve yapılandırılmış yön | Aynı gövdede iki yön olabilir. Kapı adı, cihaz adresi ve yön ayrı değerlerdir |
| Cihaz ve kanal | Tip, model, sürüm, güven kimliği, kanal eşlemesi | Tek panel birden fazla hat sunabilir. Cihaz değişimi eski raporların hat kimliğini değiştirmez |
| Edge ve yetki dönemi | Fiziksel cihaz kimliği ve belirli alanda karar vermeye yetkili çalışma dönemi | Cihazın yeniden kurulması veya yedek devri eski olayların kaynağını değiştirmez |

Bu kavramlar, ilk sürümde ayrı tablolara bire bir eşlenmek zorunda değildir. Mekân, bölge, bilet tipi, rol, entegrasyon ve denetim kavramlarını gerektiğinde yapılandırma veya mevcut kayıtlarda temsil edebiliriz. Bilet, kod ve olay kimlikleri arasındaki ayrım ilk günden korunur.

### 7.2 Kimlik ve çakışma sözleşmesi

- **İç kimlikler** çevrimdışı üretilebilir, değişmez ve yeniden kullanılmaz. İlk aday rastgele UUID'dir. Sıralama için UUID veya cihaz saati kullanılmaz. QR'da taşınan gizli değer ile raporlama kimliği ayrıdır.
- **Harici bilet anahtarı** firma, etkinlik, kaynak ve kaynağın değişmez kayıt numarasıyla bulunur. Bir dosya satır numarası, yükleme tarihi veya ziyaretçi adı kalıcı anahtar olamaz. Sağlayıcı sabit kayıt numarası vermiyorsa ilk eşleme ve kod yenileme süreci belgelenir.
- **Okuma kapsamı** yetkili cihazın etkinlik ve kaynak atamasından gelir. QR'ın içindeki firma beyanı yetki vermez. İki sağlayıcı aynı metni veriyorsa okuyucu hangi kaynağın kullanılacağını güvenilir biçimde belirtmeli veya kodlar ayrı ad alanları taşımalıdır. Aksi halde içe aktarma çakışmayı gösterir, ilk eşleşen bilet seçilmez.
- **Metin bütünlüğü** varsayılan olarak korunur. Baştaki sıfırlar, harf büyüklüğü, boşluk, kodlama ve URL biçimi anlamlı olabilir. Sadece cihazın belgeli çerçeveleme karakterleri ayrılır. Kuralsız kırpma, sayıya çevirme, otomatik bağlantı açma veya benzer karakterleri birleştirme yapılmaz.
- **Gizli değer** yerel eşleme için gerekmedikçe açık saklanmaz. Uygun kaynaklarda etkinlik kapsamlı anahtarlı özet dizini kullanılabilir. Kısa ve tahmin edilebilir harici kodlarda düz özet yeterli koruma sağlamaz. Anahtar değişiminde eski ve yeni dizin için geçiş planı gerekir.
- **Aynı kişinin iki bileti** kendiliğinden birleşmez. Ad, telefon veya e-posta benzerliğiyle otomatik kişi birleştirilmez. Kişi bazlı tek giriş ayrı ürün gereksinimidir.

### 7.3 Asgari veri sözlüğü

| Kayıt | Gerekli bilgiler | İsteğe bağlı veya koşullu bilgiler |
|---|---|---|
| Etkinlik | Firma, etkinlik, durum, saat dilimi, yerel geçerli günler, politika sürümü, karar alanı | Tedarikçi referansı, operasyon takvimi, günlük devir kuralı |
| Bilet | Firma, etkinlik, bilet kimliği, kaynak, durum, kaynak revizyonu, izin günleri ve kapı grupları | Ziyaretçi referansı, dış kayıt kimliği, iptal zamanı ve gerekçesi |
| Kod bağı | Bilet, kimlik tipi, eşleme değeri veya korumalı karşılığı, durum, sürüm | Geçerlilik aralığı, imzalayan, anahtar numarası, değiştirdiği kod |
| Hat eşlemesi | Etkinlik, alan, hat, cihaz ve kanal, yön kaynağı, yapılandırma sürümü | Sensör, ekran, yazıcı veya kontrolör özellikleri |
| Anlık durum | Bilet ve alan, son güvenilir durum, kanıt düzeyi, son olay kimliği, durum revizyonu | Açık izin, bitiş zamanı, çözülmemiş belirsizlik ve düzeltme nedeni |
| Dağıtım kaydı | Etkinlik, hedef Edge, liste ve politika sürümü, paket özeti, etkinleşme sonucu | Hata, önceki çalışan sürüm, son doğrulama zamanı |

### 7.4 Bilet yaşam döngüsü

1. **Hazırlık.** Dosya veya API kaydı önce doğrulanır. Kaynak, etkinlik, izin ve tekillik hataları çözülmeden canlı listeye girmez.
2. **Etkinleştirme.** Geçerli bir biletin fiziksel durumu ayrı tutulur. İçeride olmak bileti tüketmez. Varsayılan model geçerli günlerde sınırsız çıkış ve yeniden giriştir.
3. **Yenileme.** Kayıp kart veya yeniden baskıda aynı bilet korunur. Yeni kod veriliyorsa eski bağ iptal edilir. İçeride olan kişinin kodu değişince yeniden giriş hakkı doğmaz.
4. **İptal.** Kaynak sürümü ve yürürlük zamanı korunur. İçerideki bilet iptal edilince kişi otomatik dışarı yazılmaz. Sonraki giriş reddedilir. Çıkış düzeni değişmez.
5. **Geri alma.** İptalin kaldırılması yalnız yetkili ve daha yeni açık bir kararla yapılır. Eski dosya yüklemek bileti canlandırmaz.
6. **Gün sonu.** Takvim günü ile içeride durumu ayrı yönetilir. Salon boşaltıldığı doğrulanmadıkça gece yarısında içeridekiler sessizce sıfırlanmaz. Toplu devir yapılırsa yetkili, kapsam ve gerekçe kaydedilir.
7. **Kapanış.** Yeni girişler durdurulur. Açık izinler, geç olaylar ve gönderim kuyruğu uzlaştırılır. Raporun kapsadığı dönem ve eksikler sabitlenir. Saklama ve silme işlemleri ayrıca tamamlanır.

**Sınama örneği.** Aynı etkinlikte 00042 ve 42 iki farklı bilete aittir. Bir okuyucu her ikisini 42 olarak gönderiyorsa bu cihaz o veri kümesine uygun değildir. Farklı etkinliklerde aynı metnin kullanılması ise ayrı yetki kapsamlarıyla desteklenebilir.

## 08 Geçiş olayları

### 8.1 Hangi olgu kaydediliyor?

| Olgu | Anlamı | İlişki |
|---|---|---|
| Okutma denemesi · Attempt | Cihazın bir kod sunduğu işlem | Bilet bulunmasa bile kayıt oluşabilir. Aynı iletinin tekrarı tek mantıksal denemeye bağlanır |
| Karar · Decision | Belirli liste, politika ve durumla üretilen sonuç | Bir denemenin en fazla bir nihai kararı vardır. Tamamlanmamış deneme ayrı incelenir |
| İzin ve teslim | Verilen iznin kanala gönderilmesi, uygulanma bilgisi, süresi veya iptali | İzin yalnız belirli hat ve yön için geçerlidir. Teslim teyidi dönüş kanıtı sayılmaz |
| Fiziksel geçiş · Passage | Sensör veya belgeli üretici verisinden gelen geçiş gözlemi | Bir izinle eşleşebilir, ilişkisiz kalabilir veya yalnız anonim yön bilgisi taşıyabilir |
| Durum çıkarımı | Sensörsüz profilde izinden üretilen tahmin | Fiziksel geçiş sayısına eklenmez. Daha iyi kanıt geldiğinde ikinci sayım yaratmaz |
| Düzeltme · Correction | Görevlinin veya doğrulanmış uzlaştırmanın eklediği değişiklik | Hedef olay, önceki ve yeni yorum, sebep ve yetki korunur |

Deneme ile karar aynı fiziksel satırda tutulabilir. İlişkili fiziksel hareketi ve düzeltmeyi ayrı tutarız. Operasyonel durum tablosu güncellenebilir. Geçmiş olayın anlamı sonradan üzerine yazılarak değiştirilmez. Kişisel verilerin saklama süresi bu denetim ihtiyacıyla sınırsız uzatılamaz.

### 8.2 Ortak olay alanları

| Alan grubu | Anlam ve zorunluluk |
|---|---|
| Olay kimliği | Her bağımsız olay için yerelde üretilen değişmez kimlik. Ağ tekrarı, yedekten gönderim ve yeniden paketlemede korunur |
| Tür ve şema | Deneme, karar, teslim, geçiş, yerel kayıt, iptal, düzeltme veya devralma. Şema ana ve alt sürümü taşır |
| Kapsam | Firma, etkinlik, karar alanı ve çalışma kipi. Test ve gölge verisi canlı sayımlara karışmaz |
| Kaynak | Olayı üreten Edge, kaynak akış kimliği, yetki dönemi ve akış içinde kalıcı artan sıra. Aktarımı yapan yedek cihaz ayrıca bilinir |
| İlişki | Üst olay veya deneme kimliği, varsa cihaz istek kimliği, izin kimliği ve takip kimliği. Bir takip kimliği birden çok olayı kapsayabilir |
| Cihaz | Varsa cihaz, kanal, mantıksal hat, yön, yönün kaynağı ve adaptör sürümü. Yönetim olaylarında kapı zorunlu değildir |
| Bilet | Çözümlenebildiyse iç bilet kimliği. Bilinmeyen koda sahte ziyaretçi kimliği üretilmez |
| Zaman | Edge gözlem zamanı UTC, varsa cihaz zamanı ve güven düzeyi, süre ölçüsü, bulutta kalıcı kabul zamanı |
| Karar bağlamı | Liste ve politika sürümleri, yerel değişiklik revizyonu, önceki durum revizyonu, sonuç, gerekçe, uyarılar ve geçerlilik sınırı |
| Gözlem | Kanıt türü, cihaz olay kimliği, ilişkilendirme güveni, yön ve olası uyuşmazlık |
| İnsan işlemi | Yetkili aktör referansı, eylem, hedef, gerekçe ve önceki duruma referans. Serbest metinde kişisel veri sınırlandırılır |

**Kimliklerin işlevi farklıdır.** Cihaz istek numarası taşıma tekrarını bulur. Deneme kimliği bir okutmayı izler. İzin kimliği tek uygulama hakkını bağlar. Olay kimliği bulutta tekrar işlemeyi önler. Kaynak sırası aradaki boşlukları gösterir. Hiçbiri tek başına fiziksel dönüş garantisi vermez.

### 8.3 Örnek olay defteri

Aşağıdaki numaralar okunabilirlik için kısaltılmıştır. Senaryo sensörlü, engelleme etkin ve başlangıç durumu dışarıda olan bir bileti kullanır.

| Sıra | Olgu | Bağ | Sonuç |
|---|---|---|---|
| 501 | G3'te deneme ve olumlu karar | D81, izin P17 | Bekleyen giriş, fiziksel giriş sayısı 0 |
| 502 | Panel komutu kabul etti | P17 | Bekleyen giriş sürer |
| — | Aynı cihaz isteği ağ nedeniyle tekrar geldi | D81 | Aynı sonuç geçmişi bulunur. Yeni izin veya yeni giriş oluşmaz |
| 503 | G3 dönüşü | P17, gözlem S9 | İçeride, doğrulanmış giriş 1 |
| — | S9 tekrar bildirildi | S9 | İkinci dönüş sayılmaz |
| 504 | G1'de yeni okutma | D82 | İçeride olduğu için yeni giriş reddedilir |
| 505 | Ç1'de kimlikli çıkış bildirimi | D83 | Çıkış engellenmez, dönüş beklenir |
| 506 | Ç1 çıkış sensörü | D83, gözlem S10 | Dışarıda, doğrulanmış çıkış 1 |
| 507 | G2'de yeni okutma | D84, izin P18 | Yeni giriş hakkı beklemede |
| 508 | G2 dönüşü | P18, gözlem S11 | İçeride, doğrulanmış toplam giriş 2, tekil bilet 1 |

Dönüş tekrarı ve yanıt tekrarları teknik ölçümlerde sayılır. Bunların iş olayı sırasını artırması gerekmez. Tablodaki iki giriş, iki farklı ziyaretçi anlamına gelmez.

### 8.4 Zaman ve geçmişin yeniden kurulması

- Yerel etkinlik günleri mekânın saat dilimiyle hesaplanır. İstanbul için Europe/Istanbul kullanılır. Başlangıç anı dahil, bitiş anı hariç kuralı kaynak eşlemesinde açıkça yazılır. Gece yarısını aşan oturumlar ayrı aralık olarak saklanabilir.
- Kalıcı sıra kaynak içinde artar. Yeni akış veya yetki dönemindeki aynı sıra ayrı bir kayıttır. Birbirinden kopmuş iki cihazın duvar saatlerine göre tam bir ortak sıra uydurulmaz.
- İşlem süreleri monoton sayaçla ölçülür. Süreç yeniden başlayınca eski monoton değerle karar alınmaz. Süresi belirsiz izinler yeniden değerlendirilir.
- Başlangıçta güvenilir son saat, işletim sistemi saati, mevcut yerel saat kaynağı ve etkinlik aralığı karşılaştırılır. Saat geri sıçrarsa alarm üretilir. Güvenli biçimde doğrulanamayan zaman kısıtlı girişler görevliye gider.
- Geç gelen kaydın gerçekleşme, öğrenilme ve buluta kabul zamanları ayrıdır. Sonradan girilen düzeltme eski raporun hangi tarihte ve neden değiştiğini açıklayabilmelidir.

## 09 Karar ve durum

### 9.1 Karar sırası

1. Adaptör cihazın kimliğini, çalışma kipini, kanal ve yön eşlemesini, mesaj boyunu ve yanıtın son kullanma anını doğrular. Bilinmeyen yön varsayılan giriş veya çıkışa çevrilmez.
2. Çıkış gözlemi giriş denetiminden ayrılır. Tanımsız bilet, hatalı saat veya çalışmayan Edge fiziksel çıkışı durdurmaz.
3. Önceden işlenmiş istek varsa kayıtlı sonuç ve teslim durumu bulunur. Süresi geçmiş veya uygulanmış izni yeniden çalıştıracak yanıt üretilmez.
4. Girişte Edge'in etkinlik için yetkili ve hazır olduğu kontrol edilir. Bilet etkin dizinde çözülür. Çözülemeyen, iptal edilmiş veya süresi geçmiş haklar ayrıştırılır.
5. Aynı bilet ve karar alanındaki iptal, geçiş, düzeltme ve yeni denemeler sıralanır. Karar verilirken değişmiş liste veya durum revizyonu yeniden kontrol edilir.
6. Çekirdek geçerli günleri, kapı gruplarını, aktif izni ve tekrar giriş politikasını değerlendirir. Sonuç, birincil gerekçe, ek uyarılar ve önerilen durum değişimi üretir.
7. Edge süre bütçesini kontrol eder. Karar, varsa rezervasyon, durum revizyonu, tekrar tanıma bilgisi ve giden kayıt aynı kısa yerel işlemle saklanır. Kalıcı işlem başarısızsa yeni giriş izni verilmez.
8. Başarılı işlemden sonra bellek görünümü güncellenir. Yanıt ancak doğru hatta ve geçerli süre içinde iletilir. Kalıcı yazma sırasında süre dolmuşsa açma gönderilmez. Teslim edilemediği ayrı kayda bağlanır.
9. Dönüş veya iptal sinyali yeni bir yerel işlemle işlenir. Canlı ekran ve arka plan gönderimi kalıcı kayıttan beslenir. İşlem ile bellek arasında hata olursa eski görünümle karar vermeden durumu yeniden kur.

### 9.2 Durum makinesi

| Önce | Olay | Sonra | Operasyon sonucu |
|---|---|---|---|
| Dışarıda | Sensörlü giriş izni kalıcılaştı | Giriş bekliyor | Tek izin ayrıldı |
| Giriş bekliyor | Eşleşen giriş gerçekleşti | İçeride, doğrulanmış | Bekleyen izin kapanır |
| Giriş bekliyor | Uygulanmadığı ve geçiş olmadığı güvenilir biçimde doğrulandı | Önceki durum | Yeniden denemek mümkün |
| Giriş bekliyor | Cevap kayıp, cihaz sonucu bilinmiyor | Belirsiz | Otomatik ikinci izin yok, görevli veya cihaz kanıtı gerekir |
| Dışarıda | Sensörsüz profilde olumlu izin teslim sürecine girdi | İçeride, tahmin | Teslim hatası öğrenilirse tahmin düzeltilir |
| İçeride | Kimlikli çıkış okundu, sensör destekleniyor | Çıkış bekliyor | Çıkışa engel yok |
| Çıkış bekliyor | Eşleşen çıkış gözlendi | Dışarıda, doğrulanmış | Yeniden giriş mümkün |
| İçeride | Sensörsüz ama kimlikli çıkış kaydı | Dışarıda, tahmin | Sonraki girişte kanıt düzeyi görünür |
| Herhangi | Kimliksiz çıkış | Bilet durumu değişmez | Varsa anonim akış sayılır |
| Dışarıda | Aynı bilet için çıkış | Dışarıda, tutarsızlık işareti | Negatif kişi sayısı üretilmez |
| Belirsiz | Geç sinyal veya görevli incelemesi | Kanıta dayalı yeni durum | Önceki kayıt saklanır. Yeni hareket varsa çelişki kontrol edilir |

Sensörün hiç bulunmamasıyla normalde çalışan sensörden veri gelmemesi farklıdır. Birinci durumda önceden seçilmiş tahmin profili çalışabilir. İkinci durumda sessizce tahmine düşmek ölçüm bozulmasını gizler. Eşleşmeyen dönüşler en yakın okutmaya zorla bağlanmaz.

### 9.3 Anti-passback ve sınırsız yeniden giriş

| Mod | İçeride görünen bilet yeniden sunulursa | Uygun kullanım |
|---|---|---|
| Kapalı | Diğer geçerlilik kuralları sağlanıyorsa kabul. Aynı mesaj tekrarı yine tekilleştirilir | Kimlikli çıkış bulunmayan saha |
| Uyarı | Durum uyarısı üret, geçerli yeni isteği kabul et. Bilet durumu üzerinden kişi sayısını ikiye katlama | İlk pilot ve veri kalitesi araştırması |
| Engelleme | Güvenilir içeride durumunda ikinci girişi reddet. Belirsiz durumda görevli incelemesi iste | Ortak karar sahibi, güvenilir çıkış, doğrulanmış izin süresi ve cihaz desteği |

Giriş ve çıkış kimliği güvenilirse aynı kişi dışarı çıktıktan sonra istediği kadar geri gelebilir. Ekran görüntüsüyle içerideki bir hakkın tekrar kullanılması kısmen önlenebilir. Başkasına devredilen kodun ilk kullanıcısının kim olduğunu veya çıkıştan sonra kimin kullandığını bu kural kanıtlamaz. Yaka kartıyla karşılaştırma ancak gerekli yetki ve veri politikası varsa desteklenir.

**İki kapıda aynı anda okutma.** G1 ve G2 ayrı istekler üretir. İlk kalıcı rezervasyon durum revizyonunu değiştirir. İkinci işlem güncel revizyonu görür. Aktif izin varken yeni bağımsız açma verilmez. Saniyenin aynı kesrinde okutma şartı yoktur. Bağımsız karar veren cihazlar arasındaki her iletişim gecikmesi veya ağ bölünmesi çakışma yaratabilir.

**Sıkışan turnike.** Bekleme penceresi saniyeler mertebesinde hedeflenir ve gerçek cihazın izin süresine göre ölçülür. Yan hat başvurusu ilk iznin iptalini talep edebilir. İlk kapının artık açamayacağı ve kişinin geçmediği doğrulanırsa ikinci hatta yeni izin verilir. Sürenin dolması tek başına kişinin geçmediğini göstermez. Görevli istisnası kimlik ve gerekçeyle izlenir.

### 9.4 Asgari gerekçe sözlüğü

| İç gerekçe | Sonuç | Görevlinin göreceği bilgi |
|---|---|---|
| ALLOWED | İzin | Geçerli bilet, belirtilen hat |
| UNKNOWN_CREDENTIAL | Ret veya kayıt masası | Bilet yüklü listede bulunamadı. Liste yaşı gösterilir |
| AMBIGUOUS_CREDENTIAL | İnceleme | Birden çok olası kayıt var |
| REVOKED | Ret | Bilet iptal edilmiş |
| OUTSIDE_VALIDITY | Ret | Geçerlilik günü veya saati uygun değil |
| WRONG_GATE_GROUP | Ret | Bilet bu kapıda geçerli değil. Biliniyorsa yetkili hat gösterilir |
| ALREADY_INSIDE | Politikaya göre uyarı veya ret | Önceki giriş ve çıkış kanıtı incelenebilir |
| PENDING_PASSAGE | Bekle veya incele | Önceki kapıda açık izin var |
| PASSAGE_UNCERTAIN | İnceleme | İznin uygulanıp uygulanmadığı belirsiz |
| ALREADY_OUTSIDE | Çıkış tutarsızlığı | Çıkış engellenmez |
| INVALID_SIGNATURE | Ret | İmzalı profil doğrulanamadı |
| CLOCK_UNTRUSTED | İnceleme | Zaman koşulu doğrulanamıyor |
| NOT_READY / STORAGE_FAILURE | Hizmet sorunu | Başka çalışan hatta veya görevliye yönlendir |
| DEADLINE_EXCEEDED | Süre doldu | Geç yanıtla kapı açma. Sonucu kontrol et |

Ziyaretçi mesajında gereksiz kimlik veya güvenlik ayrıntısı gösterilmez. Birincil gerekçe raporlamada tek kez sayılır. Ek uyarılar ayrı tutulur. Tek kullanımlık bilet, giriş adedi, personel, VIP, bölge geçişi ve karmaşık gün politikaları talep geldiğinde genişletilir.

### 9.5 Bağımsız çıkış ve tahliye

Çıkışın fiziksel olarak mümkün olması QR'a, ağ durumuna veya başarılı bir veri tabanı yazmasına bağlı olamaz. Çıkış sinyalini alamadığımızda sayımın güven düzeyi düşer. Uygulama çalışmıyorken de bu koşulun korunduğunu işletmeci doğrular.

[Bakanlığın yönetmelik kılavuzunda madde 47](https://webdosya.csb.gov.tr/v2/meslekihizmetler/2026/05/Binalar-n-Yang-n-Korunmas-Hakk-nda-Y-netmelik-K-lavuzu-20260507112134.pdf#page=44) turnikelerin çıkış kapısı olarak kullanılamayacağını belirtir. Bağımsız kaçış kapıları ve mekânın yetkili acil durum düzeni korunur. Acil durumda yazılım operatöre durumu gösterir ve normal giriş işlemini işletmeci prosedürüne göre durdurabilir. Yazılımdan toplu açma komutuna tahliye görevi verilmez. Paneldeki kişi tahmini tahliye sayımı olarak kullanılmaz.

## 10 Cihaz sözleşmesi

### 10.1 Adaptörün sorumluluğu

Adaptör, üreticinin belgeli mesajını ortak bir okutma veya gözlem anlamına çevirir. Cihazın hangi hatta bağlı olduğunu doğrular, süresini izler, yanıtı dönüştürür ve teslim kanıtını bildirir. Biletin geçerli olup olmadığına kendi başına karar vermez. Üreticinin kendi listesiyle karar verdiği kurulum ayrı bir çalışma profili olarak raporlanır.

| İşlem | Gerekli bilgi | Beklenen sonuç |
|---|---|---|
| Tanıtma | Yetkili cihaz, model, yazılım sürümü, kanal haritası, yetenek profili | Onaylanmış yapılandırma sürümü veya desteklenmeyen neden |
| Okutma | Cihaz, kanal, yön veya yön kaynağı, alınan değer, geliş anı, varsa üretici istek kimliği ve süre sınırı | Tek mantıksal deneme ve cihazın desteklediği yanıt |
| Karar yanıtı | Deneme, hedef kanal ve yön, sonuç, izin referansı, son geçerlilik anı | Teslim edildi, uygulanmadı, bilinmiyor veya süre doldu |
| İzin iptali | Orijinal izin ve hedef kanal | İptal teyidi, önceden uygulanmış, desteklenmiyor veya bilinmiyor |
| Geçiş gözlemi | Cihaz olayı, kanal, zaman, yön, varsa izin bağı | Doğrulanmış eşleşme, anonim geçiş, tekrar veya inceleme |
| Sağlık | Cihaz ve adaptör erişimi, son iletişim, hata ve sürüm | Kanal bazında hazır, sınırlı, kopuk veya bilinmiyor |

Her işlem her cihazda bulunmayabilir. Bir okuyucunun HTTP isteğine verilen olumlu yanıt zaten açma işlevi görüyorsa ikinci bir röle komutu gönderilmez. Her hat için açma yetkisi tek bir yola atanır.

### 10.2 Yetenek matrisi

| Yetenek | Kaydedilecek seçenekler | İş kuralına etkisi |
|---|---|---|
| Karar noktası | Açmadan önce yanıt bekler, yerel liste, yalnız rapor | Son iki profil anlık Edge kararını kanıtlamaz |
| QR taşıma | Tam metin, sınırlı uzunluk, sayısal, üretici dönüşümü | Desteklenebilir kaynak ve imzalı profil belirlenir |
| Hat kimliği | Ayrı cihaz, çoklu kanal, ayırt edilemiyor | Ayrıştırılamayan kanalla kapı bazlı yanıt verilmez |
| Yön | Cihaz bildirir, sabit hat ataması, belirsiz | Belirsiz yönde kesin kişi durumu üretilmez |
| Tekrar kimliği | Kalıcı işlem kimliği, oturum içi numara, yok | Tekrar ve yeniden başlama güveni değişir |
| Komut | İstek yanıtı, ayrı yetkili komut, yalnız gözlem | Aynı iznin iki fiziksel komut üretmesi önlenir |
| Süre | İstemci bekleme sınırı, açık kalma süresi, tekrar sayısı | Karar bütçesi ve iptal politikası belirlenir |
| Geri bildirim | İlişkili sensör, anonim sensör, teslim teyidi, hiçbiri | Doğrulanmış, anonim veya tahmini rapor |
| İptal | Kesin teyit, sorgulanabilir durum, yok | Yan kapıya güvenle aktarma şartları |
| Yerel çalışma | WAN yokken çalışır, yerel sunucuya bağımlı, bulut zorunlu | Çevrimdışı ürün kapsamı |
| Kullanıcı geri bildirimi | Ekran, ışık, ses veya yok | Mesajın cihazda mı görevli panelinde mi gösterileceği |

Her yetenek için üretici beyanı, test edildi, desteklenmiyor veya bilinmiyor durumu tutulur. Belirsiz özellik güven gerektiren bir politika için etkin sayılmaz. Aygıt yazılımı veya sürücü değişiminde etkilenen testler tekrarlanır.

### 10.3 Tekrar, zaman aşımı ve sürüm

Üretici istek numarasının hangi süre ve oturumda tekil olduğu kayıt altına alınır. Aynı cihaz, aynı kapsam ve aynı numara farklı içerikle gelirse çakışma oluşur. Kimlik yoksa kısa süreli tekrar bastırma yalnız yardımcı filtredir. Gerçek bir ikinci okutmayı kaybedebileceği için sınırlama raporlanır.

Yanıtı kaybolmuş bir işlem için cihazın aynı izin kimliğini tekrar uygulamayacağını bilmeden açma komutunu yeniden göndermeyiz. Durum sorgusu varsa onu kullanırız. Bulutta tekilleştirilmiş bir satır olması mekanik olarak tam bir kez açılmayı garanti etmez. Bekleme süresi istemcinin kabul ettiği sınırdan ağ ve gönderim payı düşülerek belirlenir. Kuyrukta süresini tüketmiş karar açma üretemez.

İlk genel uygulamalar sanal ve HTTP adaptörleridir. V0.2 masa deneyi için standart USB okuyucu bir test girişine veri sağlayabilir. Üretici SDK'sı, seri sürücü veya ESP32 adaptörü ancak gerçek örnekle kapsam kazanır. İki genel adaptörün geçmesi marka uyumluluğuna kanıt oluşturmaz.

**Ortak kabul paketi** her adaptörde geçerli ve geçersiz kod, eksik metin, yanlış kanal, eş zamanlı farklı sonuç, aynı isteğin tekrarı, yeni okutma, süresi geçmiş yanıt, kayıp teslim teyidi, geç sensör, tekrarlı sensör, cihaz yeniden başlatma ve gözlem kipinde sıfır fiziksel komutu kapsar. Desteklenmeyen yetenek için beklenen sınırlı davranış ayrıca sınanır.

## 11 Senkronizasyon

### 11.1 İki yön, iki ayrı ilerleme bilgisi

Bulutun hangi biletleri yayımladığı ve Edge'in hangi geçişleri gönderdiği farklı sorulardır. Tek bir “son güncelleme” alanı bu soruları cevaplayamaz. Her yön bağımsız tekrar edilebilir. Edge internet geldiğinde eşitleme yapar, internet varken de sürekli güncel kalmaya çalışır.

| Boyut | Sahibi | Örnek anlam |
|---|---|---|
| Protokol ve şema sürümü | İki tarafın ortak uyumluluk kararı | Mesajın hangi kurallarla yorumlanacağı |
| Kaynak revizyonu | İlgili kayıt kaynağı | Bir bilet için gelen değişikliğin yeniliği |
| Dağıtım sürümü | Bulut, firma ve etkinlik kapsamında | Bilet listesi, politika ve ilişkili yapılandırmanın birlikte geçerli hali |
| Etkin sürüm | Hedef Edge | Kontrolleri geçip karara gerçekten katılan liste |
| Yerel revizyon | Aktif karar sahibi | Kiosk ekleri, yerel engeller ve durum değişiklikleri |
| Yetki dönemi | Atanmış karar alanı | Hangi sahibin hangi dönemde karar verebildiği |
| Kaynak akışı ve sıra | Olay üreticisi | Kalıcı günlüğün sürekli bölümü, eksik aralıklar ve tekrarlar |
| Kabul konumu | Alıcı bulut | Her akışın kalıcı olarak kabul edilen kesintisiz son sırası |

### 11.2 Buluttan sahaya ilk kurulum

1. Yetkili kişi cihazı firma, etkinlik ve karar alanına atar. Kimlik, zaman, yeterli disk, desteklenen sürüm ve etkinlik kapsamı doğrulanır.
2. Edge HTTPS üzerinden paket tanımını alır. Tanım etkinlik ve hedef kapsamını, şema sürümünü, paket sürümünü, oluşturulma zamanını, kapsanan kaynakları, kayıt sayısını, içerik özetini ve bağlı politika sürümünü taşır.
3. İlk tam liste geçici alana alınır. Yarım indirme etkin listeyi değiştirmez. Güvenilir kanaldan gelen paket tanımına göre bütünlük, kapsam, kayıt sayısı, çakışmalar ve zorunlu özellikler doğrulanır.
4. Yeni dizin ayrı hazırlanır. Bu sırada gerçekleşen kiosk işlemleri, yerel iptaller, bekleyen izinler ve içeride durumları kaybedilmez. Son değişim aşamasında revizyon kontrol edilerek yerel farklar uygulanır.
5. Sürüm işaretçisi ve kalıcı içerik tutarlı şekilde etkinleştirilir. Bellek görüntüsü aynı sürüme geçtiğinde yeni kararlar serbest bırakılır. Değişim sırasında hiçbir karar eski biletle yeni politika karışımı kullanamaz.
6. Buluta gerçek etkin sürüm ve sonuç bildirilir. Önceki sürüm kontrollü kurtarma için tutulabilir. Eski sürüme dönmek yeni iptalleri sessizce kaldırmamalıdır.
7. İlk yükleme hiç tamamlanmadıysa cihaz giriş için hazır görünmez. Başka bir etkinliğin listesi otomatik yedek olarak seçilmez.

### 11.3 Değişiklik aktarımı

SignalR yeni sürüm bulunduğunu veya operatör ekranında bir değişiklik olduğunu haber verir. Bildirim kaçırıldığında periyodik HTTPS kontrolü ve yeniden bağlanma aynı eksiği kapatır. Bildirimin gelmesi güncellemenin uygulanmış olduğu anlamına gelmez.

Her fark paketi önceki ve hedef sürümü taşır. Ekleme, değiştirme, iptal ve açık geri alma işlemleri ayırt edilir. Başlangıç sürümü eşleşmiyorsa eksik zincir istenir. Fark zinciri artık tutulmuyorsa tam liste alınır. Uygulanmış sürüm tekrarı etkisizdir. Aynı sürüm farklı içerik özetiyle gelirse etkinleştirme durdurulur.

**Örnek.** Edge 84'teyken 85 bildirimi kaybolup 86 gelirse yalnız 85'ten 86'ya olan fark uygulanmaz. 84'ten başlayan zincir veya 86'nın tam paketi alınır. Bu sırada oluşturulmuş K17 yerel bileti yeni pakette yoksa korunur. Bulutun K17'yi kabul ettiği ve dağıtımın aynı kaydı içerdiği doğrulanınca geçici yerel kopya birleştirilir.

İptaller kaldırılmış satır olarak kaybolmaz. Eski kayıtların tekrarında bileti diriltmeyecek bir iptal izi gerekir. Bağlantısız kalmasına izin verilen süre ile fark ve iptal saklama penceresi uyumlu olmalıdır. Bu pencereyi aşmış cihaz tekrar tam kurulum doğrulaması yapar.

### 11.4 Sahadan buluta olay gönderimi

Edge, iş işlemiyle aynı kalıcı işlemde bir **gönderim kuyruğu** kaydı oluşturur. Arka plan hizmeti kuyruğu sıra ve bağımlılıklara göre sınırlı paketlerle gönderir. Anlık yükte geçiş, senkronizasyon ve rapor işlerinden önceliklidir. Gönderim gecikmesi ve disk doluluğu izlenir.

| Kural | İşleyiş |
|---|---|
| Paket | Gönderen cihaz, kaynak akışı, firma ve etkinlik kapsamı, yetki dönemi, sıra aralığı, paket kimliği, olay kimlikleri ve şema sürümleri taşınır |
| Yetki | Gönderenin ilgili akış için yetkisi doğrulanır. Kurtarılan eski olaylarla yedek kutunun yeni kararları ayrı tutulur |
| Kalıcı kabul | Bulut olayı, tekillik bilgisini ve gerekiyorsa sonraki işleme görevini kalıcı işlemde sakladıktan sonra onaylar. HTTP bağlantısının kapanması onay değildir |
| Tekillik | Firma ve değişmez olay kimliği iş tekrarını önler. Kaynak akışı ve sıra ikinci bütünlük kontrolünü sağlar. Gönderen değiştiğinde olay kimliği değişmez |
| Aynı olay, farklı içerik | Önceki kaydı ezme. Çakışmayı inceleme kuyruğuna ayır ve operatöre bildir |
| Kısmi başarı | Kabul edilen, önceden kabul edilmiş, geçici hatalı ve kalıcı inceleme gerektiren kayıtlar ayrı belirtilir. Onaysız kayıt silinmez |
| Yeniden deneme | Geçici ağ ve sunucu hatasında artan, üst sınırı olan ve zamanlaması dağıtılmış tekrar. Kimlik veya sürüm hatasında sürekli saldırgan tekrar yerine alarm |
| Silme | Yalnız kalıcı kabul doğrulandıktan sonra gönderim kuyruğundan çıkar. Yerel iş günlüğü kendi saklama politikasına tabidir |
| Rapor görünümü | Kabul ile rapora işlenme ayrılabilir. Panel işlenmiş konumu ve varsa veri açığını gösterir |

**Kayıp onay testi.** Bulut 501–510'u kaydeder ama cevap kaybolur. Edge tekrar gönderir. Bulut önceki kabulü bildirir, tekil iş etkisi değişmez. 507 eksikse kesintisiz kabul 506'da kalır. 508–510 kalıcı olarak alınmış olabilir. 507 gelince sıra tamamlanır. Kalıcı hatalı kaydı sessizce atlayıp tamlık iddia etmeyiz. Çözülemeyen boşluk raporda ve yetkili kapatma kaydında kalır.

**Bağımlılık testi.** Çevrimdışı oluşturulan K17'nin geçişi buluta biletinden önce varırsa gözlem kendi kimliğiyle saklanır. Bilet bağımlılığı çözülene kadar kesin rapora işlenmez. Tekrar denemede ikinci bir bilet veya ikinci bir giriş yaratılmaz.

### 11.5 Çatışma politikası

| Olay | Uygulanacak karar |
|---|---|
| Kesinti sırasında bulutta bilet iptal edildi, Edge geçiş verdi | Son bilinen listeyle verilmiş kararı koru. İptalin yürürlük ve Edge'e ulaşma anını göster. Sonraki girişi engelle |
| Yeni bulut kaydı sahaya hiç ulaşmadı | Son liste yaşını göster, bağlı kayıt masasına yönlendir. Aynı kaydın doğrulanmadan yeniden üretilmesini engelle |
| Yerel acil engel ve eski bulut kabulü çakıştı | Etkin yerel engeli koru. Yetkili açık kaldırma işlemi iste |
| Yerel kayıt ile sağlayıcı kaydı aynı kişiye benziyor | Kimlik kanıtı yoksa ayrı tut. Ortak başvuru referansı ve yetkili eşleme ile birleştir |
| Eski Edge devralmadan sonra karar bildirdi | Yetki dönemine göre incele. Tarihsel olayı kaybetme, mevcut durumu otomatik değiştirme |
| Eski sistemden gelen kayıt yeni geçişle çakıştı | Kaynak ve işlem bağıyla eşleştir. Belirsiz benzerlikte iki kaydı sakla ve inceleme işaretle |
| Kaynak yetkisi değişti | Değişiklik sınırını ve son yetkili revizyonu kaydet. Saat olarak son gelenin her alanı kazanmasına izin verme |

### 11.6 Uyumluluk ve büyüme

Mesajlarda anlamı bozmayan isteğe bağlı ek alanlar alt sürümle eklenebilir. Mevcut alanın anlamı, tekillik kapsamı veya zorunlu güvenlik kuralı değişiyorsa ana sürüm değişir. Desteklenmeyen zorunlu özellik güvenli biçimde reddedilir. Bilinmeyen alanları yok sayma izni güvenlik politikasını esnetemez. Geçiş sırasında eski ve yeni istemciyle karşılıklı uyumluluk testleri yapılır. Eski sürüm desteğinin süresi dağıtım takvimine bağlanır.

**Çoklu Edge için bugünden tutulan bilgiler** karar alanı, kaynak cihaz, akış kimliği, yetki dönemi, sıra, durum revizyonu, neden olan olay, etkin liste, olay ve teslim zamanlarıdır. Bunlar sonradan çakışmayı görmeyi sağlar. Ağ kopukken bağımsız iki kararı tek başına engelleyemezler.

| Gelecekteki saha | Tutarlılık tercihi | Bedel |
|---|---|---|
| 10 salon erişilebilir tek yerel ağda | Tek sahip ve salon ileticileri | Merkezi erişim ve kapasiteye bağımlılık |
| Salonların hakları gerçekten bağımsız | Yetki alanlarını açıkça böl, her alana ayrı sahip ata | Salonlar arası geçiş ve bilet taşıma kuralları gerekir |
| Aynı hak birden çok noktada kesin korunacak | Sahip yönlendirmesi veya çoğunlukla onaylanan koordinasyon araştır | Sahibe veya gerekli çoğunluğa ulaşamayan kısım bağımsız izin veremez |
| Bölünmede de giriş devam edecek | İşletmecinin onayıyla yerel karar, sonra uyuşmazlık raporu | Aynı hakkın iki yerde kullanılma riski kabul edilir |

UDP yayını veya MQTT ile “bu bilet kullanıldı” bildirimi dağıtımı hızlandırabilir. Paket kaybı, sıralama ve eş zamanlı karar sorununu tek başına çözmez. Çok sayıda ESP32 gerçekten yönetilecekse MQTTnet veya Mosquitto yeniden değerlendirilebilir. Protokol seçimi karar yetkisini değiştirmez.

### 11.7 Yeniden bağlantı ve etkinlik değişimi

Bağlantı geri geldiğinde Edge kimliğini doğrulatır ve kendi etkin sürümünü, kaynak akışlarını ve bilinen kabul konumlarını bildirir. Bulut hedef kapsamını, eksik dağıtımları ve kendi kalıcı kabul bilgisini döndürür. Kritik iptaller ile bekleyen olayların gönderimi birbirini süresiz bekletmeden ilerler. Birikmiş günlüklerin aktarımı devam ederken yeni bir okutma normal yerel yolu kullanır.

Her etkinlikte ağın yeniden kurulması veya kutuya elle dosya kopyalanması gerekmemelidir. Merkez yeni etkinliği doğru cihaza atar. Edge paketi önceden hazırlayabilir. Atama ve etkinleştirme ayrı işlemlerdir. Eski etkinlikte açık izin veya gönderilmemiş kayıt varsa yeni etkinliğe karıştırılmadan kendi kapsamıyla korunur. Saha sorumlusu doğru fuar adı, gün, hat ve örnek biletle aktivasyonu doğrular. Aynı cihazda aynı kanalın hangi etkinlik için karar verdiği her an tek anlamlı olmalıdır.

## 12 Firma izolasyonu ve QR

### 12.1 Firma sınırı

V1'de müşteriler elle açılır. İlk beş müşterinin elle kurulabilmesi yalnız yönetim akışını sadeleştirir. Veri ayrımı ilk gerçek müşteri verisinden önce etkin olmalıdır.

- Kullanıcı, kayıt firması, kiosk ve Edge ayrı kimlik türleridir. Her istekte doğrulanmış kimlikten firma ve izin verilen etkinlikler çözülür. İstek gövdesindeki firma numarasına güvenilmez.
- Firma verisi taşıyan kayıtlarda firma kimliği zorunludur. İlişkiler mümkün olan yerde firma ve etkinliği birlikte doğrular. Bir müşterinin bileti diğerinin kapısına bağlanamaz.
- Bulutta uygulama yetkilerine ek olarak [PostgreSQL satır düzeyi güvenliği](https://www.postgresql.org/docs/current/ddl-rowsecurity.html) kullanılır. Normal uygulama rolü tablo sahibi, süper kullanıcı veya politikaları aşabilen rol olmaz. Bakım ve şema değişimi için ayrı yetki kullanılır.
- Bağlantı havuzundan gelen bir bağlantıda önceki firmanın bağlamı kalmamalıdır. İşlem kapsamı açıkça kurulup temizlenir. Yetki bağlamı bulunmayan istek erişim alamaz.
- Arka plan görevleri, raporlar, dışa aktarım, önbellek anahtarları, SignalR grupları, dosya depoları ve webhook hedefleri de aynı kapsamı taşır. RLS bunların tamamını tek başına korumaz.
- Edge yalnız atanmış etkinliğin gereken verilerini alır. Kiralık bir kutu başka müşteriye geçmeden önce açık kuyruklar, cihaz yetkileri, dosyalar, dizinler ve yedekler kontrollü olarak kapatılır.

| Yetki profili | Yapabilir | Varsayılan sınır |
|---|---|---|
| Firma yöneticisi | Kendi etkinliğini, yetkilerini ve raporlarını yönetir | Diğer müşterilere erişemez |
| Kayıt entegrasyonu | Atanmış kaynakta bilet oluşturur, günceller ve iptal eder | Kapı açamaz, başka kaynağı değiştiremez |
| Kiosk | Atanmış etkinlikte kayıt oluşturur ve kendi işlemini tekrar sorgular | Tüm ziyaretçi listesini alamaz |
| Hat görevlisi | Kendi hatlarının sonucunu ve görevli yönlendirmesini görür | Toplu dışa aktarım ve politika değişikliği yapamaz |
| Saha sorumlusu | Gerekçeli düzeltme, onaylı devralma ve kapanış yapar | Yetki dönemi ve müdahaleleri kayıtlı kalır |
| Teknik destek | İzinli sürede cihaz sağlığı ve tanılama görür | Kişisel veriye sürekli erişim verilmez |

Bunlar yetki ihtiyaçlarıdır. V1'de müşterinin serbestçe rol tasarlayabildiği bir yönetim sistemi gerektirmez.

### 12.2 Cihaz ve operasyon güveni

Her Edge kendi özel anahtarına ve istemci sertifikasına sahip olur. Bulut bağlantısında [karşılıklı TLS ile cihaz doğrulaması](https://learn.microsoft.com/en-us/aspnet/core/security/authentication/certauth?view=aspnetcore-10.0) uygulanır. Sertifika cihazın kimliğini doğrular. Firma, alan, etkinlik, dönem ve işlem yetkisi ayrıca kontrol edilir. Özel anahtarlar günlük, kurulum paketi ve genel veri yedeğine girmez.

İlk eşleştirme yetkili kurulumla yapılır. Etkinlik ve kesinti penceresini kapsayan süre, yenileme ve iptal prosedürü önceden doğrulanır. Çalınan kutunun merkezi erişimi kesilir. Çevrimdışı bir cihazın uzaktan iptali hemen öğrenemeyeceği kabul edilir. Bu nedenle yerel yetki kapsamı, geçerlilik süresi ve gerektiğinde işletmecinin fiziksel devreden çıkarma prosedürü birlikte tasarlanır.

Yerel kiosk ve operatör erişimi WAN kesikken doğrulanabilmelidir. Yerel HTTPS sertifikaları ve gerekli güven zinciri test edilir. Kimlik sunamayan eski cihazlar için üreticiye uygun sınırlandırılmış bağlantı ve risk kabulü değerlendirilir. İnternete açık kontrol arayüzü oluşturulmaz. Uzaktan destek gerekirse onaylı, süreli ve denetlenebilir VPN erişimi düşünülebilir. Tailscale konuşulan adaylardan biridir.

### 12.3 Üç QR profili

| Profil | Bilet nerede doğar? | Edge'in doğrulaması | Kullanım |
|---|---|---|---|
| Harici mevcut QR | Kayıt firması | Tam değer veya doğrulanmış eşleme ile etkin liste, iptal, gün, grup ve durum | İlk ticari öncelik |
| Yerel rastgele QR | Edge'e bağlı kiosk veya görevli | Yerelde kayıtlı tekil ve tahmin edilemeyen kimlik, aynı iş kuralları | WAN kesintisinde V1 yeni kayıt yolu |
| Yetkili imzalı QR | Bulut veya özel yetkilendirilmiş bağımsız üretici | İmza, veren, hedef, etkinlik, zaman, iptal, durum ve izin kapsamı | Önceden listede bulunmayan kodun bağımsız doğrulanması gerektiğinde |

Kendi QR'ımızı üretmek ile onu imzalamak iki ayrı karardır. Aynı Edge'in kaydettiği ve her kapının aynı Edge'e sorduğu bir kayıt için ilk sürümde rastgele kimlik yeterlidir. Bağımsız imzalı bilet desteği okuyucunun tam içeriği güvenilir biçimde iletmesiyle başlar.

### 12.4 İmzalı profil için tasarım

**Önerilen profil** JWS Compact biçiminde, sabit ES256 algoritmasıyla imzalanmış, sürümlü bir bilet. Kabul edilen algoritma ve anahtar türü yapılandırmadan gelir. Mesajın istediği keyfî algoritma veya dış anahtar adresi kullanılmaz. İlgili standartlar [JWS](https://www.rfc-editor.org/rfc/rfc7515.html), [algoritmalar](https://www.rfc-editor.org/rfc/rfc7518.html) ve [JWT güvenlik uygulamalarıdır](https://www.rfc-editor.org/rfc/rfc8725.html).

| Unsur | Zorunlu kontrol |
|---|---|
| Korumalı başlık | Profil tipi ve sürümü, sabit algoritma, önceden bilinen anahtar kimliği |
| Veren ve hedef | Yetkilendirilmiş veren, doğru uygulama hedefi, firma ve etkinlik kapsamı |
| Bilet ve kod kimliği | Değişmez bilet kimliği ile yenilenebilir kod kimliği ayrı. Yeniden baskıda eski kodun geçerliliği açıkça kararlaştırılır |
| Zaman | Üretim, geçerlilik başlangıcı, bitiş ve kabul edilen saat sapması. Güvenilmez saat ayrıca ele alınır |
| Haklar | Gereken asgari gün ve grup bilgisi veya doğrulanabilir hak referansı. Veren kendisine tanınandan fazla hak üretemez |
| Yerel politika | İptal, engel, bilinen kod yenilemesi, aktif izin ve içeride durumu tekrar kontrol edilir |

Özel imza anahtarı yalnız yetkili üreticide tutulur. Doğrulayan Edge'e açık anahtarlar önceden dağıtılır. Bağımsız kiosk üreticisi gerekiyorsa her cihaz için dar kapsamlı ayrı anahtar, süre ve iptal planı gerekir. Cihaz iletişim sertifikası, QR imza anahtarı ve webhook sırrı farklı amaçlara ayrılır.

Anahtar değişiminde yeni açık anahtarlar tüm hedeflere dağıtılır ve uygulandığı görülür. Sonra yeni üretime geçilir. Eski anahtarın olağan doğrulama süresi mevcut biletlerin geçerliliğine göre belirlenir. Sızıntı halinde olağan geçiş beklenmez, acil iptal ve kesinti etkisi yönetilir. Tanınmayan anahtar, yanlış hedef, imza hatası veya bozuk imzalı biçim genel harici kod aramasına düşmez.

İmza içeriği şifrelemez ve ekran görüntüsü kopyalanmasını önlemez. Açık kimlik bilgileri QR'a gömülmez. En uzun gerçek kod telefonda, basılı kartta ve saha okuyucusunda test edilir. Yalnız sayısal kısa çıktı veren okuyucu için bu profil seçilmez.

### 12.5 KVKK ve veri yaşam döngüsü

Pilot öncesi organizatör, kayıt firması ve hizmet sağlayıcının fiilî rolleri, amaç, hukuki dayanak, aydınlatma, saklama, erişim, dış hizmetler ve varsa yurt dışı aktarım değerlendirmesi yetkili taraflarla belgelenir. Bu tasarım tek başına mevzuata uygunluk beyanı oluşturmaz. [KVKK temel ilkeleri](https://www.kvkk.gov.tr/SharedFolderServer/CMSFiles/d077b665-66b6-4615-975a-249f93e084ba.pdf#page=13) ve [silme, yok etme ve anonimleştirme yönetmeliği](https://www.kvkk.gov.tr/Icerik/5441/KISISEL-VERILERIN-SILINMESI-YOK-EDILMESI-VEYA-ANONIM-HALE-GETIRILMESI-HAKKINDA-YONETMELIK) değerlendirmeye temel alınır.

| Veri | Varsayılan yaklaşım | Kapanış kontrolü |
|---|---|---|
| Ad, telefon, e-posta | Geçiş Edge'ine taşınmaz. Gerekli kayıt işlemi ayrıca sınırlandırılır | Geçici ekran ve baskı verileri temizlenir |
| Ham QR ve erişim sırları | Uygulama günlüklerine, hata görüntülerine veya destek paketine konmaz | Örnek günlükler ve yedekler kontrol edilir |
| Bilet ve hareket | Kişiye bağlanabilirse korunur. Yalnız gerekli kimlik ve gerekçe tutulur | Aktarım doğrulanır, yerel kopya belirlenen sürede kaldırılır |
| Eşitlenmemiş kayıt | Şifreli saklama, sınırlı erişim ve sorumlu kişi | Azami bekleme süresi ve çözüm kararı pilot öncesi tanımlanır |
| Yedek ve dışa aktarım | Şifreleme, süreli erişim ve envanter | Saklama süresi, imha ve geri yüklemede silinmiş verinin yeniden açılmaması kontrol edilir |
| İstatistik | Gerektiğinde kimliksiz toplam | Küçük gruplarda yeniden tanımlama riski değerlendirilir |

Tüm etkinliklere uyan sabit bir yasal saklama süresi varsayılmıyor. Silme zamanını, istisnayı onaylayacak kişiyi ve tamamlanma kanıtını etkinlik dosyasında belirtmek canlıya geçiş koşuludur.

## 13 Kayıt ve entegrasyon

### 13.1 Dosyadan ilk bilet listesine

İlk kaynak Excel ve CSV, ikinci kaynak kayıt firması API'sidir. Kendi QR üretimimiz kapıda kayıt için ilk akışta bulunur. Tam bir bilet satış sistemi, ödeme veya bağımsız kiosk ürünü geliştirmek asgari akışın koşulu değildir.

1. Firma ve etkinlik seçilir. Yetkili kullanıcı kayıt kaynağını, dosyanın tam liste mi değişiklik listesi mi olduğunu ve sütun eşlemesini doğrular.
2. Zorunlu bilet referansı, QR metni, izin verilen günler ve kapı grupları denetlenir. Etkinlik varsayılanları varsa önizlemede belirtilir. Makro ve formüller çalıştırılmaz.
3. Excel'in uzun sayıyı yuvarlaması veya sıfırları kaybetmesi geri döndürülemeyebilir. Belirsiz değer uydurulmaz, kaynaktan metin biçiminde tekrar istenir.
4. Önizlemede toplam, yeni, aynı, değişen, iptal edilen, eksik ve çakışan satır sayıları gösterilir. Kritik hata varsa çalışan liste korunur. Aynı dosyanın yeniden yüklenmesi yeni bilet yaratmaz.
5. Bir kaydın yeni dosyada görünmemesi kendiliğinden iptal sayılmaz. Kaynağın tam liste yenileme anlamı, önceki sürümle farkı ve toplu iptal sayısı açıkça onaylanır. Diğer kaynakların ve yerel kioskun kayıtları korunur.
6. Sonuç sürümlü yayımlanır. Bulut kabulü, Edge'in indirmesi, etkinleşme ve hat üzerinden örnek okuma ayrı durumlar olarak gösterilir.

### 13.2 İnternet yokken kapıda kayıt

**Birincil karar.** V1'de yetkili kiosk veya görevli ekranı yerel HTTPS API üzerinden Edge'e başvurur. Veri tabanına doğrudan yazma yetkisi almaz. Gerekli ekran, yazı tipi, kimlik doğrulama ve QR oluşturma bileşenleri internet olmadan çalışabilmelidir.

| Adım | Başarılı durum | Bir şey ters giderse |
|---|---|---|
| 1. Hazırla | Kiosk etkinliğe atanmış, yerel yetkisi geçerli, Edge erişilebilir | Bağlı görevli masasına yönlendir |
| 2. Başvur | Kiosk kayıt isteğine sabit bir işlem kimliği verir. Gerekli en az veriyi yollar | Tekrar denemede aynı kimlik kullanılır |
| 3. Üret | Edge firma, etkinlik, kaynak ve işlem kimliğini denetler. Yeni bilet ve tahmin edilemeyen kod oluşturur | Aynı işlem farklı veriyle gelirse çakışma incelemesi |
| 4. Kaydet | Bilet, kod bağı, işlem sonucu ve gönderim kaydı birlikte kalıcılaşır | Yazma tamamlanmazsa kullanılabilir QR verilmez |
| 5. Kullanıma aç | Bellek dizini güncellenir. Yerel doğrulama mümkün olunca yanıt döner | Yanıt kaybında aynı başvuru aynı bileti döndürür |
| 6. Göster veya bas | Telefon veya baskı üzerinden QR sunulur. Diğer kapıda hemen tanınır | Baskı hatası yeni kayıt üretmez. Yetkili yeniden baskı veya kod yenileme yapılır |
| 7. Uzlaştır | Bulut aynı bilet kimliğini kabul eder. Sonraki tam liste kaydı ezmez | Sağlayıcıya aktarım uyuşmazlığı inceleme kuyruğuna gider |

Yalnız özet saklayan bir dizin QR değerini yeniden üretemez. İlk yanıt kaybı ve yeniden baskı için kısıtlı süreli, korumalı işlem sonucu veya yetkili yeniden üretim yöntemi gerekir. İlk talebin aynı sonucu döndürebileceği süre, kiosk tekrar penceresini kapsar. Kiosk yeniden başladıktan sonra aynı başvuruyu hatırlayabilmelidir.

**Kesinti türleri.** Kayıt firmasının yalnız bulutta çalışan uygulaması yerel API kullanamıyorsa önceden onaylanmış yerel kayıt ekranına geçilir. Kiosk Edge'e erişemiyorsa bağlı masaya yönlendirilir. Kayıt için dış ödeme veya kimlik doğrulaması zorunluysa bu şartlar kendiliğinden tamamlanmış sayılmaz. Bağımsız imzalı üretim ancak bu ticari kurallar ve anahtar yönetimi çözüldüğünde gündeme gelir.

### 13.3 Kayıt firması için sözleşme

| İşlem | Girdi ve yetki | Sonuç |
|---|---|---|
| Bilet oluştur veya değiştir | Yetkili kaynak, etkinlik, dış kayıt anahtarı, kaynak revizyonu, istek tekillik anahtarı | İç kimlik, kabul edilen revizyon, dağıtım durumu |
| İptal et veya açıkça geri al | Hedef bilet, yetkili yeni revizyon, yürürlük zamanı, gerekçe | Kabul, mükerrer, eski sürüm veya çakışma. Sahaya ulaşıp ulaşmadığı ayrı |
| Toplu aktar | Kaynak, dosya sürümü, tam veya fark anlamı, kapsam | İşlem durumu ve satır bazında hata raporu |
| Dağıtımı sorgula | Etkinlik ve hedefler | Yayımlanmış, indirilmiş ve uygulanan sürüm, son temas ve hata |
| Geçişleri çek | Yetkili etkinlik, sayfalama konumu, filtre ve kanıt türü | Kararlı olay kimlikleri, devam konumu ve eksik aralıklar |
| Bilet durumunu sorgula | Yetkili kapsam ve bilet referansı | Son bilinen durum, kanıt, kaynak, son olay, son başarılı eşitleme ve veri yaşı |
| Dış bildirim al | Onaylı hedef, olay kategorileri, gizli anahtar ve sürüm | İmzalı teslimat, tekilleştirme ve yeniden deneme durumu |

Aynı işlem anahtarıyla aynı anlamdaki istek önceki sonucu alır. Farklı içerik çakışma üretir. Sağlayıcının artan revizyonu yoksa karşılıklı kabul edilmiş aktarım sırası ve karşılaştırma yöntemi belirlenir. Geç gelen kayıtların kaçmaması için dışa aktarma yalnız gerçekleşme saatine göre ilerlemez. Kabul sırası veya kararlı bir devam konumu kullanılır.

**Webhook.** Teslimatta benzersiz olay ve teslimat referansı, zaman, anahtar sürümü ve gövdeye bağlı imza bulunur. Alıcı imzayı, kabul edilen zaman aralığını ve tekrar kimliğini denetler. Zaman aşımı ve geçici hata sınırlı aralıklarla tekrar denenir. Kalıcı hata görünür olur ve yetkili yeniden teslim edebilir. Anahtar yenileme, sıralama farkı ve veri çekerek eksik tamamlama protokolü ortak testte gösterilir. Webhook erişilememesi kapı kararını etkilemez.

**Örnek bulut cevabının anlamı.** “Son bilinen durum içeride. Son geçiş 14.28, son eksiksiz eşitleme 14.32, saha bağlantısı kesik.” Saat 14.50'de bu cevap 18 dakikalık bilgi açığını görünür kılmalıdır. Daha yeni bir sağlık sinyali gelmiş olması eksik olayların tamamlandığını göstermez.

## 14 Panel ve işletim

### 14.1 İlk ekran ve raporlar

| Görünüm | Göstergeler | Yanlış yorumu önleyen bilgi |
|---|---|---|
| Etkinlik özeti | Doğrulanmış giriş ve çıkış, tekil bilet, tahmini içeride, belirsiz kayıt | Kaynak, kip, son veri zamanı, eksik hatlar ve kanıt seviyesi |
| Hatlar | Dakikada okuma, izin, ret, dönüş, bekleyen izin, tekrar ve hata | Yön, cihaz, sürüm, son iletişim ve sensör kapasitesi |
| Ret inceleme | Gerekçe dağılımı, masaya yönlendirme, düzeltme | Biletin maskeli referansı ve kullanılan liste sürümü |
| Kayıt masası | Yerel yeni kayıtlar, buluta ulaşmayanlar, yeniden baskı ve çakışma | İnternet ile yerel bağlantının ayrı durumu |
| Dağıtım | Aktif liste ve politika, son doğrulama, yeni iptaller, senkron gecikmesi | İndirilmiş sürümle etkin sürüm ayrı gösterilir |
| Operasyon | Disk, kuyruk, saat, sıcaklık mevcutsa cihaz sağlığı, yedek yaşı | Yetkili karar sahibi, dönem ve hazır olma durumu |
| Kapanış | Excel veya CSV raporu, eksik sıra aralıkları, düzeltmeler, tahminler | Raporun üretildiği an, kapsanan dönem ve karşılaştırma sınırları |

İlk React ekranı bu bilgilerin en küçük kullanılabilir grubunu sunar. İnternet yokken yerel Edge görünümü çalışır. Uzak ekran buluta dayanır ve eskimiş veriyi etiketler. SignalR bağlantısı yeniden kurulunca ekran son durum ve kaçırılmış olayları yeniden alır. Ekran bağlantısının kopması kapıyı durdurmaz.

**Sayım kuralları.** Toplam giriş fiziksel giriş olaylarını, tekil bilet en az bir kez giriş yapan farklı biletleri, içeride durumu son güvenilir konumu ifade eder. Başlangıç doluluğu biliniyorsa anonim akış için başlangıca girişler eklenir, çıkışlar düşülür. Bilet bazlı sayı ve fiziksel akış ayrı tutulur. Aynı hareketin sensör ve izinden iki kez toplanması önlenir. Açıklanamayan negatif fark gizlenmez. Çıkışlar eksikse kesin içeride sayısı sunulmaz.

Excel çıktılarında kimlikler metin olarak korunur. Dış kaynaktan gelen hücrelerin formül olarak çalıştırılmasına karşı çıktı kontrol edilir. İndirme, kapsam, kullanıcı ve üretim anı kaydedilir.

### 14.2 İzleme ve alarm

İlk öneri 10 saniyede bir sağlık sinyali ve üç ardışık kayıpta bağlantı alarmıdır. Bunlar pilotta ayarlanır. Buluttaki gözlemci nöbetçiye telefon bildirimi gönderebilir. İnternet de kesikken bağımsız yerel cihazdan uyarı gerekir.

| Belirti | İlk ayrım | Sorumlu tepki |
|---|---|---|
| Bulut sinyal almıyor, yerel karar testi başarılı | WAN veya bulut erişimi | İptal yaşı ve kuyruk takibi, operatöre bilgi |
| Edge'e yerel erişim de yok | Cihaz, süreç, güç veya LAN | Bağımsız gözlemciyle doğrula, kurtarma kararını başlat |
| Tek hat sessiz | Hat bağlantısı, okuyucu veya giriş yoğunluğu | Test bileti ve cihaz sağlık kontrolü. Trafik olmaması tek başına arıza sayılmaz |
| Giriş izni var, dönüşler kayboldu | Sensör veya eşleme bozulmuş olabilir | Kesin sayımı askıya al, operatöre belirsiz kayıtları göster |
| Eski liste veya artan kuyruk | Dağıtım, kimlik, sürüm ya da disk | Son eksiksiz sürümü koru, sorumluya veri açığını bildir |
| Sık gecikme veya depolama hatası | Yazıcı kuyruk süresi, disk, CPU, ağ ve cihaz gecikmesi | Ölçümleri ayır, çalışmayan hattı canlıdan çıkar |

Sürecin çalışması, hizmetin hazır olması ve diğer sistemlere ulaşabilmesi ayrı ölçülür. Hazır olma kontrolü etkinlik, yetki, saat, dizin ve yazılabilir depolamayı içerir. Olağan WAN kaybı tek başına hazır olmayı kaldırmaz. Alarmda ilk görülme, etkilenen alan, sorumlu, alınan aksiyon ve kapanış bulunur.

### 14.3 Kurulum ve değişiklik

Mac'ten sahaya geçerken hedef paket, işletim sistemi, sürücü ve veri şeması uyumu kaydedilir. Yeni sürüm önce laboratuvarda, sonra sınırlı cihazda denenir. Etkinlik öncesi değişiklik dondurma aralığı kararlaştırılır. Yoğunluk sırasında otomatik sürüm yükseltme yapılmaz.

İmzalı paket doğrulanır, tutarlı yedek alınır, dönüş yolu sınanır. Geriye uyumsuz veri değişikliği varsa yalnız eski uygulamayı başlatmak güvenli sayılmaz. Yeni olayları koruyabilen geri alma veya ileri düzeltme yöntemi gerekir. Uzaktan kurulum, yerel görevlinin yetkisini ve işlem günlüğünü korur. Sürüm, cihaz ve müşteri kapsamı envanterde kalır.

## 15 Kesinti ve kurtarma

### 15.1 Kalıcılık politikası

Bilet araması ve kural hesabı bellekte yapılır. Yetkili bir izin için kalıcı yazma beklenir. Böylece elektrik kaybında hiç kaydedilmemiş iznin doğuracağı belirsizlik azaltılır. Ağda yanıtın veya mekanik hareketin kesinliğini bununla garanti edemeyiz.

Yerel disk üzerinde SQLite, WAL ve FULL dayanıklılık ayarı başlangıç adayıdır. [SQLite eşitleme ayarları](https://www.sqlite.org/pragma.html#pragma_synchronous) ile [WAL davranışı](https://www.sqlite.org/wal.html) gerçek SSD, dosya sistemi ve güç kesintisiyle doğrulanır. SQLite aynı anda tek yazıcıya izin verdiğinden yazma işlemleri kısa tutulur. [Microsoft.Data.Sqlite asenkron çağrıları](https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/async) gerçekte eşzamanlı çalışır. Arka plan işleri ön plandaki kalıcı kararı uzun süre bloke etmemelidir.

- Geçiş yazım kuyruğu sınırlıdır. Süresi geçmiş bir isteğin geç açma komutuna dönüşmesi engellenir.
- Toplu aktarım, rapor ve yedekleme küçük işler halinde yürür. Disk doluluğu ve WAL büyümesi izlenir. Ağ paylaşımında canlı SQLite dosyası kullanılmaz.
- Yetkili olumlu karar kaydedilemiyorsa giriş izni üretilmez. Sistem hatası ile geçersiz bilet ayrı raporlanır. Çıkışlar bağımsız kalır.
- İlk açılışta kimlik ve dönem doğrulanır. Kalıcı etkin liste, yerel ekler, engeller, bilet durumları, açık izinler, cihaz tekrar kayıtları, gönderim kuyruğu ve sıra konumu yüklenir. Yeniden başlama hedefi 10.000 biletle birkaç saniye içinde hazır olmaktır. Ölçüm olmadan taahhüt edilmez.

### 15.2 Arıza matrisi

| Arıza | Beklenen davranış | Toparlanma kanıtı |
|---|---|---|
| WAN veya merkez kesildi | Yerel doğrulama, kiosk ve kayıt devam eder. Bulut değişiklikleri bekler | Bağlantı sonrası eksiksiz liste ve olay karşılaştırması |
| Yalnız SignalR kesildi | HTTPS kontrolü devam eder | Kaçan değişiklik ve ekran farkı kapanır |
| Kiosk ağı koptu | Bağlı masaya yönlendir | Aynı işlem iki bilet üretmedi |
| Tek salon ayrıldı | Erişilen salon çalışır, kopuk salon bağımsız yeni yetki almaz | Yeniden bağlanınca hat testi ve eksik gözlem kontrolü |
| Adaptör durdu | İlgili hattı devreden çıkar, diğer hatları koru | Doğru hat, yeni istek ve tekrar testi |
| Edge süreci sonlandı | İşletim sistemi yeniden başlatır, hazır olana kadar yeni giriş kararı durur | Süre ve açık izinlerin durumu kaydedilir |
| Disk dolu veya bozuk | Yetkili giriş işlemi durur, operatör alarmı | Kurtarılan veri, kayıp aralık ve yazma testi |
| Ana kutu tamamen kayıp | Yetkili saha sorumlusu yedek veya eski yol prosedürünü seçer | Eski karar yolu ayrılmış ve yeni sahip doğrulanmış |
| Saat güvenilmez | Zaman bağımlı kararlar incelemeye gider | Saat kaynağı, sapma ve etkilenen karar aralığı kontrol edilir |
| WAN ve ana kutu birlikte kayıp | Bağımsız yerel yedek, mümkün değilse önceden onaylanmış görevli süreci | Gerçek kayıp penceresi ve elle tutulan kayıtlar raporlanır |

### 15.3 Soğuk yedekle devralma

V1 canlı saha paketinde yedek bir kutu ile eski sisteme dönüşün ikisi de prova edilir. Otomatik yüksek erişilebilirlik sistemi ilerideki bir tasarımdır.

1. **Önceden hazırla.** Yedek kendi kimliği ve çevrimdışı kullanılabilir sınırlı yetkisiyle hazırlanır. Uyumlu yazılım, sertifikalar ve gerekli sürücüler kurulur. Ana kutunun özel anahtarı kopyalanmaz.
2. **Bağımsız kopya oluştur.** Açılışta ve kararlaştırılan aralıkta ana kutu kaybolduğunda da erişilebilen şifreli bir ortamda tutarlı kopya al. [SQLite çevrimiçi yedekleme yöntemi](https://www.sqlite.org/backup.html) kullanılabilir. WAL etkin canlı sistemin yalnız ana dosyasını kopyalama. Gerekli veri çözme anahtarına yetkili kurtarma yolu olmalı.
3. **Bütünlüğü kanıtla.** Yedeğin zamanı, son olay sırası, etkin liste sürümü ve doğrulama sonucu kaydedilir. Bilet, kiosk, iptal, durum, belirsiz izin ve gönderim kuyruğu birlikte kurtarılabilir olmalıdır. Kopya açılarak sınanır.
4. **Eski sahibi ayır.** Yetkili görevli eski karar yolunun erişimini ve otomatik geri dönüşünü keser. Sadece ana kutuya ulaşamamak onu devreden çıkarmış sayılmaz. Eski sahibin dışlandığı doğrulanamıyorsa aynı alanda yeni karar yetkisi açılmaz.
5. **Yeni dönemi başlat.** Yedeği doğrulanmış kopyadan aç. Eski olayların kimliklerini ve kaynak akışını koru. Yeni kararlar için farklı dönem ve akış kullan. Cihaz hedefini üreticinin desteklediği servis adı veya yapılandırmayla devret.
6. **Boşluğu görünür kıl.** Son yedekten sonraki kayıtları bağımsız panel veya bulut kayıtlarıyla karşılaştır. Eksik kiosk bileti ve içeride durumunu sessizce yeniden oluşturma. Güveni etkileyen boşlukta kesin tekrar engellemeyi askıya al.
7. **Prova et.** Bir kabul, bir ret, yerel kiosk bileti ve tekrar denemesi yap. Eski kutuyu geri getirdiğinde ikinci karar yolu açılmadığını göster. Eski kuyruk kurtarılırsa özgün kimlikleriyle uzlaştır.

**Ölçülecek iki kayıp.** RTO, kesintiden ilk başarılı yetkili işleme kadar geçen süredir. RPO, kaybedilebilecek son veri aralığıdır. İlk prova için ayrı ayrı beş dakika tartışma hedefi konabilir. Bunlar kabul edilmiş hizmet seviyesi değildir. Beş dakikada bir kopya başlatılması, geç tamamlanan veya başarısız kopyalar varsa beş dakikalık kayıp sınırı sağlamaz. İnternet yokken son kopyadan hemen sonra bilet oluşturup ana kutuyu kaybetme deneyi zorunludur.

### 15.4 Önceki işletmeci sistemine dönüş

- Pilot öncesinde eski uygulamanın adresleri, desteklenen ayarlar, sorumlular, internet gereksinimi ve geri dönüş adımları işletmeciyle belgelenir. Bu prosedür ölü Edge üzerinden çalışmaya bağımlı olamaz.
- Kararı yetkili saha sorumlusu verir. Önce Edge'in ilgili kapsamdaki yetkisi kaldırılır. Sonra eski yol etkinleşir. Zaman aşımında her isteği ikinci karar sahibine yönlendiren otomatik davranış kullanılmaz.
- Eski sistemde bir geçerli ve bir geçersiz biletle sonuç doğrulanır. Yerel kiosk kayıtlarını, son iptalleri ve içeride durumunu alamayan eski sistemin kısıtları ilan edilir.
- Eski yol yalnız buluttan çalışıyorsa çift kesintide onaylı görevli düzeni gerekir. Bu düzen de yoksa canlı pilot başlatılmaz.
- Dönüş aralığı, hangi sistemin yetkili olduğu ve varsa elle alınan kayıtlar kaydedilir. Edge tekrar yetki almadan önce veriler uzlaştırılır. Eşleşmeyen kayıtlar gizlenmez.

**Sınır.** Tek kutu arızası, ortak anahtarın kaybı ve iki salon arasındaki bağlantının kopması aynı yedekle çözülemez. Her arızanın ayrı sahibi, deneyi ve onaylı işletme kararı vardır.

## 16 Kapasite ve ölçüm

### 16.1 Referans senaryolar

Ziyaretçi, bilet, okutma ve fiziksel geçiş sayıları eşit olmak zorunda değildir. Gün boyu tekrar girişler, retler ve görevlilerin testleri olay hacmini artırır. Bir milyon bilet ilk ürünün tasarım şartı değildir.

| Senaryo | Varsayım | Ortalama geliş gereksinimi | Yorum |
|---|---|---|---|
| Tipik fuar | 4.000 kişi 30 dakikada gelirse | 2,22 kişi/sn | Dört girişte hat başına ortalama 1,8 saniyede bir kişi |
| Üst referans | 10.000 kişi 30 dakikada gelirse | 5,56 kişi/sn | Dört girişte hat başına 0,72 saniyede bir kişi gerekir |
| Kısa pik | 10.000 kişi 15 dakikada gelirse | 11,11 kişi/sn | Yirmi aktif girişte hat başına 1,8 saniyede bir kişi gerekir |
| Teknik pay | 20.000 bilet | Kayıt hacmi | Liste yükleme, bellek, yedek ve yeniden başlama sınaması |
| Gelecek festival | 100.000 kişi, 120 turnike, 10 salon | Geliş dağılımı ayrıca gerekir | Karar alanları, bağlantı kaybı, ortak ağ ve işletim deneyi |

Bu hesaplar tüm katılımcıların belirli aralıkta geldiği varsayımsal yüklerdir. Altı hatlı örnekte yalnız dört giriş vardır. 20 turnikenin bir bölümü çıkışa ayrılırsa 20 giriş kapasitesi kullanılamaz.

**Fiziksel kapasite örneği.** Hat başına ortalama çevrim üç saniye ölçülürse dört giriş dakikada yaklaşık 80, 30 dakikada 2.400 kişi geçirebilir. İlk yarım saatte 4.000 kişi gelirse ideal kesintisiz durumda dahi yaklaşık 1.600 kişi bekler. Karar süresi düşse bile fiziksel çevrim değişmiyorsa daha fazla hat veya farklı ziyaretçi dağılımı gerekir. Gerçek kapasiteyi hat başına ölçeriz.

**Bellek örneği.** Bilet başına varsayımsal 32 bayt ham veriyle 4.000 kayıt 128.000 bayt, 10.000 kayıt 320.000 bayt, 20.000 kayıt 640.000 bayt ve 100.000 kayıt 3.200.000 bayt tutar. 10.000 kayıt yaklaşık 312,5 KiB'dir. Bu yalnız çıplak alan hesabıdır. Dizinin boş kapasitesi, metinler, anahtarlar, durumlar, iki listeyi aynı anda tutma, ağ tamponları ve günlük ayrıca ölçülür. 100.000 kaydın gerçek bellek tüketimi ölçülmeden garanti verilmez.

### 16.2 Ölçüm sözleşmesi

| Ölçü | Başlangıç ve bitiş | Kapsam |
|---|---|---|
| Ziyaretçi beklemesi | Kuyruğa katılma → geçişi tamamlama | İzinli örneklem, medyan ve p95. Kayıt kuyruğu ayrıca |
| Okutma ile açılma | QR'ın sunumu → hattın serbest kalması | Cihaz telemetrisi veya izinli saha gözlemi. Gölge kipinde yalnız eski sistem fiziksel olarak ölçülür |
| Edge yanıtı | İsteğin Edge'e gelişi → kalıcı kararın yanıt kanalına teslimi | Kuyruk, karar ve kalıcı yazma dahil. Okuyucu ve mekanik süre hariç |
| Çekirdek | Kurala girdi verilmesi → önerilen sonuç | Sadece hesaplama. Bellek araması ve kalıcı yazma ayrıca izlenir |
| Geçiş tamamlama | İzin → doğrulanmış dönüş | Yalnız ilişkili sensör bulunan hatlar |
| Liste yayılımı | Bulut kabulü → ilgili Edge'de etkinleşme | Hedef bazında, kesinti aralıkları görünür |
| Senkron gecikmesi | Edge'de kalıcı olay → bulutta kabul ve rapora işlenme | Saat güveni ve eksik sıra ayrıca |
| Kullanılabilirlik | Planlanan çalışma süresi → yetkili karar verilebilen süre | Hat ve karar alanı bazında, kısmi kesintilerle birlikte |

Her koşuda cihaz, işletim sistemi, uygulama sürümü, disk, liste boyu, hat sayısı, eş zamanlı yük, ağ profili, test süresi, örnek sayısı, hata ve süre aşımı raporlanır. p95 ölçümlerin yüzde 95'inin altında kaldığı süreyi, p99 yüzde 99'unu gösterir. Başarısız istekler sessizce örneklemden çıkarılmaz. Ayrı cihaz saatleri eşleşmiyorsa tek yönlü süre tahmin edilmez.

### 16.3 İlk deney hedefleri

| Deney | Başlangıç hedefi | Başarısızlıkta incelenecek konu |
|---|---|---|
| Edge hizmeti | Belirlenen referans yükte p95 ≤ 25 ms, p99 ≤ 50 ms | Kuyruk, dayanıklı yazma, gereksiz işlem, disk ve sürücü |
| Yapay yük | Saniyede 100 karar isteğine kadar basamaklı yük | İlk doygunluk, hata oranı, kuyruk artışı ve toparlanma |
| Kesinti | En az 30 dakika WAN kesintili saha provası, laboratuvarda 24 saat çevrimdışı çalışma | Kuyruk, sertifika, saat, iptal yaşı, disk ve yeniden bağlanma |
| Uzun çalışma | 72 saat laboratuvar dayanıklılığı | Bellek artışı, dosya büyümesi, kilit ve bağlantı sızıntısı |
| Yeniden açılma | 10.000 biletle hazır olma süresini saniye cinsinden ölç | Dizin oluşturma, kalan olaylar ve geçersiz rezervasyonlar |
| İleri donanım | Bağımsız ESP32 kararı gerekirse yalnız kural hesabında 10 ms altı araştırma hedefi | Gerçek kartta bellek, kriptografi ve kalıcı yazma ayrı ölçülür |

Bunlar deney hedefleridir. Gerçek cihaz daha kısa bir yanıt süresi gerektiriyorsa kabul sınırı o cihaza göre değişir. Her hedef aynı anda sağlanmış veya müşteriye taahhüt edilmiş sayılmaz.

### 16.4 İlk 30 dakikada müşteri değeri

Her dakika gelen, kuyruğa katılan, tamamlanan, bekleyen, vazgeçen, elle yönlendirilen kişi sayısı ve açık hatlar kaydedilir. Kayıt, baskı ve turnike kuyrukları ayrılır. Benzer yoğunluk, hat sayısı ve ziyaretçi profiliyle karşılaştırma yapılır. Bekleme örnekleminin nasıl seçildiği açıklanır. Kişisel görüntü toplamadan yapılabilen sayımlara öncelik verilir.

**Başarı formu** başlangıç beklemesini, hedeflenen değişimi, kabul edilebilir hata ve yanlış ret sınırını, süre aşımını, kayıp kayıt toleransını, izin verilen kurtarma süresini ve onaylayan müşteri temsilcisini içerir. Ortak eşikler saha verisi geldikten sonra, deney başlamadan önce belirlenir.

## 17 Test ve simülasyon

### 17.1 Mac'te donanımsız çalışma

İlk akış mevcut Mac üzerinde ek donanım almadan kurulabilir. Cloud, PostgreSQL, yerel Edge ve web paneli ayrı çalışma birimleri olur. Test projesi aynı C# çekirdeğini kullanan gerçek Edge sürecine sanal cihaz istekleri üretir. Beklenen sonuçlar önceden belirlenmiş örneklerden gelir. Aynı motorun ikinci defa hesapladığı sonuç tek başına doğruluk ölçütü olamaz.

| Kademe | Düzenek | Öğrenilecek konu |
|---|---|---|
| 1 | Bir giriş ve bir çıkış | İlk bilet, tekrar, çıkış, yeniden giriş |
| 2 | Dört giriş ve iki çıkış, tek sanal panel | Kanal ayrımı, eş zamanlı istekler, geciken sensör |
| 3 | 20 ayrı sanal cihaz veya temsil edilen hat | Eş zamanlılık, süre, liste değişimi ve ağ hatası |
| 4 | 19 sanal ve 1 gerçek, ardından 18 ve 2, sonra 16 ve 4 | Aynı protokolde gerçek cihaz ve simülasyon davranışı |
| 5 | İzinli gerçek okuyucu, kontrolör ve turnike | Ekran, gerçek optik okuma, komut ve mekanik hareket |

Sanal kapılar bağımsız cihaz kimliği, kanal, sıra, yön, zaman aşımı ve hata profiline sahiptir. Test senaryoları tekrarlanabilir başlangıç verisiyle çalışır. Gerektiğinde ayrı süreçler kapatılıp açılır. Yirmi sanal kapı için yirmi sanal makine gerekmez.

### 17.2 Aynı ağda gerçek ve sanal cihaz

Mac ve gerçek test kartı izinli yerel ağa bağlanır. Gerçek kart Mac'teki test Edge'ine yerel hizmet adı veya erişilebilir LAN adresiyle ulaşır. Her sanal cihazın kimliği farklıdır. Aynı Mac adresini paylaşmaları mümkündür. Gelen bağlantı bekleyen simülatörler gerekirse ayrı dinleme portlarına sahip olur. Gerçek cihazın kendi yerel adresi ve test kimliği bulunur.

Mac'teki test denetleyicisi hangi kapının ne zaman okuyacağını, hangi yanıtın kaybolacağını ve bağlantının ne zaman döneceğini yönetir. Yerel döngü üzerinden geçen trafikte gerçek Wi-Fi paraziti, radyo gecikmesi, kartın güç davranışı ve bellek baskısı ölçülmüş olmaz. Ağ kesintisi için WAN ile salon bağlantısı ayrı ayrı sınanır.

İlk dağıtık tasarımda Mac için derlenen ortak C++ çekirdeğinin 20 ayrı süreçte UDP ve MQTT ile konuşması ve Go'nun senaryoları yönetmesi ele alınmıştı. Bu, gelecekte gerçek bağımsız kart mimarisi seçilirse tekrar değerlendirilecek bir deneydir. İlk C# simülasyonu kapı protokolünü ve karar akışını sınar. ESP32 işlemcisini taklit ettiği iddia edilmez.

### 17.3 Asgari doğrulama matrisi

| Kimlik | Deney | Kabul kanıtı |
|---|---|---|
| T01 | 00042, 42, harfli, uzun ve bozuk QR | Kimlikler karışmaz, bozuk giriş anlaşılır sonuç üretir |
| T02 | Aynı QR iki firmada veya iki etkinlikte | Doğru kapsam dışında erişim ve veri sızıntısı yok |
| T03 | Aynı bilet G1 ve G2'de eş zamanlı | Engelleme modunda en çok bir etkin izin |
| T04 | Aynı mesaj tekrarı ve yeni okutma | Teknik tekrar ile iş denemesi ayrı sayılır |
| T05 | İzin kaydedildi, yanıt kayboldu | Kontrolsüz yeniden açma yok. Durum bilinmiyorsa işaretli |
| T06 | Sensör yok, eksik, geç, çift veya ilişkisiz | Tahmin ve doğrulanmış geçiş birbirine karışmaz |
| T07 | Tanınmayan bilet veya çalışmayan Edge ile çıkış | Uygulama çıkışı kısıtlayamaz. Mekânın bağımsız düzeni doğrulanır |
| T08 | Giriş, kimlikli çıkış ve yeniden giriş | Aynı bilet iki geçiş, tekil bilet bir |
| T09 | Kod yenileme ve eski kodu tekrar okutma | Eski bağ geçersiz, biletin önceki durumu korunmuş |
| T10 | Saat geri kayması, gece yarısı, geçerlilik sınırı | Belirlenmiş gün ve belirsizlik politikası uygulanır |
| T11 | Kiosk kaydı, yanıt kaybı, yeniden baskı | Tek bilet, aynı işlem kimliği ve diğer kapıda geçerlilik |
| T12 | Eksik fark, bozuk paket, eski liste | Çalışan sürüm korunur, eksik değişiklikler tamamlanır |
| T13 | Kiosk kaydı sırasında tam liste değişimi | Yerel ek, iptal ve içeride durumu kaybolmaz |
| T14 | Olay tekrarı, eksik sıra ve kısmi kabul | Doğru tekilleştirme, eksik aralık işaretli, onaysız silme yok |
| T15 | WAN kapalıyken bulut iptali | Geç iptal aralığı raporlanır. Yeni sürümle sonraki giriş reddedilir |
| T16 | Sadece bir salonun bağlantısı kesildi | Yeni bağımsız karar sahibi yok, diğer salonda hizmet sürüyor |
| T17 | Karar kaydından önce, kayıttan sonra, dönüşten sonra güç kaybı | Her noktada yeniden açılış, kayıp ve belirsizlik ayrı kaydedilmiş |
| T18 | Disk doldu, yazma yavaşladı veya erişim yok | Kalıcılaşmayan giriş izni yok. Sınırlı bekleme ve alarm var |
| T19 | İnternet ve ana kutu kayıp, yedek devri, eski kutu geri geldi | Tek yetkili dönem, kayıp aralığı görünür, eski olaylar çift sayılmıyor |
| T20 | Edge kapalıyken eski işletmeci yoluna dönüş | Eski sistemin gerçek kabul ve reddi gösterilmiş |
| T21 | Yetkisiz kaynak, yanlış etkinlik, süresi bitmiş cihaz kimliği | İşlem kapsam dışına çıkamıyor |
| T22 | İmzalı profil var ise yanlış anahtar, hedef, süre ve içerik | Değiştirilmiş veya kapsam dışı kod kabul edilmiyor |
| T23 | Gölge kararlar, bağlantı kaybı ve yavaş simülatör | Mevcut sistem etkilenmiyor, fiziksel komut ve üretim değişikliği sıfır |
| T24 | Rapor, dışa aktarım, canlı bağlantı ve yedek izolasyonu | Diğer firmaya ait veri görünmüyor |
| T25 | Kapanış, kontrollü silme ve kutunun başka firmaya atanması | Eski erişim ve gereksiz veri kalmamış |

### 17.4 Birleştirilmiş prova

| An | İşlem | Beklenen kayıt |
|---|---|---|
| Açılış öncesi | 10.000 sentetik bilet yükle ve altı hattı doğrula | Sürüm, sayım, yetki ve saat onayı |
| 0. dakika | G1 giriş ve Ç1 çıkış denemesi | Doğru durum ve gerekçeler |
| 5. dakika | Deney ortamında WAN'ı kes | Yerelde hizmet, merkezde bağlantı uyarısı |
| 8. dakika | Kiosktan kayıt oluştur, yanıt kaybını taklit et, yeniden dene | Tek yeni bilet |
| 10. dakika | Yeni bileti G3'te kullan, G2'de tekrar dene | Seçilen tekrar giriş kuralı |
| 15. dakika | Test bulutunda başka bileti iptal et | Sahada eski sürüm bilgisi açık |
| 20. dakika | Bir salonun bağlantısını kes ve geri getir | Yalnız ilgili alan sınırlı, ikinci yetki yok |
| 35. dakika | WAN'ı geri getir, ilk kabul yanıtını kaybettir | Kuyruk tekrar gider, iş kayıtları tekilleşir |
| Kapanış | Kaynak ve hedef kimlikleri, net durum, sıra ve iptalleri karşılaştır | Fark listesi, nedenler ve kabul kararı |

Bu zaman çizelgesi laboratuvar içindir. Gölge pilotta mevcut üretim bağlantısı kesilmez.

## 18 Sürüm planı

Sürüm numaraları öğrenme ve kabul noktalarını gösterir. Bulut, Edge, test ve panelin küçük parçaları ilk haftalardan birlikte geliştirilir. İhtiyaç görülen her katmanı tamamen bitirip bir sonraki katmana geçme zorunluluğu yoktur.

### 18.1 İlk uçtan uca demo

**Akış** Excel veya CSV yükle → bulutta sürüm oluştur → Edge'de etkinleştir → sanal kapıda okut → yerel ve uzak ekranı karşılaştır → interneti kes → kiosktan bilet ver → başka kapıda kullan → çık ve tekrar gir → interneti getir → raporları uzlaştır.

İki kapıyla başlayan demoda yalnız gerekli kimlikler, bir etkinlik, bir dosya kaynağı, asgari kurallar ve tek ekran bulunur. İlk demoyu 2–3 haftada göstermek bir planlama hedefidir. Gerçekçi takvim ekip kapasitesi, tedarikçi erişimi ve test sonucuyla belirlenir. Önceki 40–70 veya 43–77 iş günü gibi kaba toplamlar teslim sözü olarak kullanılmaz.

### 18.2 Kilometre taşları

| Sürüm | Somut iş | Aşamanın tamamlandığını ne gösterir? |
|---|---|---|
| V0.1 | Saha keşfi, ilk veri ve olay sözlüğü, iki kapılı demo akışının başlangıcı | Riskli varsayımlar, görüşme kanıtı veya erişim engeli, test verileri ve başlangıç ölçüm planı hazır |
| **V0.2** | **İlk gerçek okuyucu masa testi**, izole gösterge veya röle, temel C# kararları, sanal giriş ve çıkış | Telefon ve kâğıttan okunan tam içerik, geçerli ve geçersiz sonuç, tekrar davranışı ve ölçü. Cihaz bulunmadıysa fiziksel hedef açık kalır |
| V0.3 | Edge kalıcılığı, yerel kiosk kaydı, yeniden başlama ve altı hat | WAN kesikken bilet üretimi, geçiş, çıkış ve elektrik kaybı sonrası tutarlılık |
| V0.4 | Bulut senkronu, tam liste, farklar, olay tekrarı, izolasyon, en az bir gerçek sağlayıcı örneği | Kayıp onay, geç iptal ve tam listeyle yerel eklerin uzlaşması |
| **V0.5** | **Küçük etkinlikte gölge pilot**, asgari panel ve kayıt masası, üretici onaylı gözlem | Eski sistem tek yetkili kalmış, eşleşme kapsamı ve açıklanan karar farkları raporlanmış |
| V0.6 | Gölge bulgularını düzelt, koşullar sağlanırsa 2–4 kapıda sınırlı canlı pilot | Yetkilendirilmiş geçiş, gerçek açılma süresi, kesinti ve geri dönüş kanıtı. Koşullar eksikse gölge tekrarlanır |
| V0.7 | Kurtarma ve kurulum süreçlerini farklı saha koşullarında tekrarla | İkinci kurulumda bağımsız operatör devralma ve geri dönüş yapabiliyor |
| V0.8 | Yük, uzun süreli çalışma, güvenlik ve sürüm uyumu testlerini genişlet | Desteklenen yük ve cihaz sınırları kayıtlı, kritik kusurlar çözülmüş |
| V0.9 | Ticari prova, destek paketi, müşteri kabulü ve yeniden kurulum | İlk saha temasından edinilen öğrenmeler başka etkinlikte tekrarlanabiliyor |
| V1.0 | Belgeli üretim paketi, uyumluluk listesi, işletim kılavuzu, eğitim ve teklif | Sınırları, ölçüleri ve sorumluları belirli ücretli hizmet sunulabilir |
| V2 ve sonrası | Gerçek talebe göre çoklu Edge, yeni adaptörler, mobil, gelişmiş analitik, özel kart veya otomatik devralma | Her yatırım için bağımsız müşteri gerekçesi ve test planı |

**Ön koşullar sürüm numarasından önce gelir.** İlk gerçek veriden önce kimlik ve mahremiyet, ilk fiziksel yetkiden önce çıkış düzeni, kesinti, soğuk yedek, eski sisteme dönüş ve temel güvenlik sınanır. V0.7 ve V0.8 bunların daha kapsamlı tekrarlarıdır. Gerçek turnike kiralama veya ödünç alma fırsatı V0.2'de doğarsa mekanik test erkene alınır.

### 18.3 İlk masa testi

Önce tedarikçiden ödünç okuyucu veya demo istenir. Gerekirse tek okuyucu, uygun arayüz ve izole test göstergesiyle başlanır. Yaklaşık 3.000 TL görüşmede geçen bütçe zarfıdır. ESP32 veya iki kart gerekmeyebilir. Telefon ekranında normal ve düşük parlaklık, basılı QR, uzun kod, başında sıfır, Türkçe klavye, hızlı tekrar, bağlantı kopması ve yeniden bağlanma gözlenir.

Masa testinin çıktısı okunan gerçek metin, okuma süresi ölçülebiliyorsa dağılımı, bağlantı türü, çift okuma davranışı ve izin göstergesidir. Bu test gerçek kontrol panelinin dış kararı kabul ettiğini veya turnikenin mekanik olarak açıldığını kanıtlamaz. İkinci fiziksel kanıt üreticiye ait panel veya çalışan turnikeyle alınır.

## 19 Pilot dosyası

### 19.1 V0.5 gölge pilot tasarımı

**Amaç** mevcut kararlarla yerel motorun kararlarını aynı gerçek akışta karşılaştırmak, donanım uyumunu görmek ve veri kayıplarını bulmaktır. Eski sistem fiziksel kararı vermeye devam eder. Gölge çalışma operasyon riskini düşürür. Veri mahremiyeti, üretim yükü ve hatalı bağlantı riskleri yine yönetilir.

1. Organizatör, kayıt firması, turnike işletmecisi ve BT ekibi kapsamı onaylar. Seçilen hat, zaman aralığı, alınacak alanlar, paylaşım yöntemi ve saklama süresi belirlenir.
2. Üreticinin desteklediği kopya akışı, salt okunur olay çıkışı veya izinli dışa aktarım kullanılır. Gölge hizmeti mevcut isteğin cevap beklediği yola konmaz. Kopyalama yavaşlarsa üretim işlemi beklemez. Kaçan kopyaların sayısı ölçülür.
3. Gölge cihaz hesabına fiziksel komut, bilet değiştirme, üretim kiosk kaydı veya müşteri webhook'u gönderme yetkisi tanınmaz. Mümkünse fiziksel komut kanalı hiç bağlanmaz. Ayrı veri alanı ve görünür gölge etiketi kullanılır.
4. Başlangıç bilet listesi, iptal bilgisi, gün, kapı eşlemesi ve varsa önceki içeride durumunun hangi zamana ait olduğu kaydedilir. Eksik başlangıç bilgisi olan biletler işaretlenir. Yalnız bir hattı gözlemek diğer kapı hareketlerini görünmez kılabilir.
5. Aynı deneme tercihen ortak işlem kimliğiyle eşleştirilir. Bu yoksa kısıtlı bilet referansı, hat, yön ve zaman aralığı yardımcı olur. Birden çok aday varsa kayıt eşleşmemiş kalır.
6. İki karşılaştırma yapılabilir. Birincisinde aynı kurallar ve aynı bilinen durumla entegrasyon farkı aranır. İkincisinde önerilen yeni politika uygulanarak ticari etkisi ölçülür. Politika farkı yazılım hatasıyla karıştırılmaz.
7. Gölge motor kendi verdiği izni gerçek geçiş saymaz. Mümkünse eski sistemde gerçekleşen hareketlerle gözlenen durum güncellenir. Alternatif politika simülasyonunun varsayımsal durumları ayrı tutulur.
8. Gölge kiosk deneyi ayrılmış test biletleriyle yürür. Bu QR'lar ziyaretçiye gerçek giriş bileti olarak dağıtılmaz. İnternet kesintisi deneyi yalnız test ortamında veya üretimden ayrılmış bağlantıda yapılır.
9. Sonuçta kapsam, eşleşmeyenler, gerekçeler, zamanlar ve açık riskler raporlanır. Yalnız işlem sonrası dışa aktarım varsa çalışma **geriye dönük tekrar** olarak adlandırılır. Anlık karar veya mekanik hız kanıtı sayılmaz.

### 19.2 Karar farkı raporu

| Eski karar | Bizim karar | İncelenecek konu |
|---|---|---|
| Kabul | Kabul | Aynı kapsam ve politikada uyum. Fiziksel geçiş ayrıca doğrulanır |
| Kabul | Ret | Yanlış ret adayı, eksik bilet, geç iptal, farklı gün, yön veya içeride durumu |
| Ret | Kabul | Yanlış kabul adayı, yetki, iptal, eski liste veya eski sistemin farklı kuralı |
| Ret | Ret | Aynı gerekçeyle mi reddedildiği |
| Bilinmiyor | Herhangi | Kaybolan olay, gözlenemeyen karar veya eşleme açığı |
| Herhangi | Sonuç yok | Bizim işlem zaman aşımımız, kapsam veya veri hatası |

**Raporlama.** Eşleşme oranı, güvenle eşleştirilmiş kayıt sayısının kapsamdaki eski sistem denemelerine oranıdır. Karar uyumu, karşılaştırılabilir eşleşmeler içindeki aynı karar oranıdır. Eksik kayıtlar ayrıca verilir. Mevcut sistem her durumda doğru kabul edilmez. Anlaşmazlık yetkili kural ve kaynak kanıtıyla incelenir.

Örnek olarak eski sistemde 1.000 deneme varken 960'ı eşleşir ve bunların 950'si uyumlu çıkarsa kapsam yüzde 96, karar uyumu yaklaşık yüzde 98,96 olur. On karar farkı ve 40 eşleşmeyen kayıt ayrı araştırılır. Bu sayılar deney sonucu değildir.

**Durdurma koşulları.** Gölge hizmetinin üretim beklemesini artırması, canlı kanala komut üretmesi, kapsam dışı veri alması, cihaz kararsızlığı veya bağımsız çıkış düzeninin etkilenmesi halinde gözlem durdurulur. Eski çalışma yolunun etkilenmediği işletmeciyle doğrulanır.

### 19.3 Canlı pilot öncesi kontrol listesi

| Kontrol | Kanıt | Sorumlu rol | Başlangıç durumu |
|---|---|---|---|
| Cihaz uyumu | Model, sürüm, onaylı bağlantı ve gerçek kabul/ret kaydı | Üretici ve entegrasyon sorumlusu | Açık |
| Hatlar ve karar kapsamı | Kanal haritası ve aynı hak için tek sahip | Saha sorumlusu | Açık |
| Gölge sonuçları | Kritik farklar çözüldü, kalanlar açıkça kabul edildi | Ürün ve organizatör | Açık |
| Ağ | Her salondan ve masadan WAN kapalı çalışma kanıtı | Mekân BT | Açık |
| Kiosk | İnternetsiz yeni kayıt, tekrar ve başka kapıda geçiş | Kayıt firması | Açık |
| Çıkış | Bağımsız işletim ve kaçış düzeninin onayı | Yetkili mekân işletmecisi | Açık |
| Güvenlik ve KVKK | Yetki, kayıt kapsamı, saklama ve imha onayı | Yetkili veri ve teknik sorumlular | Açık |
| Güç ve kurtarma | UPS, bağımsız yedek, ana kutu kaybı ve devralma testi | Saha ve teknik ekip | Açık |
| Eski yola dönüş | Edge olmadan geri dönüş ve çift kesinti planı | Eski sistem işletmecisi | Açık |
| Başarı ve durdurma | Ölçüler, sınırlar, müdahale ve telefon zinciri | Organizatör ve saha lideri | Açık |

Gerekli kontrol açık kaldığında ilgili canlı kapsam açılmaz. Gölge çalışmanın ön koşulları ayrıca değerlendirilir. Hiçbir satır bu belge hazırlanmış olduğu için tamamlanmış sayılmaz.

### 19.4 Etkinliğin işletilmesi

**Ön hazırlık.** Etkinlik dosyasına müşteri, adres, saat dilimi, takvim, kaynaklar, yetkililer, saha şeması, sürümler, cihaz seri envanterinin güvenli konumu, ağ ve enerji izinleri, uyumluluk sınırları ve kontrollü değişiklik zamanı eklenir. Gerçek anahtar ve şifreler bu dosyada tutulmaz.

**Açılıştan önce.** Test biletiyle her hat için doğru yön, kabul, ret ve varsa sensör kontrol edilir. Son liste ve iptal sürümü, yedek zamanı, saat, disk, bağlı kiosk, yerel ekran ve geri dönüş sorumlusu doğrulanır. Deneme verileri gerçek rapordan ayrılır.

**Açılışta.** Hat görevlisi fiziksel akışı ve ziyaretçi sorununu, teknik nöbetçi gecikme ve hata sinyallerini, kayıt sorumlusu yeni biletleri izler. İlk 30 dakika ölçümü uygulanır. Sorunlu hat ayrılırken kalan hatların yükü değerlendirilir.

**Kritik olayda.** Yanlış kapı açılması, tekrarlanan yetkisiz izin, açıklanamayan veri kaybı, çift karar sahibi, izolasyon ihlali veya çıkışa etki halinde sorumlu kişi ilgili yeni karar yolunu durdurur. Önceden onaylanmış işletme planı uygulanır. Zaman, etki, alınan karar ve doğrulama kaydedilir.

**Kapanışta.** Yeni giriş kapatılırken çıkış düzeni korunur. Kuyruk boşluğu, eksik sıra, kiosk ve iptal farkları, belirsiz hareketler ve manuel kayıtlar karşılaştırılır. Rapor, kesinti özeti, uyumluluk notu ve kabul tutanağı hazırlanır. Veriler saklama planına göre temizlenir. Sonraki etkinlik yeni kimlik ve doğrulanmış yapılandırmayla başlar. Kutunun her fuarda yeniden elle kurulması hedeflenmez.

## 20 Maliyet ve gelir

### 20.1 Kaç kart, kaç okuyucu, kaç röle?

Satın alma listesi fiziksel gövde sayısından türetilmez. Önce bağımsız okuma noktaları, komut kanalları, mevcut donanım ve desteklenen arayüz sayılır.

| Kurulum | Yeni kart | Yeni okuyucu | Yeni röle veya komut kanalı |
|---|---|---|---|
| Altı mevcut hat, desteklenen ortak karar uygulaması | 0 hat kartı, gerekirse tek Edge | 0 olabilir | 0 olabilir |
| Yirmi mevcut hat, desteklenen ağ istemcileri | 0 hat kartı, yetkili Edge | 0 olabilir | 0 olabilir |
| Yirmi mevcut okuyucu, özel hat adaptörü gerekli | Tasarıma göre hat başına veya gruplu | Veri uygunsa 0 | Kontrolörün desteklediği kanala göre |
| Altı tek yönlü hat, tamamen özel örnek | Hat başına modelde 6 | 6 | Hat başına bir komut varsayımıyla 6 |
| Yirmi tek yönlü hat, tamamen özel örnek | Hat başına modelde 20 | 20 | Tek komutlu modelde 20 |
| Yirmi çift yönlü gövde, iki tarafta bağımsız QR | Port ve yön desteğine göre | Mevcut okuyucu yoksa 40 okuma noktası | Panel ve yön kontrolüne göre belirlenir |

Çıkışta mevcut QR noktası bulunmuyorsa kimlikli tekrar giriş kontrolünün donanım maliyeti yükselir. Müşteri kesin içeride bilgisi istemiyorsa uyarı modu, anonim sayım veya mevcut altyapıya uygun sınırlı rapor tercih edilebilir.

### 20.2 Konuşmadaki maliyet varsayımları

Bunlar geçmiş planlama sayılarının aritmetik karşılığıdır. Güncel fiyat, tedarikçi teklifi veya tüm saha maliyeti değildir. Örnek kart 480 TL, okuyucu 1.839 TL, röle 61 TL, küçük parçalar için örnek ek pay 300 TL alınmıştır.

| Seçenek | Hesap | Örnek toplam |
|---|---|---|
| Mac'te yazılım deneyi | Mevcut bilgisayar ve yerel araçlar | 0 TL ek cihaz harcaması |
| Tek özel hat | 480 + 1.839 + 61 | 2.380 TL |
| Altı özel hat | 6 × 2.380 | 14.280 TL |
| Yirmi özel hat | 20 × 2.380 | 47.600 TL |
| Mevcut okuyucuyla kart ve röle | 480 + 61 | Hat başına 541 TL |
| Altı mevcut okuyuculu örnek | 6 × 541 | 3.246 TL |
| Yirmi mevcut okuyuculu örnek | 20 × 541 | 10.820 TL |
| İki kart, bir okuyucu, iki röle ve küçük parçalar | 960 + 1.839 + 122 + 300 | 3.221 TL |
| Aynı iki kartlı örnekte telefonla test girişi | 960 + 122 + 300 | 1.382 TL |

İlk sohbetlerdeki yaklaşık 1.500 TL masa seti ile yaklaşık 3.000 TL okuyuculu deneme farklı varsayımlara dayanıyor. Telefonla veri girişi, fiziksel QR okuyucunun performansını sınamaz. Uygun API varsa bütün özel hat maliyeti ortadan kalkabilir. Yine de saha hizmetinin toplam maliyeti sıfırlanmaz.

**Teklif kalemleri.** Ana ve yedek bilgisayar, uygun depolama, güç, ağ anahtarı, kablo, köprü, yönlendirici ve SIM, UPS, muhafaza, montaj, taşıma, teknik personel, bekleme, lisans, bulut, destek, yedek parça, dönüş ve vergiler ayrıca fiyatlanır. Kiralık ekipmanda etkinlik başına amortisman ve kayıp payı hesaplanır. Mevcut PC kullanımı, kiralama ve satın alma aynı kapsamda karşılaştırılır.

### 20.3 Para kazanma hipotezleri

| Model | Müşterinin satın aldığı | Önce doğrulanacak soru |
|---|---|---|
| Etkinlik başına kurulum ve işletme | Keşif, entegrasyon, saha doğrulaması ve kapanış raporu | Bekleme ve personel maliyetindeki değer kurulum bedelini karşılıyor mu? |
| Kapı ve gün bazlı hizmet | Kullanılan hat ve süreye göre destek | Farklı hat sayılarında hizmet maliyeti öngörülebiliyor mu? |
| Kiralama firmasıyla ortak çözüm | Mevcut filoya ek çevrimdışı kayıt ve geçiş hizmeti | Firma hangi entegrasyonu ve gelir paylaşımını destekliyor? |
| Lisans ve bakım | Tekrarlayan sahalarda standart kurulum ve güncelleme | Saha ekibi desteğimiz olmadan kurulum yapabiliyor mu? |
| İleri paket | Çoklu saha, özel kurtarma hedefi, ek entegrasyon veya analiz | Ek özellik için tekrarlanan ödeme isteği var mı? |

Örnek senaryoda 10.000 TL sabit kurulum, 20 hat için günlük 500 TL ve dört gün boyunca günlük 5.000 TL saha desteği toplam 70.000 TL brüt hizmet geliri oluşturur. Bu tamamen varsayımsal fiyatlandırmadır. Müşteri teklifi veya kâr tahmini değildir. Etkinlik katkısı hesaplanırken doğrudan personel, ulaşım, donanım kullanım payı, tedarikçi, altyapı ve destek giderleri düşülür. Sürekli geliştirme ve işletme giderleri ayrıca değerlendirilir.

**Satın alma sırası.** Mevcut kurulumun desteklediği yolu öğren → ödünç dene → en küçük masa setini doğrula → gerçek panelle uyumu ispat et → 2–4 kapılık pilotu maliyetlendir → tekrarlanabilir talep varsa filoya yatırım yap.

## 21 Karar günlüğü

| Karar | Bugünkü seçim | Gerekçe | Yeniden görüşme koşulu |
|---|---|---|---|
| K01 | Ana karar sahada | Geçiş sırasında WAN beklemesini kaldırmak | Üretici yalnız yerel panel kuralına izin veriyorsa rol değişir |
| K02 | Aynı hak için tek aktif sahip | Tekrar giriş ve kiosk tutarlılığı | Ağları birleştirilemeyen saha ve açık tutarlılık tercihi |
| K03 | C# ve .NET | Çekirdek, test, web ve saha uygulamasında ortak dil | Ölçülmüş platform engeli veya özel kart kararı |
| K04 | Modüler monolit | Küçük ekipte az dağıtım yükü ve belirgin veri sahipliği | Ayrı ölçek veya ekip ihtiyacı |
| K05 | RAM arama ve SQLite kalıcı yazma | Yerel hız ile elektrik kaybında izlenebilirlik | Gerçek cihazda dayanıklılık veya kuyruk sınırı |
| K06 | HTTPS ve SignalR | İki yönlü güvenilir aktarım ve hafif canlı bildirim | Yönetilecek bağımsız kart sayısında belirgin artış |
| K07 | ASP.NET Core ve arka plan hizmetleri | Gelen HTTP istekleri ve eşitleme aynı uygulamada | Üretici farklı barındırma gerektirirse adaptör ayrılır |
| K08 | Yerel hizmet paketi | Sahada kolay kurulum ve kurtarma | Müşteri yönetilen konteyner altyapısı sağlarsa |
| K09 | Sanal ve HTTP, ardından kanıtlı adaptör | Bilinmeyen üretici protokolünü tahmin etmemek | İlk gerçek cihaz örneği |
| K10 | Harici bilet ve yerel kiosk | Mevcut QR ile çevrimdışı yeni kaydı birlikte desteklemek | Edge'siz bilet üreten yetkili cihaz ihtiyacı |
| K11 | İlk pilotta tekrar giriş uyarısı | Eksik çıkış veya sensör verisi yanlış ret yaratabilir | Kimlikli çıkış ve güvenilir ilişkilendirme kanıtı |
| K12 | Soğuk yedek ve eski yola dönüş | Tek kutunun işletme riskini ölçmek ve azaltmak | Kabul edilen RTO ve RPO bu yöntemle karşılanamazsa |
| K13 | İlk müşteriler elle, izolasyon baştan | Firma ayrımı veri modeliyle birlikte kurulmalı | Müşteri sayısının kendi kendine kurulum ihtiyacı doğurması |
| K14 | V0.2 fiziksel deney, V0.5 gölge | Entegrasyon belirsizliğini erken azaltmak | Saha erişimi gecikirse kanıt açığı açık kalır |
| K15 | Akış önce, genişleme kanıtla | Erken çalışan demo ve kapsamlı mimariyi birlikte korumak | Yeni bir iş akışı mevcut sözleşmenin anlamını değiştirirse |

Yeni karar kaydında tarih, gerekçe, değerlendirilen seçenekler, hangi önceki kararın değiştiği, uyumluluk etkisi, gereken veri dönüşümü ve doğrulama sonucu yer alır. Özellikle bilet anlamı, olay biçimi, cihaz yanıtı, yetki dönemi veya imza profilindeki değişimler açık inceleme gerektirir.

## 22 Açık kararlar

| Öncelik | Bilinmeyen | Kanıt ve sahibi | Sonuca bağlı karar |
|---|---|---|---|
| P0 | Gecikme gerçekten nerede? | Organizatör ve teknik ekip, yoğun an zaman çizelgesi | Yerel karar, kayıt akışı veya fiziksel kapasite önceliği |
| P0 | Karar isteğini kim gönderiyor? | Üretici, etiket ve iki örnek işlem | Mevcut uygulama, panel, okuyucu veya ayrı cihaz |
| P0 | Dışarıdan karar kabul ediliyor mu? | Üretici destekli gerçek kabul ve ret | Anlık karar, liste aktarımı veya farklı pilot |
| P0 | Aynı LAN tüm kapılara ve kioska ulaşıyor mu? | Mekân BT, WAN kapalı salon testi | Tek Edge, onaylı saha ağı veya kapsam daraltma |
| P0 | Tam QR ve güvenilir çıkış geliyor mu? | Okuyucu ve saha ekibi, yön ve dönüş deneyi | İmza desteği, uyarı veya kesin tekrar engelleme |
| P0 | Kapıda kayıt hangi adımda internet istiyor? | Kayıt firması, çevrimdışı uçtan uca deney | Yerel API, görevli ekranı veya ileride bağımsız imza |
| P0 | Gölge gözlemi gerçekten etkisiz mi? | Mevcut işletmeci, komut yetkisi ve üretim yükü kanıtı | Gölge pilot veya yalnız geriye dönük karşılaştırma |
| P0 | Kesintide önceki yol ve soğuk yedek çalışıyor mu? | İşletmeci ve teknik sorumlu, devralma provası | Canlı onay veya gözlemde kalma |
| P0 | Bağımsız çıkış ve veri koşulları uygun mu? | Mekân ve veri sorumluları, yazılı kabul | Saha kapsamı ve canlıya geçiş |
| P1 | Kabul edilebilir liste yaşı, iptal ve çevrimdışı yetki süresi nedir? | Müşteri ve güvenlik sorumlusu | Eskime alarmı, süre aşımı ve görevli işlemi |
| P1 | Hangi başvuru kimliği kaynaklar arasında ortak? | Kayıt firması, örnek dosya ve API | Çakışma kuralı ve yenileme |
| P1 | Hangi yükte süre ve hata sınırı sağlanıyor? | Teknik ekip, tekrarlanabilir koşu | Referans cihaz ve desteklenen kapasite |
| P1 | Müşteri kim ve hangi iyileşmeye ödeme yapar? | Ürün sorumlusu, 3–5 görüşme ve pilot teklifi | Ticari paket ve saha yatırım kararı |
| P2 | Otomatik devralma, mobil, özel kart veya gelişmiş rapor gerekiyor mu? | Tekrarlanan saha ve satış kanıtı | İlgili modülün ayrıntılı tasarımını başlatma |

P0, ilgili saha veya canlı kararını engelleyen belirsizliktir. Donanımsız tasarım ve sentetik test hazırlığı devam edebilir. P1 ürün sınırlarını ve ticari teklifi şekillendirir. P2 gerçek müşteri sinyalini bekler.

### 22.1 Saha keşif formu

Her kurulum için aşağıdaki bilgi grupları tek dosyada tutulur. Bilinmeyen alan “bilinmiyor” olarak kaydedilir. Sonraki soru ve cevap sahibi belirtilir.

| Grup | Toplanacak bilgiler |
|---|---|
| Etkinlik ve iş | Tarih, şehir, katılımcı, pik dağılım, kayıt ve baskı oranı, açık hat, bekleme maliyeti, bütçe sahibi |
| Donanım | Gövde, okuyucu, panel, uygulama, sürüm, yönetim yetkisi, izinli fotoğraf veya föy |
| Arayüz | Tam QR, kanal, yön, protokol, ön karar, tekrar kimliği, zaman aşımı, geri bildirim ve iptal |
| Ağ | Salon haritası, yerel erişim, adres ve ad çözümü, kablo güzergâhı, izin, bağlantı maliyeti ve kurulum zamanı |
| Kayıt | Kiosk yetkisi, WAN bağımlılığı, yerel API, bilet biçimi, iptal ve yeniden baskı |
| İşletme | Görevli rolleri, bağımsız çıkış, enerji, yedek konumu, geri dönüş yolu, alarm ve iletişim zinciri |
| Kabul | Ölçümler, toleranslar, veri saklama ve imha, pilot tarihi, sorumlular ve karar kaydı |

## 23 Sözlük

| Terim | Bu belgede anlamı |
|---|---|
| Edge | Fuar alanındaki yerel karar hizmeti ve onu çalıştıran bilgisayar |
| Cloud | Merkezi yönetim, dağıtım ve raporlama uygulaması |
| WAN ve LAN | Dış bağlantı ve mekân içindeki yerel erişim. Biri kesilirken diğeri çalışabilir |
| Kontrol paneli | Fiziksel hatları yöneten üretici cihazı. Web yönetim ekranı ayrı bileşendir |
| Adaptör | Bir cihazın gerçek veri ve komut biçimini ortak geçiş anlamlarına çeviren katman |
| Anti-passback | İçeride görünen biletin yeniden girişini uyaran veya engelleyen politika |
| Rezervasyon | Aynı biletin ikinci izin almasını geçici olarak önleyen, belirli hatta bağlı açık geçiş hakkı |
| Yetki dönemi | Belirli bir karar sahibinin bir kapsamı yönettiği izlenebilir çalışma dönemi |
| Tam liste ve fark | Belirli sürümdeki bütün veri ve önceki sürümden itibaren değişiklikler |
| Outbox | İş kaydıyla aynı kalıcı işlemde üretilen ve yeniden gönderilebilen kuyruk |
| İdempotans | Aynı teknik isteğin tekrarıyla ikinci iş etkisinin oluşmaması |
| Gölge pilot | Eski yol yetkiliyken izole karşılaştırma yapılması |
| RTO ve RPO | Hedeflenen hizmete dönüş süresi ve kabul edilebilir veri kaybının zaman karşılığı |
| Soğuk yedek | Normalde karar vermeyen, devralmadan önce hazırlanıp doğrulanan ikinci bilgisayar |

## 24 Başlangıç çalışmaları

| Sıra | Çıktı | Tamamlanma ölçüsü |
|---|---|---|
| 1 | İki tedarikçi ve 3–5 müşteri için görüşme dosyası | Her görüşme için teknik yetkili, gerçek iş sorunu ve takip adımı kaydedilmiş |
| 2 | Altı hatlık varsayımsal çizim ve gerçek saha karşılaştırması | Hangi bileşenin sunucuya gittiği ve hangi iddianın kanıtsız kaldığı görünür |
| 3 | 4.000 ve 10.000 kişilik sentetik senaryo tasarımı | Çakışan, iptal edilmiş, yeni, geç gelen ve yeniden giriş yapan bilet örnekleri belirli |
| 4 | İlk çalışan uçtan uca akış | Bir bilet dosyadan kapıya ve geri rapora izlenebiliyor. İnternetsiz kayıt başka kapıda kullanılabiliyor |
| 5 | V0.2 masa kanıtı | En az bir gerçek okuyucu ile tam içerik ve tekrar davranışı ölçülmüş |
| 6 | Gölge karşılaştırma protokolü | Veri kapsamı, sıfır komut yetkisi, eşleştirme ve durdurma şartları onaylanmış |
| 7 | İlk canlı pilot kararı | Gölge raporu, üretici uyumu ve canlı ön koşul tablosu birlikte değerlendirilmiş |

Ekip büyüklüğü ve iş bölümü henüz kesinleşmedi. Önceki benzer projede çalışmış kişi bu girişimin ekibinde varsayılmıyor. Bir kişi birkaç sorumluluğu üstlenebilir. Mekân, kayıt sağlayıcısı ve üreticinin vermesi gereken onayların sahibi ayrıca belirlenir.

**İlk büyük yatırım kararı**, mevcut bir kurulumda gerçek karar yolunun bulunduğu, gecikmenin ölçüldüğü ve müşterinin çözüme değer verdiği gösterildikten sonra alınır. Bu belge tasarımın başlangıç kaydıdır. Gerçek test sonuçları, model uyumlulukları ve satış verileri geldikçe ilgili kararlar tarihli kanıtlarla güncellenir.

# Fuar geçiş sistemi · Mimari ve saha planı V0.1

**14 Aralık 2026 · Saha doğrulaması bekleyen tasarım**

İlk deneme 4 giriş, 2 çıkış ve tek bir yerel karar servisiyle yapılacak. 4.000 ve 10.000 kişilik iki sentetik veri kümesi kullanılacak. Bunlar planlama varsayımları. Henüz bir cihazla uyumluluk veya performans sonucu doğrulanmadı.

**İlk ticari soru** — Mevcut bilet ve turnike altyapısını koruyarak yoğun saatte ziyaretçinin beklemesini azaltabiliyor muyuz?

[TGS ve Setkart donanım araştırması](SAHA-DONANIM.md) üretici teyidi bekleyen model adaylarını, fotoğrafları ve firmalara özgü soruları içeriyor.

## 1. İlk iki hafta

Önce son etkinlikte kuyruğun nerede oluştuğunu öğrenelim. Sorun ekran parlaklığı, kayıt, yaka kartı baskısı veya fiziksel kapasiteyse yerel doğrulama tek başına yeterli olmayabilir.

| Zaman | Yapılacak iş | Karar için gereken kanıt |
|---|---|---|
| Gün 1–3 | İki kiralama firmasıyla teknik görüşme talep et. Ayrıca 3–5 potansiyel müşteriyle son etkinliklerini konuşmak üzere görüşme planla. | Gerçek iş akışı, yoğun saat, gecikme örneği, teknik yetkili, satın alma kararını veren kişi |
| Gün 4–7 | İzinli bir saha ziyareti veya tedarikçi demosu hedefle. Model etiketi, yazılım sürümü, bağlantı şeması ve kişisel veriden arındırılmış örnek mesaj iste. | Okuyucu, panel ve saha bilgisayarından hangisi cevap bekliyor? Kim ayar değiştirebiliyor? |
| Gün 8–14 | Ayrılmış test ortamında iki sahte biletle kabul, ret, zaman aşımı, internet kesintisi ve eski sisteme dönüşü gözle. | Kararı fiilen uygulayan cihaz, geri bildirim türü, tekrar davranışı, desteklenen geri dönüş yolu ve ölçülebilen süreler |

Görüşmeler ve demo henüz yapılmadı. Bu çalışmalar kod yazmadan başlayabilir. Saha erişimi gecikirse tedarikçiden çevrimiçi cihaz demosu ve örnek istek/yanıt alın. Yalnızca ürün fotoğrafıyla entegrasyon kararı vermeyin.

### İlk iki teknik görüşme adayı

| Firma | Neden görüşelim? | İletişim |
|---|---|---|
| [TGS Bilişim](https://turnikesistem.com/hizmetler/turnike-kiralama) | Okuyucu, geçiş yazılımı ve saha ekibini birlikte sağlıyor. Kararın nerede alındığını kendi kurulumunda gösterebilir. | [Şişli, Perpa](https://turnikesistem.com/iletisim) · 0538 370 34 69 · info@turnikesistem.com |
| [Setkart / Turnike Kirala](https://www.turnikekirala.com/) | Bilgisayar destekli QR turnikeleriyle yerinde kart basımını birlikte sunuyor. Kiosk ile giriş arasındaki akışı incelemek için uygun aday. | Gaziosmanpaşa · 0212 594 10 15 · info@setkart.com.tr |

**İlk mesaj taslağı**

> Merhaba, fuarlarda internet kesildiğinde mevcut QR biletlerle girişin sürmesi üzerine çalışıyoruz. Son etkinliklerinizdeki giriş sürecini anlamak için teknik ekibinizle 20 dakika görüşebilir miyiz? Uygunsa bir test cihazında örnek bir bilet okutulduğunda kararın hangi sistemden geldiğini ve yerel bir doğrulama servisine bağlanma seçeneklerini görmek isteriz. Gerçek ziyaretçi verisine ihtiyacımız yok.

### Görüşme sonunda doldurulacak kısa form

| Soru | Cevaba göre karar |
|---|---|
| Son yoğunluk ne zaman oldu? İlk 30 dakikada kaç kişi geldi, kaç hat açıktı, darboğaz hangi adımdı? | Yazılımın düzeltebileceği sorunu ve karşılaştırma ölçüsünü seç. |
| Okuyucu, panel, bilgisayar ve kayıt yazılımının modeli, sürümü ve işletmecisi kim? | Entegrasyon yetkisini ve hedef cihazı belirle. |
| QR içeriğinin tamamı mı, kısaltılmış kart numarası mı geliyor? Baştaki sıfırlar korunuyor mu? | Biletleri çakışma olmadan eşleştirebildiğini test et. |
| İstek açmadan önce mi, geçişten sonra mı geliyor? Hedef adres değişebiliyor mu? | Gerçek zamanlı karar, liste aktarımı ve yalnız raporlamayı ayır. |
| Kapı ve yön, işlem kimliği, zaman aşımı, tekrar sayısı ve aynı komutun ikinci kez işlenmesi nasıl yönetiliyor? | Adaptörün süre ve tekrar kurallarını yaz. |
| Sensör dönüşü belirli bir isteğe bağlanabiliyor mu? Çıkışta bilet okunuyor mu? | İçerideki sayısının ve tekrar giriş kontrolünün güven düzeyini seç. |
| Her salondan ve kiosktan yerel karar servisine internet kapalıyken erişilebiliyor mu? Salonlar ayrı ağlarda mı? Ağ iznini ve salonlar arası bağlantıyı kim sağlıyor? | Her nokta için mekânın BT ekibiyle yerel erişim testi yap. Aynı Wi-Fi adını veya internete çıkabilmeyi kanıt sayma. |
| Mekân kendi ağını açmıyorsa geçici kablo, switch veya noktadan noktaya Wi-Fi köprüsüne izin veriliyor mu? Güzergâh, elektrik, kurulum süresi, ücret ve sorumlu kim? | Önce izinli kablolu bağlantıyı, gerekirse köprüyü değerlendir. Bağlantı onaylanmazsa pilotu tek erişilebilir alana indir. |
| Kiosk internetsiz bilet üretebiliyor mu? Yerel API'ye erişebiliyor mu? | Çevrimdışı yeni kayıt için desteklenen yolu belirle. |
| Yedek kutunun yeri, yetkili operatörü, bağımsız yedeği ve adres geçişi hazır mı? Kaç dakika kesinti ve kaç kayıtlık belirsizlik kabul edilebilir? | Önceden süre ve veri kaybı sınırı belirle. Eski sisteme dönüşü ve soğuk yedeği ayrı ayrı prova et. |
| Eski ayarlar nasıl geri yükleniyor? Eski sistem yerel kayıtları içeri alabiliyor mu? | Kesintide kim devralacak, hangi kayıtlar eksik kalacak, prova et. |
| Pilot için maliyet, süre ve başarı şartını kim onaylıyor? | Bir sonraki somut adımı ve görüşme tarihini kaydet. |

### İlk entegrasyon kararı

1. **Okuyucu veya panel açmadan önce dış servisin cevabını bekliyorsa** o cihazla yerel karar denemesi yap. Gerçek protokolü belge ve örnek mesajla doğrula.
2. **Cihaz çevrimdışı listeyi kendi yönetiyorsa** liste güncelleme ve kayıt aktarımını dene. Kartın kendi kuralları ve kapılar arası tutarlılığı ölçülmeden merkezi tekrar giriş garantisi verme.
3. **Sadece geçmiş kayıtlarını veriyorsa** bu arayüzle açılma süresini değiştiremeyiz. Üreticinin desteklediği diğer yolları veya başka bir pilot ortağını araştır.

## 2. Mimari kararlar

**Bir etkinlikte aynı giriş hakkını paylaşan bütün kapılar için tek aktif karar sahibi.** İlk pilotta bu, bir yerel ağda çalışan tek Edge servisi. İki ayrı salon aynı bileti kabul ediyorsa ikisi de bu servise ulaşmalı. İlave kutular yalnızca bağlantı sağlayabilir. Bağlantı kopunca bağımsız ikinci bir karar sahibi oluşmaz. İki bağımsız ağda çevrimdışı ve kesin tekrar engelleme V0.1 kapsamı dışında.

**Ağ kabulü.** Aynı alt ağda olma şartı yok. Farklı salon ağları arasında mekânın izin verdiği yerel erişim yeterli. İlk provada interneti kapatıp her salondan ve kayıt masasından test bileti oluşturma, okutma ve yanıtı doğrula. Sonra yalnızca salon bağlantısının kaybını dene. Bağlantısız salonda görevli prosedürüne geç, çalışan salonda ana karar servisini koru. Yedek kutu salonlar arası ağ kopmasını gidermez.

| Parça | V0.1 sorumluluğu |
|---|---|
| Core | C# ile geçerlilik günleri, kapı grupları ve tekrar giriş kuralları. Veri tabanı ve cihaz bağımlılığı yok. |
| Edge | ASP.NET Core Minimal API, arka plan servisleri, bellekte bilet dizini, Microsoft.Data.Sqlite, yerel operatör görünümü. Tek kurulum paketi. Ubuntu'da systemd veya Windows hizmeti. |
| Cloud | ASP.NET Core ve PostgreSQL ile firma, etkinlik, bilet listesi, değişiklikler ve kayıt kabulü. İlk müşteriler elle açılır. |
| Panel | React ve TypeScript ile önce tek ekran. Yerelde Edge'e, uzakta Cloud'a bağlanır. Veri kaynağı ve güncellik görünür. |
| Tests | Simülatör, sahte cihaz, HTTP sözleşme testleri ve arıza senaryoları burada yaşar. Üretimde çalışmaz. |

Sahada Docker gerekmiyor. Geliştirmede ve bulutta isteğe bağlı. MQTT, Mosquitto, ESP32, üretici SDK'ları, seri port sürücüleri, abonelik sistemi ve bağımsız simülasyon ürünü ertelendi. ASP.NET Core içinde [arka plan servisleri](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/host/hosted-services?view=aspnetcore-10.0) çalışabilir.

**Bağlantı akışı** — Bulut → HTTPS ile sürümlü bilet listesi → Edge → desteklenen okuyucu veya panel. Geçiş kayıtları ters yönde onaylı partilerle gider. SignalR, değişiklik haberi ve ekrandaki canlı güncellemeler içindir. Yeniden bağlantıda ve belirli aralıklarla HTTPS üzerinden eksik sürümler tamamlanır. Bildirim kaybı kalıcı veri kaybına yol açmaz. Bulut çevrimdışı sahayı güncelmiş gibi göstermez.

**Örnek karar akışı** — Kapı 3, bilet kimliğiyle birlikte giriş isteğini Edge'e iletir. Edge, yalnızca o işleme bağlı yanıtı Kapı 3'e döndürür. Panel varsa fiziksel geçişi kapı, yön ve işlem kimliğiyle bildirir. Bu sırada bulutun cevabı beklenmez. Sanal örnekteki altı kapının gerçek sahada aynı panelde toplandığı varsayılmaz.

**Adaptör kapsamı** — Sanal adaptör ve deneme amaçlı HTTP adaptörü. Her biri yön, karar bekleme süresi, sabit istek kimliği, sensör onayı ve komut iptali desteğini bildirir. Ortak testler doğru kapı, geçersiz bilet, tekrar, zaman aşımı, gecikmiş sensör ve bağlantı kaybını kapsar. Başarılı test yalnızca tanımlı sözleşmeyi doğrular. Gerçek marka uyumluluğu için fiziksel deneme gerekir.

## 3. İlk çalışan demo

**Tek akış** — Excel veya CSV yükle → Edge listeyi indirip etkinleştirsin → sanal kapıda okut → yerel ekranda kararı gör → interneti kes → kiosktan yeni bilet oluştur → başka kapıda okut → interneti getir → bulut sayımlarını karşılaştır.

Önce bu akışı iki kapıda çalıştırıp altıya çıkaracağız. 2–3 hafta bir demo hedefi olabilir. Ekip kapasitesi ve cihaz erişimi bilinmeden teslim tarihi verilmeyecek.

1. **Liste aktarımı.** Bilet kimliğini metin olarak al. Baştaki sıfırları koru. Tekrarlı, eksik veya dönüşümde bozulmuş kimlikleri önizlemede bildir. Yeni listeyi tam doğrulamadan çalışan listeyi değiştirme.
2. **Geçiş kararı.** Edge bileti bellekte bulur. Aynı biletin giriş, iptal ve sensör olaylarını sıralar. İzin kesinleşmeden önce rezervasyon, karar ve gönderilecek olay aynı kısa SQLite işleminde kalıcı hale gelir. Yazma başarısızsa yeni giriş izni üretme, görevliye bildir. Buluta istek beklenmez.
3. **Kapıda kayıt kararı.** MVP'de yetkili kiosk veya görevli ekranı yerel HTTPS API üzerinden Edge'e başvurur. Veritabanına doğrudan erişim verilmez. Önceden atanmış etkinlik ve cihaz yetkisi internet olmadan doğrulanabilmeli. Edge, etkinlik ve kayıt isteği kimliğine göre tek bir rastgele bilet kimliği üretir. Bileti ve buluta gönderim kaydını aynı işlemde saklar, yerel dizine ekler, ardından QR'ı gösterir veya bastırır. İlk yanıt kaybolursa aynı istek aynı bileti döndürür. Başka kapı hemen doğrulayabilir. Bağlantı gelince bulut aynı kimliği kabul eder. Yeni liste yerel kayıtları ezmez.
4. **Ağ sınırı.** Bu akışta QR imzası gerekmiyor. Kayıt firmasının uygulaması yalnız bulutta çalışıyorsa saha işletmecisinin onayladığı yerel kayıt ekranı gerekir. Kiosk Edge'e de ulaşamıyorsa kaydı bağlı görevli masasına yönlendir. Bağlantısız kiosk için önceden yetkilendirilmiş imzalı bilet üretimi, ancak okuyucunun tam kodu ilettiği ve iptal riskinin kabul edildiği ayrı bir sürümde değerlendirilir. Edge'in tümden kaybında imza tek başına kapıya karar verdirmez.
5. **Senkronizasyon.** Her olayın benzersiz kimliği ve kalıcı yerel sıra numarası var. Bulut firma, cihaz ve olay kimliğinde tekrarı engeller. Edge ancak kalıcı kabul onayından sonra kaydı kuyruktan çıkarır. Bulut, olay zamanı ve son başarılı eşitleme zamanını ayrı gösterir.

Bellekten okuma süresi ile kalıcı karar süresi ayrı ölçülür. Güç kesintisi testlerinde başlangıç ayarı SQLite WAL ve FULL dayanıklılığıdır. Depolamanın gerçekten nasıl davrandığı cihaz üzerinde ölçülür. [SQLite dayanıklılık ayarları](https://www.sqlite.org/pragma.html)

## 4. Geçiş kuralları ve çıkış

Tekrar giriş kontrolü üç modda çalışır. Kapalı, uyarı ve engelleme. Engelleme ancak aynı biletin giriş ve çıkışını yeterince güvenilir biçimde belirleyebildiğimizde seçilir. İlk saha denemesi uyarı modunda başlar.

| Olay | Beklenen davranış |
|---|---|
| İki kapıda aynı anda giriş | Engelleme modunda tek aktif rezervasyon. Aynı isteğin tekrarı yeni geçiş hakkı doğurmaz. Fiziksel komut tekrarını önleme yeteneği ayrıca sınanır. |
| İzin var ve ilişkili dönüş sensörü geldi | Bir doğrulanmış geçiş kaydet. Tekrarlı sensör mesajı sayacı artırmaz. |
| Sensör hiç desteklenmiyor | İzin üzerinden tahmin üret. Fiziksel geçiş alanını boş bırak. Ekranda tahmini sayı göster. |
| Sensör destekleniyor ama cevap gelmedi | Durumu belirsiz olarak kaydet. Eksik sinyali gerçekleşmiş veya gerçekleşmemiş sayma. |
| Yan kapıda tekrar okutuldu | Eski izin iptal edildiği doğrulanmadan veya donanımın açık kalma süresi bitmeden ikinci izin verme. Sonuç belirsizse görevli incelemesine taşı. |
| Kimlikli çıkış | Doğrulama hatası çıkışı engellemez. Tutarsızlığı kaydet. Güvenilir sensör veya tahmin bilgisini koru. |
| QR'sız çıkış | Çıkışı engelleme. Kimseye rastgele çıkış yazma. Kişi bazlı kesin durum vaat etme, görevli düzeltmesini kaydet. |

**Tahliye** — Uygulama hiçbir çıkışı QR, ağ, sunucu veya bilet durumuna bağlamaz. Turnike kaçış kapısı olarak sayılamaz. Mekânın bağımsız kaçış düzeni ve yetkili işletmecinin onaylı acil durum prosedürü korunur. Yazılımdan toplu açma komutu tahliye güvencesi olarak kabul edilmez. [Binaların Yangından Korunması Hakkında Yönetmelik, madde 47](https://www.aile.gov.tr/eyhgm/mevzuat/ulusal-mevzuat/yonetmelikler/binalarin-yangindan-korunmasi-hakkinda-yonetmelik/)

## 5. Arıza, soğuk yedek ve eski sisteme dönüş

| Durum | Sahadaki davranış |
|---|---|
| Yalnızca internet kesik | Edge karar vermeyi sürdürür. İptaller ve yeni bulut kayıtları gecikebilir. Son liste sürümü ve yaşı görünür. |
| Edge uygulaması durdu | İşletim sistemi yeniden başlatır. Ayrı bir yerel gözlemci veya operatör cihazı erişimi kontrol eder. |
| Kutu tamamen kapandı | Bağımsız yerel izleyici ve bulut bağlantı kaybını bildirir. Bulut tek başına internet kesintisiyle cihaz kaybını ayıramaz. |
| Disk dolu, liste bozuk veya saat güvenilmez | Hazır durumunu kaldır. Yeni girişlerde operatör prosedürüne geç. Çıkış etkilenmez. |
| Edge açıldı | SQLite'tan liste, son durumlar, belirsiz rezervasyonlar, sıra numarası ve gönderilmemiş kayıtlar yüklenir. Kontroller tamamlanana kadar giriş servisi hazır sayılmaz. |

İlk alarm denemesi her 10 saniyede bir sağlık sinyali ve üç ardışık kayıpta bağlantı uyarısıdır. Bunlar sahada ayarlanacak değerler. Merkezden telefon bildirimi ve internet yokken yerel uyarı ayrı test edilir.

### V1 saha MVP'si için iki ayrı zorunlu prova

**A. Soğuk yedekle devralma**

1. Sahaya önceden kurulmuş ikinci kutu götür. Normalde kapalı kalır. Kendi cihaz kimliği, çevrimdışı kullanılabilen yetkisi ve uyumlu uygulama sürümü hazır olsun. Ana kutunun özel anahtarını kopyalama.
2. Kapılar açılmadan önce ve etkinlik boyunca kararlaştırılan aralıklarla ana kutudan bağımsız, internet olmadan erişilebilir, şifreli bir ortamda tutarlı yedek oluştur. Biletler, kiosk kayıtları, iptaller, içeride durumları, açık rezervasyonlar, gönderim kuyruğu ve son olay sırası birlikte korunur. SQLite için [çevrimiçi yedekleme](https://www.sqlite.org/backup.html) kullan. [WAL etkin bir sistemde](https://www.sqlite.org/wal.html) çalışan veritabanının yalnızca ana dosyasını kopyalama.
3. Ana kutu kaybedildiğinde yetkili operatör önce ana kutunun karar verme yolunu ayırır. Eski kutu açıldığında kendiliğinden yeniden yetki almamalı. Yedeği aç, doğrulanmış son kopyayı geri yükle. Kuyruktaki eski olayların kimliklerini koru. Yeni olaylar için ayrı çalışma dönemi kullan.
4. Kutu adresini veya yerel servis adını üreticinin desteklediği yöntemle devret. Son yedekten sonraki eksikleri varsa bağımsız kayıtlarla karşılaştır. Belirsiz biletleri görevliye ayır. Bir kabul, bir ret ve yeni kiosk kaydını doğrula. Hangi kutunun yetkili olduğunu kaydet.
5. Kesintiden ilk başarılı geçişe kadar süreyi ve geri getirilemeyen olay aralığını raporla. Denemede son yedekten sonra yeni bir bilet oluşturup internet yokken ana kutuyu kapat. Bu bilet kurtarılamıyorsa sessizce tekrar üretme. Soğuk yedek sıfır kesinti veya sıfır veri kaybı sağlamaz.

**B. Önceki işletmeci sistemine dönüş**

1. Pilot öncesi mevcut ayarları işletmeciyle kaydet. Eski yolun hangi bağlantılara ve kimliklere ihtiyaç duyduğunu doğrula. İlk testte mevcut sistem yetkili kalır, yeni servis yalnız karşılaştırma yapar.
2. Yetkili görevli eski yolu devralmadan önce yeni karar yolunu devreden çıkarır. Bir ağ kopması tek başına iki farklı sistemin aynı anda karar vermesine yol açmamalı.
3. Üreticinin desteklediği ayar veya işletmeci prosedürüyle eski sisteme dön. Test biletiyle bir kabul ve bir ret doğrula. Kutu yokken de bu adım uygulanabilmeli.
4. Eski sistem yalnızca buluttaysa eş zamanlı internet kesintisinde çalışmayabilir. Böyle bir durumda pilot için ayrıca onaylanmış görevli süreci gerekir. Doğrulanmamış otomatik geri dönüş satılmaz.
5. Geri dönüş aralığındaki kayıtları uzlaştır, içeride durumunu kontrol et, sonra yeni servisi tekrar yetkilendir. Uyuşmazlıklar çözülene kadar kesin tekrar engelleme iddiasında bulunma.

## 6. Veri, kimlik ve zaman

- **Cihaz kimliği.** Edge başına ayrı anahtar ve istemci sertifikası. Bulut mTLS ile cihazı doğrular, firma ve etkinlik yetkisini ayrıca denetler. Anahtar erişimi işletim sistemiyle sınırlandırılır. İptal ve yenileme provası yapılır. [Microsoft sertifika doğrulaması](https://learn.microsoft.com/en-us/aspnet/core/security/authentication/certauth?view=aspnetcore-10.0)
- **Bilet biçimi.** Harici biletlerde firmanın verdiği kimlik ve yerel izin listesi esas. Kiosk aynı Edge'e yazabiliyorsa rastgele, tahmin edilemeyen bir bilet kimliği yeterli. İmzalı QR tek başına iptali veya önceki geçişi kanıtlamaz.
- **Bağımsız imzalı bilet gerekirse.** JWS ve ES256 aday şema. Yalnız yetkili üreticide özel imza anahtarı, Edge'de önceden dağıtılmış açık anahtarlar. Anahtar kimliği, veren, etkinlik, bilet kimliği ve geçerlilik aralığı denetlenir. Kabul edilen algoritma sabittir. Okuyucunun tam metni ilettiği test edilmeden uygulanmaz. [RFC 7518](https://www.rfc-editor.org/rfc/rfc7518.html) ve [RFC 8725](https://www.rfc-editor.org/rfc/rfc8725.html)
- **Zaman.** Olay sırası kalıcı sayaçla, olay zamanı UTC ile, etkinlik günü mekânın saat dilimiyle, işlem süreleri monoton sayaçla yönetilir. Yeniden başlatmada işletim sistemi saati son güvenilir zamanla karşılaştırılır. Şüpheli sapmada zaman kısıtlı girişler görevliye yönlendirilir.
- **Veri ayrımı.** Müşteriler elle tanımlanır. Müşteri verilerinde firma kimliği, yetki kontrolü ve PostgreSQL satır düzeyi politikaları uygulanır. Uygulama rolü tablo sahibi olmaz ve politikaları aşma yetkisi almaz. İki müşteri arasında erişim testi yapılır. [PostgreSQL RLS](https://www.postgresql.org/docs/current/ddl-rowsecurity.html)
- **Sade kayıt modeli.** Etkinlik için Exhibition, geçiş olayı için Passage kullan. Deneme ile karar tek kayıtta tutulabilir. Fiziksel geçiş ayrı ilişkilendirilir. Edge kalıcı durumu ve kuyruğu tutar, bulut son bilinen görünümü üretir. Kritik görevli düzeltmelerinin kim, ne zaman, neden bilgisi korunur.
- **Kişisel veriler.** Varsayılan Edge kaydı ad, telefon ve e-posta içermez. QR ham değerini loglama. Kimlikle ilişkilendirilebilen bilet kayıtlarını da koru. Etkinlik kapanıp aktarım doğrulanınca gereksiz yerel verileri temizle. Aktarılmamış kayıtlar için erişim, azami bekleme süresi, yedekler ve imha yöntemi pilot öncesi veri sorumlusuyla belgelenir. Sabit bir yasal gün sayısı varsayılmaz. [KVKK ilkeleri](https://www.kvkk.gov.tr/SharedFolderServer/CMSFiles/d077b665-66b6-4615-975a-249f93e084ba.pdf#page=14) ve [imha yönetmeliği](https://www.kvkk.gov.tr/Icerik/5441/KISISEL-VERILERIN-SILINMESI-YOK-EDILMESI-VEYA-ANONIM-HALE-GETIRILMESI-HAKKINDA-YONETMELIK)
- **Harici API.** Son başarılı eşitleme ve veri yaşı görünür. Webhook gerekirse her teslimat imzalı, zaman damgalı ve benzersiz kimlikli olur. Teslim edilemeyenler sınırlı geri çekilmeyle tekrar denenir, tükenen denemeler görünür kalır.

## 7. Pilot kararı

| İddia | Nasıl kanıtlanır? |
|---|---|
| Yerel karar çalışıyor | İlk önce mevcut sistemle ölç. Aynı cihaz, bilet ve koşullarda internet kapalıyken yerel kabul ve ret göster. Yalnızca bağlantı kurulması yeterli değil. |
| Kullanıcı daha az bekliyor | Okutma ile açılma arasını cihaz olaylarıyla veya izinli saha gözlemiyle ölç. İlk 30 dakikada her dakika gelen, tamamlanan, kuyrukta kalan kişi sayısını ve örnek bekleme sürelerini karşılaştır. Yoğunluğu ve açık hat sayısını kaydet. |
| Yazılım gecikmesi biliniyor | Edge isteğinin gelişi ile kalıcı kararın yanıtı arasındaki p50, p95, p99 ve hata oranını raporla. Cihaz içi zamanı gözleyemiyorsak ayrı süre uydurma. |
| İnternet kesilince iş sürüyor | En az 30 dakika interneti kes. Yerel yeni kayıt, tekrar okutma, çıkış ve geri giriş dene. Bağlantı dönünce kayıp, tekrar ve geç iptal etkisini say. |
| Salonlar arası erişim çalışıyor | İnternet kapalıyken A salonunda yeni kiosk bileti oluştur, B'de kullan, A'da aynı biletle tekrar giriş kuralını dene. Tek salon bağlantısı kesilince sadece ilgili alanın etkilendiğini gözle. |
| Soğuk yedek devralabiliyor | Ana cihaz ve internet erişilemezken ayrı yedekten geri dön. Asıl cihaz geri geldiğinde iki kutunun aynı anda izin vermediğini, kalan veri açığının görülebildiğini ve olayların çift sayılmadığını doğrula. |
| Yeniden başlatma güvenilir | İzin öncesi, izin sonrası ve sensör onayından sonra ayrı kesintiler dene. 10.000 biletle hazır olma süresini, belirsiz geçişleri ve kuyruk tutarlılığını ölç. |
| Pilot geri alınabiliyor | Edge kapalıyken önceki yetkili yolun operatör tarafından geri getirildiğini ve kayıtların uzlaştırıldığını göster. |

**Canlı pilot ön şartları** — Gerçek cihazda karar yolu, izinli ağ testi, internetsiz kiosk, hazır soğuk yedekle devralma ve eski sisteme dönüş provaları, bağımsız çıkış düzeninin işletmeci onayı, kimlik ve veri saklama kararları, sorumlu görevli ve önceden belirlenmiş başarı ölçütü. Önce tek hatta gözlem, ardından 2–4 kapıda kontrollü pilot. Sanal testler müşteri performans taahhüdü oluşturmaz.

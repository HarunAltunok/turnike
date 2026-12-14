# Gölge pilot ve karar farkı raporu (Master 19.1, 19.2)

Eski sistem kararı vermeye devam eder; bizim motorun aynı okutmalara ne derdi ölçülür. İki yol var.

## 1. Geriye dönük tekrar (yalnız dışa aktarım varsa)

```
turnike-tool shadow replay --legacy eski.csv --tickets liste.xlsx \
  --lane G1=main:entry --lane C1=main:exit --days 2026-12-15,2026-12-16 \
  --reentry Warn --map "Turnike-1=G1" --out rapor.md --json rapor.json
```

Eski sistemin denemeleri zaman sırasıyla bizim çekirdekten geçer. Durum yalnız eski sistemin **kabul ettiği**
denemelerle güncellenir; bizim kararımız durumu değiştirmez (adım 7). `--reentry` ile iki karşılaştırma yapılır (adım 6):
eski sistemin kuralıyla (entegrasyon farkı) ve önerilen politikayla (ticari etki). Rapor bunu "anlık karar veya hız
kanıtı değildir" diye etiketler (adım 9).

## 2. Canlı gölge (kopya akışı varsa)

Ayrı bir kutu, ayrı etkinlik kimliğiyle (ayrı veri alanı) kurulur; hatlar `"Shadow": true` ile tanımlanır. Gölge hattı:

- kararı hesaplar ve kaydeder, ama yanıtı **hiçbir zaman açma değildir**, izin ve bilet durumu oluşmaz;
- kapı komutu taşıyamaz (yapılandırmada varsa kutu başlamaz);
- olaylarda `shadow: true` işareti taşır.

Okuyucunun kopya akışı mümkünse eski sistemin işlem kimliğini `requestId` olarak göndersin. Sonra:

```
turnike-tool shadow compare --legacy eski.csv --edge-db /var/lib/turnike/golge.db --window-ms 3000 --map "Turnike-1=G1"
```

Eşleme önce ortak işlem kimliğiyle, yoksa aynı hat + aynı kod özeti + zaman penceresiyle yapılır. Pencerede birden
çok aday varsa kayıt **eşleşmemiş** kalır (adım 5). Kutu ve eski sistem saatleri arasındaki fark pencereden büyükse
önce saatler hizalanmalı.

## Eski sistem dosyası

CSV (`;` veya `,`), başlıklı. Gerekli sütunlar: zaman (`time/zaman/tarih`), hat (`gate/kapı/reader/cihaz`), karar
(`decision/result/sonuç/durum`) ve kod (`code/qr/kod`) veya işlem kimliği (`txn/işlem/request_id`). İsteğe bağlı:
gerekçe. Ofsetsiz zaman etkinliğin yerel saatidir (`--tz`). Karar sözcükleri: kabul/accept/1/ok, ret/reject/0;
okunamayan karar "Bilinmiyor" sayılır.

## Rapor

Master 19.2 tablosu: Kabul/Kabul, Kabul/Ret (yanlış ret adayı), Ret/Kabul (yanlış kabul adayı), Ret/Ret (gerekçe
farkı notu), Bilinmiyor, Sonuç yok, Birden çok aday. **Kapsam** = güvenle eşleşen / eski sistemdeki deneme.
**Uyum** = karşılaştırılabilir eşleşmeler içinde aynı karar. Ham QR rapora yazılmaz, yalnız 16 haneli özet.
Eski sistem her durumda doğru kabul edilmez; her fark yetkili kural ve kaynak kanıtıyla incelenir.

## Sınırlamalar

- Canlı gölgede durum eski sistemin hareketleriyle güncellenmez (kopya akışında gerçekleşen geçiş bilgisi yok);
  tekrar giriş kuralının etkisi için geriye dönük tekrar kullanılmalı.
- Gerekçe karşılaştırması serbest metne kaba sözcük eşlemesidir.
- Gerçek bir eski sistem dışa aktarımıyla denenmedi; sütun adları saha keşfinde netleşecek.

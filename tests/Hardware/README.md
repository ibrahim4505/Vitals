# Donanım regresyon arşivi

Windows'ta proje kökünden `powershell -NoProfile -File .\tests\run.ps1` komutunu çalıştır. Arşiv, denetim programının parçasıdır. `build.ps1` uygulamayı yalnızca `src` dosyalarından derler. Arşiv fiziksel sensörleri, kurulu sürücüleri veya ağı sorgulamaz.

## Kapsam

| Örnek | Kaynak | Beklenti |
| --- | --- | --- |
| ASUS TUF F15 FX506HM | Yönetici raporu ve PR #17 fan ölçümleri birleştirildi | 3200/3100 RPM, ASUS ACPI, D3, okunamayan DDR4, iki disk |
| ASUS TUF F16 FX608JH | Yönetici raporu, Windows 11 26300 | Tek DDR5 modülü 33 °C, PCH okunuyor, 2700/2900 RPM, 1,7/8,0 GB VRAM, 11/11 |
| MSI Cyborg 15 A13VE | İlk donanım raporundan seçili değerler | 35/34 °C sırası korunur, iki fan verisi eksik kalır |
| Lenovo 83GS | Tester raporunun özeti | 1 RPM reddedilir, PCH 433 açıklanır, iki disk ve 59/63 °C korunur |
| Çift DDR5, 11 kanal | Game Garaj özetinden esinlenen yapay değerler | Tüm kanallar okunur |
| Eksik RAM ve PCH | Önceki F16 ekranından esinlenen yapay erişim hatası | Erişim hatası doğru sınıflandırılır |
| Protokol ve geçiş örnekleri | Yapay yazmaçlar, kimlikler ve sanal zaman | DIMM kaybı ve dönüşü, fan kodları, Optimus uyanışı, bozuk VRAM |

F16 raporunda ASUS ACPI kullanılabilir, fan kaynağı satırı eksik. Etkin kaynak ve uygulama derlemesi bilinmiyor. Önceki eksik ölçümlerin nedeni bu rapordan çıkarılamaz.

Rapor örnekleri birebir kayıt değildir. Ölçülmüş kanalların seçili değerleri kullanılır. Eksik sayısal VRAM verisi örnek değerle tamamlanır. Lenovo özetinde GPU fanı için doğrulanmış bir değer bulunmadığından kanal eksik kabul edilir. Hatalı CPU fanı da elendiğinde beklenen sonuç 8/11 olur. MSI'ın EC sürümü veya Lenovo'nun WMI nesli için cihaza özgü varsayım yapılmaz.

Her örnek Türkçe ve İngilizce çalışır. Uygulamanın doğrulama, raporlama ve güç durumu işlevleri kullanılır. Gerçek sürücü erişimi, donanımın uyandırılmaması, kilit yarışları ve çalışma süresi ayrıca fiziksel cihazda sınanmalıdır.

## Örnek ekleme

1. `Profiles.cs` içindeki `Reports()` listesine anonimleştirilmiş bir `Profile` ekle. Kullanıcı adı, seri numarası, ham günlük veya cihaz yolu ekleme.
2. Beklenen ölçüm sayılarını bağımsız olarak belirle. Eksik fanı -1, gerçekten durmuş fanı 0 ile göster. Örnek belirli bir hatadan geldiyse hatalı girdiyi ve düzeltilmiş beklentiyi koru.
3. Zaman sırası veya ham kod gerekiyorsa `Synthetic` içinde ayrı dene. Yeni bir donanım modeline ait doğrulanmamış değerleri gerçek ölçüm olarak etiketleme.
4. Her iki dilde testi çalıştır. Bir hata düzeltmesinde ilgili kontrolün eski davranışı yakaladığını ayrı bir çalışma kopyasında doğrula.

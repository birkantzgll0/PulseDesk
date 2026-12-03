# PulseDesk - Local-First Omnichannel Sales & Chat POS Workspace

![.NET 10](https://img.shields.io/badge/.NET-10-512BD4?style=flat-square)
![C# WPF](https://img.shields.io/badge/C%23-WPF-2563EB?style=flat-square)
![SQLite SQLCipher](https://img.shields.io/badge/SQLite-SQLCipher-157A8A?style=flat-square)
![Red Team Audited](https://img.shields.io/badge/Red%20Team-Audited-8C365B?style=flat-square)
[![Stripe Design System inspired](https://img.shields.io/badge/Stripe%20Design%20System-Inspired-533AFD?style=flat-square)](DESIGN.md)

PulseDesk, Telegram ve Instagram sohbetlerini, sohbet içi sipariş yönetimini ve stok analizlerini bir araya getiren Windows masaüstü çalışma alanıdır. Mesaj geçmişi, müşteri notları, ürün kataloğu ve siparişler yerel şifreli veritabanında tutulur. İnternet kesildiğinde geçmişe erişilebilir ve yeni yanıtlar gönderim kuyruğuna alınır.

## Özellikler

| Alan | Neler yapılabilir? |
| --- | --- |
| Birleşik gelen kutusu | Telegram ve Instagram sohbetlerini tek görünümden yönetme. Kanal, okunmamış, işaretli ve yanıt bekleyen sohbet filtreleri. Müşteri notları ve hızlı yanıt şablonları. |
| Chat POS | Sohbet içinden müşteri ve kanal bilgileriyle sipariş oluşturma. Sipariş kaydı, stok düşümü ve onay mesajının gönderim kuyruğuna alınması tek veritabanı işleminde gerçekleşir. |
| Satış ve stok analizi | Ürün kataloğu, düşük stok eşikleri, kanal bazında ciro, öne çıkan ürünler ve tarih aralığına göre CSV raporu. |
| Windows arayüzü | Açık, koyu ve sistem temaları. Telegram ve Instagram için ayrı renk vurguları ve müşteri mesajını göstermeyen Windows bildirimleri. |

## Mimari ve teknolojiler

PulseDesk, **Clean Architecture** katmanlarıyla düzenlenmiştir. Komut ve sorgu akışları **MediatR (CQRS)** üzerinden ilerler. Veri erişiminde **Dapper** ve **Microsoft.Data.Sqlite.Core** kullanılır. Kalıcılık katmanı parametreli SQL sorguları ve açık veritabanı işlemleriyle çalışır.

| Katman | Sorumluluk |
| --- | --- |
| [Domain](src/Omnichannel.Domain) | Sohbet, mesaj, ürün, sipariş ve durum modelleri. |
| [Application](src/Omnichannel.Application) | Komut ve sorgu işleyicileri, depo sözleşmeleri, gelen kutusu ve SyncEngine. |
| [Infrastructure](src/Omnichannel.Infrastructure) | SQLCipher, Dapper depoları, DPAPI kasası ve kanal istemcileri. |
| [Infrastructure.Windows](src/Omnichannel.Infrastructure.Windows) | Windows bildirimleri ve etkinleştirme olayları. |
| [UI](src/Omnichannel.UI) | C# ve WPF ile Windows masaüstü arayüzü. Ortak bileşenler ve tema kaynakları [DESIGN.md](DESIGN.md) tasarım rehberine dayanır. |

## Güvenlik standartları

- **Windows DPAPI.** Veritabanı anahtarı ve kanal sırları Windows kullanıcı profiline bağlı `CurrentUser` korumasıyla saklanır. Veritabanı anahtarı rastgele üretilir ve bağlantıya bayt olarak aktarılır. [Microsoft DPAPI belgeleri](https://learn.microsoft.com/en-us/windows/win32/api/dpapi/nf-dpapi-cryptprotectdata)
- **SQLCipher ve AES-256.** Yerel veritabanı şifrelidir. Windows x64 yayımlamasında native SQLCipher DLL’inin SHA-256 değeri yayın sırasında ve uygulama açılırken kontrol edilir. Veritabanı açılmadan önce SQLCipher sürümü doğrulanır. [Yerel depolama uygulaması](src/Omnichannel.Infrastructure/SqlCipherStore.cs)
- **KVKK odaklı veri minimizasyonu.** CSV raporu müşteri adı, sohbet veya sipariş kimliği ve mesaj gövdesi içermez. Satışları gün, kanal ve ürün bazında toplar. Ürün adı ve SKU serbest metin olduğundan, bu alanların ve küçük grupların yeniden tanımlama riski rapor paylaşılmadan önce değerlendirilmelidir. [CSV uygulaması](src/Omnichannel.Infrastructure/ExportService.cs) · [KVKK anonimleştirme ölçütleri](https://www.kvkk.gov.tr/Icerik/5441/KISISEL-VERILERIN-SILINMESI-YOK-EDILMESI-VEYA-ANONIM-HALE-GETIRILMESI-HAKKINDA-YONETMELIK)
- **Sertleştirilmiş SyncEngine.** Giden kuyruk kanal başına FIFO çalışır ve bir mesajı işlem içinde sahiplenir. HTTP 429 yanıtlarında bekleme süresi uygulanır. Teslimi belirsiz gönderimler inceleme için başarısız durumuna alınır. Elle yeniden deneme, önceki gönderim teslim edildiyse ikinci bir mesaj oluşturabilir. Her veri klasörü bir Telegram botu ve bir Instagram profesyonel hesabıyla kullanılır. [SyncEngine uygulaması](src/Omnichannel.Application/SyncEngine.cs)
- **Telemetri ve bildirimler.** Uygulama logları kanal ve durum bilgileriyle sınırlıdır. Telegram Bot API token’ı istek yolunda taşındığından, entegrasyon tanılamalarında ham HTTP URI’lerini, başlıkları ve gövdeleri kaydetmeyin.

**Red Team Audited** rozeti, proje kapsamında yapılan kaynak kodu, şifreli depolama, entegrasyon ve bağımlılık incelemesini ifade eder.

## Kurulum ve çalıştırma

Windows x64 ve **.NET 10 SDK** gerekir. Komutları çözümün kök klasöründen çalıştırın.

```powershell
dotnet build
dotnet test Omnichannel.sln
dotnet run --project src/Omnichannel.UI/Omnichannel.UI.csproj
```

Testler sentetik verilerle şifreli depolamayı, hesap bağlamasını, gönderim kuyruğunu, sipariş ve stok işlemlerini ve CSV dışa aktarımını kapsar. Birleşik gelen kutusunu ve satış ekranlarını kanal hesabı bağlamadan açabilirsiniz.

Uygulama varsayılan olarak `%LOCALAPPDATA%\Omnichannel` klasörünü kullanır. Ayrı bir yerel profille çalışmak için uygulama başlatılmadan önce `OMNICHANNEL_DATA_DIRECTORY` ortam değişkenini ayarlayın. Aynı veri klasörünü tek uygulama örneği kullanır. Geri yükleme için `inbox.db` ile `database-key.dpapi` birlikte yedeklenir. DPAPI koruması Windows kullanıcı profiline bağlıdır.

### Telegram ve Instagram bağlantıları

1. **Telegram** için **Ayarlar** ekranına bot token’ını girin. Gelen mesajlar `getUpdates` ile alınır. Bu botta webhook açıkken uzun sorgulama çalışmaz. [Telegram Bot API](https://core.telegram.org/bots/api#getupdates)
2. **Instagram** için profesyonel hesap kimliğini, Graph API sürümünü, HTTPS relay adresini ve relay Bearer sırrını kaydedin. Giden yanıtlar için mesajlaşma iznine sahip Graph API erişim token’ını ekleyin. Relay adresi değiştiğinde yeni hedefin sırrı yeniden girilir. [Meta mesajlaşma belgeleri](https://developers.facebook.com/documentation/instagram-platform/instagram-api-with-instagram-login/messaging-api)
3. **Webhook relay**, dağıtımda ayrıca çalıştırılır. Meta webhook imzasını ham gövde üzerinden doğrular ve masaüstü istemcisini Bearer ile yetkilendirir. İstemci relay’i `GET` ile çağırır ve varsa `cursor` gönderir. Relay özgün Meta zarflarını `events` dizisinde ve ilerleme bilgisini `nextCursor` alanında döndürür. Boş olmayan grup ilerleyen bir imleç taşır. İstemci mesajları ve imleci aynı işlemde yazar. [Meta webhook doğrulaması](https://developers.facebook.com/docs/graph-api/webhooks/getting-started/)

### Windows x64 yayın paketi

Yerel geliştirme ve test yapılandırması, bakım dışı SQLCipher test sağlayıcısını kullanır. Dağıtım için **SQLCipher 4.21.0 veya daha yeni bir 4.x Windows x64 DLL’i** kullanın. `$sqlCipherDllPath` değişkenine onaylı DLL’in tam yolunu, `$approvedSqlCipherSha256` değişkenine güvenilir kaynaktan doğrulanan SHA-256 değerini atayın.

```powershell
dotnet publish src/Omnichannel.UI/Omnichannel.UI.csproj -c Release -r win-x64 --self-contained true `
    -p:PublishProfile=Windows-x64 -p:ExternalSqlCipher=true "-p:SqlCipherNativePath=$sqlCipherDllPath" `
    "-p:SqlCipherNativeSha256=$approvedSqlCipherSha256" -o dist/PulseDesk-win-x64
```

Çıktı klasörünün tamamını birlikte dağıtın ve `Omnichannel.UI.exe` dosyasını açın. Git deposuna derleme çıktıları, yerel ayarlar, veritabanları, günlükler, anahtar dosyaları ve CSV raporları eklenmez.

# SKILL.md - Local-First Omnichannel Desktop Manager

## 1. Proje Özeti
Bu proje, işletmelerin Telegram ve Instagram kanallarından gelen mesajlarını tek bir noktada toplayan, C# / .NET altyapısında geliştirilmiş, yüksek güvenlikli ve Local-First mimariye sahip bir masaüstü uygulamasıdır.

## 2. Temel Mimari Prensikleri
* **Dil ve Framework:** C# / .NET 8.0+
* **Mimari Yapı:** Clean Architecture (Domain, Application, Infrastructure, UI)
* **Tasarım Kalıpları:** CQRS (MediatR), Repository Pattern, Async/Await
* **Depolama:** Local-First SQLite (SQLCipher ile AES-256 Şifreli)
* **Güvenlik:** Windows DPAPI (Data Protection API)

## 3. Kesin Güvenlik ve KVKK Kuralları (Strict Constraints)
1. **Duran Veri Şifreleme:** 
   * SQLite veritabanı kesinlikle açık metin (plain-text) olarak oluşturulamaz.
   * `SQLCipher` entegrasyonu zorunludur.
2. **Anahtar Yönetimi:**
   * Veritabanı şifreleme anahtarları ve API Token bilgileri kod içinde hardcode edilemez, appsettings.json dosyasına açık metin yazılamaz.
   * Şifreleme anahtarları `System.Security.Cryptography.ProtectedData` (Windows DPAPI) kullanılarak işletim sistemi seviyesinde korunmalıdır.
3. **Loglama ve Gizlilik:**
   * Log dosyalarına müşteri mesaj içeriği, telefon numarası, kullanıcı adı veya hassas token bilgisi yazılması kesinlikle yasaktır (KVKK Uyumlu Anonymized Logging).
4. **Bellek Güvenliği:**
   * Hassas veriler bellekte işlendikten sonra `SecureString` veya bellek temizleme mekanizmalarıyla anında sıfırlanmalıdır.

## 4. Kod Formatı ve Stil Kuralları
* **Emoji Kullanımı:** Kod yorumlarında, log mesajlarında, exception metinlerinde ve arayüz metinlerinde kesinlikle emoji kullanılmayacaktır.
* **Asenkron Programlama:** Tüm Veritabanı ve Ağ G/Ç (I/O) işlemleri `async/await` pattern ile yazılacaktır.
* **Hata Yönetimi:** Tüm harici API çağrıları (Telegram, Instagram Webhook Relay) Polly veya özel retry mekanizmaları ile sarmalanmalıdır.

## 5. Modül ve Veri Sözleşmeleri

### Domain Modelleri
* **ChannelType:** Enum { Instagram = 1, Telegram = 2 }
* **MessageStatus:** Enum { Pending = 0, Sent = 1, Received = 2, Read = 3, Failed = 4 }
* **SyncState:** Enum { Synced = 0, PendingUpload = 1, PendingDelete = 2 }

### Çevrimdışı Senkronizasyon (Offline Sync Engine)
* İnternet bağlantısı koptuğunda mesajlar `SyncState.PendingUpload` durumu ile yerel veritabanına yazılır.
* `ChannelQueueService` arka plan servisi (HostedService), bağlantı sağlandığı anda kuyruktaki verileri sırasıyla işler.

### Birleşik Gelen Kutusu (Unified Inbox)
* Mesajlar tek bir listede listelenir.
* Instagram mesajları pembe/mor vurgu ve rozetle, Telegram mesajları mavi vurgu ve rozetle ayrıştırılır.
* Filtreleme seçenekleri: Okunmamış, İşaretli, Yanıt Bekliyor, Kanal Bazlı.

## 6. Kod Üretim Talimatı
Bu projede kod üretirken:
1. Katmanlar arası bağımlılık kuralına (Domain -> Application -> Infrastructure -> UI) kesinlikle uyun.
2. Her servis arayüzünü `IServiceName` şeklinde abstraction katmanında tanımlayın.
3. Veritabanı erişimlerinde Entity Framework Core yerine performans ve SQLCipher kontrolü için Dapper veya optimizasyonu yapılmış EF Core SQLite kütüphanesini tercih edin.
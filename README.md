# QuestDay

**[English](#english) · [Türkçe](#türkçe)**

---

<a id="english"></a>

## English

**QuestDay** is a lightweight, zero-NuGet-dependency, native **Windows .NET 10 WPF** desktop application that gamifies your daily tasks, flexible habits, and university exam/assignment calendar with an optional local-first AI email assistant.

### Why QuestDay?

During university, quiz, homework, prelab, and lab report announcements kept getting buried in the inbox. Instead of relying on bloated cloud task managers, I wanted a fast, fully local desktop tool that quietly scans school emails in the background, separates exams into calendar events and assignments into actionable to-dos, and tracks daily habits with a clean RPG/XP system.

### Tech Stack & Architecture

* **Language & UI:** C#, .NET 10, WPF (XAML), custom matte dark theme (`Theme.xaml`), 4-step setup wizard, and a 16×7 GitHub-style activity heatmap.
* **AI & API Integration:** Google Gemini API (`gemini-3.5-flash-lite`) with structured JSON schema output, natural-language date/time/location extraction, and automatic classification (Exam/Quiz → Event, Homework/Prelab/Lab → To Do).
* **Networking & Protocols:** Zero-dependency (zero-NuGet) Gmail IMAP client written from scratch over TLS (`{N}` literal & desync handling, CRLF sanitization, connection/read timeouts).
* **Security & Local Data:** Per-user Windows DPAPI local encryption (`crypt32.dll`, protecting API keys and Gmail App Passwords with silent v1→v2 migration), atomic local JSON storage (`Flush(true)`), rolling backups, and schema-verified export/import.
* **System Integration & Distribution:** Windows Startup integration, native Win32 System Tray background support, Mutex single-instance lock, and a dedicated Windows Installer/Uninstaller (`QuestDaySetup` with path-hardened uninstall guard).
* **Testing & Quality:** 37 unit tests covering IMAP literal/desync edge cases, DPAPI encryption/migration, AI parsing, backup validation, and installer safety.

### Key Features

* **XP, Levels & RPG Engine:**
  * **3 Entry Types:** **To Do** (checkable, earns XP, counts toward daily completion %), **Event / Reminder** (exams, quizzes, meetings — never penalizes daily %), and **Optional Bonus (+50 XP Side Quest)** (seminars, clubs — optional without penalizing daily %).
  * **Schedule & Details:** Optional start/end times (`HH:mm`), room/block locations (`D Blok`, `D230`, `Online`), expandable notes, chronological sorting, and future-date completion lock.
* **Flexible Habit Recurrence:**
  * Supports *Daily*, *Every N Days* (e.g., every 3 days), and *Specific Days of Week* (e.g., Mon · Wed · Fri).
  * Rest-day-safe streak calculation — off-days never break your streak.
* **Profile, 16-Week Heatmap & Backup Management:**
  * Click the top-left logo/level badge to view weekly/monthly completions, current & best streaks, a 16-week activity heatmap, category distribution, 30-day habit consistency report, achievements, and one-click `data.json` Export / verified Import.
* **Gmail IMAP + Gemini AI Assistant & Quick Paste:**
  * Direct TLS IMAP (`imap.gmail.com:993`) or Power Automate `inbox_feed.json` ingestion with duplicate prevention.
  * Automatically extracts date, time, and location (e.g., `9 December 2026 · 11:00 · D Blok`) onto approval cards before adding to your calendar.
  * Includes a **4-step Setup Wizard** (with live IMAP/SMTP and Gemini API connection tests), a **"Skip for now"** offline mode, and a **"Quick Add from Text"** flow without needing IMAP setup.

### Screenshots

> Screenshots will be added soon.

### Installation

#### Option 1: Windows Installer (`QuestDaySetup.exe`)
1. Download and run `QuestDaySetup.exe` from the Releases page.
2. Installs cleanly to `%LocalAppData%\Programs\QuestDay` (no administrator privileges required).
3. Optionally enable Desktop/Start Menu shortcuts and **Start with Windows**.

> **Windows SmartScreen Note:** Because this open-source release is not signed with a paid EV code-signing certificate, Windows Defender SmartScreen may display a warning on first launch. Click **More info** → **Run anyway**, or build directly from source below.

#### Option 2: Build from Source
Requirements: **Windows 10/11** and **.NET 10 SDK**

```powershell
git clone https://github.com/BurakKutayKuzucu/QuestDay.git
cd QuestDay
dotnet build QuestDay.csproj -c Release
dotnet build Installer/QuestDaySetup.csproj -c Release
```

The installer binary is generated at `Installer/bin/Release/net10.0-windows/QuestDaySetup.exe`.

### Local Data & Privacy

* **Tasks & Habits Data:** `%AppData%\QuestDay\data.json` (stored locally on your machine).
* **Encrypted Credentials:** `%AppData%\QuestDay\secrets.dpapi` (encrypted via Windows DPAPI; never written to `data.json` or exported backups).
* **Automatic Backups:** `%AppData%\QuestDay\backups\` (last 7 daily snapshots).

### License

Licensed under the [MIT License](LICENSE).

### Contact

For questions, feedback, or collaboration:
* **Email:** burakkuzucu00@gmail.com

---

<a id="türkçe"></a>

## Türkçe

**QuestDay**, günlük görevlerini, alışkanlıklarını ve üniversite ders/sınav takvimini oyunlaştırarak takip etmeni sağlayan; **sıfır dış NuGet bağımlılıklı**, düşük RAM tüketimli, yerel (native) bir **Windows .NET 10 WPF** masaüstü uygulamasıdır.

### Neden QuestDay?

Üniversite döneminde quiz, ödev, prelab ve lab raporu duyuruları sürekli gelen kutusunda kayboluyordu. Bulut tabanlı ve karmaşık görev uygulamaları yerine; tamamen yerel çalışan, okul maillerini arka planda otomatik tarayıp sınavları etkinlik, ödevleri ise görev olarak ayıran ve günlük alışkanlıkları basit bir RPG/XP sistemiyle takip ettiren hafif bir masaüstü aracı geliştirmek istedim.

### Kullanılan Teknolojiler ve Mimari

* **Dil & Arayüz:** C#, .NET, WPF (XAML), özel koyu tema (`Theme.xaml`), 4 adımlı kurulum sihirbazı ve 16x7 aktivite matrisi (heatmap).
* **Yapay Zeka & API Entegrasyonu:** Google Gemini API (`gemini-3.5-flash-lite`) ile yapılandırılmış JSON çıktısı, doğal dilden tarih/saat/konum çıkarımı ve otomatik kategori sınıflandırması (Sınav/Quiz → Event, Ödev/Prelab/Lab → To Do).
* **Ağ & Protokol:** Harici kütüphane bağımlılığı olmadan (sıfır NuGet) sıfırdan yazılmış Gmail IMAP istemcisi (`{N}` literal ve desync yönetimi, CRLF temizliği).
* **Güvenlik & Yerel Veri:** Windows DPAPI ile kullanıcıya özel yerel şifreleme (API anahtarı ve Gmail Uygulama Şifresi koruması, v1→v2 sessiz geçiş), yerel JSON depolama, yedekleme ve dışa/içe aktarım doğrulaması.
* **Sistem Entegrasyonu & Dağıtım:** Windows başlangıç (Startup) yönetimi, sistem tepsisi (Tray) arka plan çalışması ve özel Windows Kurulum/Kaldırma aracı (`QuestDaySetup` — yol korumalı Uninstaller).
* **Test & Kalite:** IMAP kenar durumları, DPAPI şifreleme, AI ayrıştırma ve kurulum güvenliğini kapsayan 37 birim testi.

### Öne Çıkan Özellikler

* **XP, Seviye ve RPG Motoru:**
  * **3 Kayıt Türü:** **Görev (To Do)** (tiklenebilir, XP kazandırır, günlük başarı yüzdesine dahil edilir), **Anımsatıcı (Event)** (sınav, quiz, toplantı — günlük yüzdeyi düşürmez) ve **Opsiyonel Bonus (+50 XP Side Quest)** (seminer, kulüp etkinliği — katılmazsan yüzdeyi düşürmez, katılırsan +50 Bonus XP kazandırır).
  * **Zaman & Detay Desteği:** Başlangıç/bitiş saati (`HH:mm`), konum/amfi (`D Blok`, `D230`, `Online`), açıklama notları, kronolojik sıralama ve gelecek tarih tamamlama kilidi.
* **Esnek Alışkanlık Takibi (Habits):**
  * *Her gün*, *Her X günde bir* (ör. 3 günde bir) veya *Haftanın belirli günleri* (ör. Pzt · Çar · Cum) döngüleri.
  * Dinlenme günü korumalı seri hesaplama — ara günler seriyi bozmaz.
* **Profil, 16 Haftalık Aktivite Matrisi (Heatmap) ve Yedekleme:**
  * Sol üstteki logo/seviye rozetinden açılan profil ekranında haftalık/aylık özet, güncel & en uzun seri, 16 haftalık aktivite matrisi, kategori dağılımı, 30 günlük alışkanlık karnesi, başarımlar ve tek tıkla `data.json` dışa aktarma / doğrulamalı geri yükleme bulunur.
* **Gmail IMAP + Gemini AI ile Otomatik Okul Maili Analizi:**
  * Doğrudan TLS IMAP (`imap.gmail.com:993`) veya Power Automate `inbox_feed.json` desteği ve mükerrer kayıt koruması.
  * Maildeki tarih, saat ve yer bilgilerini (`9 Aralık 2026 · 11:00 · D Blok`) onay kartında gösterir ve onaylandığında kaydın detaylarına aktarır.
  * **4 Adımlı Kurulum Sihirbazı** (anlık IMAP/SMTP ve Gemini API bağlantı testiyle), ilk açılışta **"Şimdilik Atla"** seçeneği ve otomasyonsuz çalışan **"Mailden Hızlı Ekle"** akışı içerir.

### Ekran Görüntüleri

> Ekran görüntüleri yakında eklenecektir.

### Kurulum

#### Seçenek 1: Hazır Kurulum Sihirbazı (`QuestDaySetup.exe`)
1. Releases sayfasından `QuestDaySetup.exe` dosyasını indirip çalıştır.
2. Uygulama `%LocalAppData%\Programs\QuestDay` klasörüne yönetici izni gerektirmeden kurulur.
3. İsteğe bağlı Masaüstü / Başlat Menüsü kısayolu ve **Windows ile Otomatik Başlat** seçeneklerini belirleyip kurulumu tamamla.

> **Windows SmartScreen Notu:** Açık kaynak proje ücretli bir EV kod imzalama sertifikasıyla imzalanmadığı için Windows Defender SmartScreen ilk çalıştırmada uyarı gösterebilir. Devam etmek için **Ek bilgi (More info)** → **Yine de çalıştır (Run anyway)** seçeneğini kullanabilir veya doğrudan kaynak koddan kendin derleyebilirsin.

#### Seçenek 2: Kaynak Koddan Derleme
Gereksinimler: **Windows 10/11** ve **.NET 10 SDK**

```powershell
git clone https://github.com/BurakKutayKuzucu/QuestDay.git
cd QuestDay
dotnet build QuestDay.csproj -c Release
dotnet build Installer/QuestDaySetup.csproj -c Release
```

Derlenen kurulum dosyası `Installer/bin/Release/net10.0-windows/QuestDaySetup.exe` altında oluşur.

### Veri Konumu ve Gizlilik

* **Görev / Alışkanlık Verisi:** `%AppData%\QuestDay\data.json` (yalnızca yerel bilgisayarında tutulur).
* **Şifreli Anahtarlar:** `%AppData%\QuestDay\secrets.dpapi` (Windows DPAPI ile korunur, dışa aktarılan yedeklere dahil edilmez).
* **Otomatik Yedekler:** `%AppData%\QuestDay\backups\` (son 7 gün).

### Lisans

Bu proje [MIT Lisansı](LICENSE) altında açık kaynak olarak sunulmuştur.

### İletişim

Proje, geri bildirim veya iş birliği için ulaşabilirsiniz:
* **E-posta:** burakkuzucu00@gmail.com

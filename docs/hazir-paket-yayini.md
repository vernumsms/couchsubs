# Hazır altyazı ve dublaj paketleri

Windows uygulaması `Assets/GamePacks/*.json.gz` dosyalarını yayımlama çıktısının `game-packs` klasörüne kopyalar. `LiveServices` her dosyanın SHA256 özetini doğrular, gözden geçirilmiş katmanları sırasıyla yükler. `*-source.json` dosyaları inceleme/test kaynaklarıdır; uygulama paketine kopyalanmazlar.

Dublaj sesleri Git geçmişine eklenmez. `scripts/recorded-dubbing.json` sürüm varlığını, arşivin ve indeksin SHA256 özetlerini sabitler. `fetch-recorded-dubbing.ps1`, GitHub CLI ile bu varlığı indirir ve doğruladıktan sonra yayın klasörüne açar. Yerel paketleme için `-Archive <zip>` verilebilir. Yayın işi arşivi kurulum, taşınabilir uygulama ve Velopack güncelleme paketlerine dahil eder. Normal kullanıcı ayrıca arşiv indirmez.

Yeni ses paketi için:

1. Kaynak indeksin bütün alternatiflerini ve bekletilen kayıtlarını koruyun; yalnız indekste etkin `file`/`sha256` çifti bulunan sesleri arşive ekleyin. Her dosyanın özetini doğrulayın. Arşiv kökü `gta6-capiche/index.json` ve `gta6-capiche/audio/*` biçimindedir. Kullanıcı ayarları, anahtarlar, günlükler ve karakter referans klasörleri dahil edilmez.
2. Gelecek uygulama etiketi için taslak GitHub sürümü açın, arşivi yükleyin, manifestte varlık adı ve özetleri güncelleyin. CI'ın `GH_TOKEN` değişkeni kendi deposunun taslak varlıklarına erişir.
3. Kaynak değişikliklerini ve manifesti commit edip `v*` etiketini gönderin. Testler, uygulama, TV ve güncelleme paketleri tamamlanınca `release.yml` dosyaları taslağa yükler ve sürümü yayımlar. Başarısız derlemede taslak görünür sürüme dönüşmez.

Kurulu uygulama kendi sürümüyle gelen `dubbing-packs/gta6-capiche` klasörünü kullanır; böylece eski bir elle kurulmuş paket yeni güncellemeyi gölgelemez. Ses paketi gömülmeyen geliştirme derlemeleri `%LOCALAPPDATA%/CouchSubs/dubbing-packs` klasörünü kullanmaya devam eder. Yeni yerel ses düzeltmelerini denemek için bu geliştirme derlemesi kullanılabilir; resmî paket aynı manifest süreciyle yenilenir.

Paketin bulunması her repliğin seslendirileceği anlamına gelmez. İngilizce kaynak, konuşmacı, tam metin, ses özeti ve gerekli sahne bağlamı kontrolleri çalışır; eksik ya da belirsiz seçimler çalınmaz.

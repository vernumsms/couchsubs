// SPDX-License-Identifier: AGPL-3.0-only

using CouchSubs.Core;
using CouchSubs.Core.LgTv;
using CouchSubs.RemotePlay;

namespace CouchSubs.Shell;

public static class StoreKeys
{
    public const string AccountId = "accountId";
    public const string Console = "console";
    public const string Tv = "tv";
    public const string TvKey = "tvKey";
    public const string TvDevKey = "tvDevKey";
    /// <summary>Samsung ve Android TV'ye CouchSubs'ın kurduğu sürüm (LG'de sürüm TV'den okunur).</summary>
    public const string TvAppVersion = "tvAppVersion";
    /// <summary>LG geliştirici modu süresinin son uzatıldığı an.</summary>
    public const string DevSessionRenewed = "devSessionRenewed";
    /// <summary>Kullanıcının DeepL anahtarı (isteğe bağlı çevrimiçi çeviri).</summary>
    public const string DeepLKey = "deepLKey";
    /// <summary>Kullanıcının Anthropic (Claude) API anahtarı (yapay zekâ çevirisi).</summary>
    public const string ClaudeKey = "claudeKey";
}

/// <summary>Kalıcı ayarlar (şifreli depo değil, sıradan ayar dosyası).</summary>
public sealed record UserSettings
{
    public CropRegion Region { get; init; } = new();
    /// <summary>Ek bölge 1 (ör. sağ üstteki görev paneli); null ise kapalı. Num 1 tuşuyla bir kez okunup çevrilir.</summary>
    public CropRegion? ExtraRegion1 { get; init; }
    /// <summary>Ek bölge 2 (ör. sağ alttaki bilgi kutusu); null ise kapalı. Num 2 tuşuyla bir kez okunup çevrilir.</summary>
    public CropRegion? ExtraRegion2 { get; init; }
    /// <summary>Ek bölge 3 (ör. ekranın ortası); null ise kapalı. Num 3 tuşuyla bir kez okunup çevrilir.</summary>
    public CropRegion? ExtraRegion3 { get; init; }
    /// <summary>Ek bölgelerin çevirisi nerede gösterilir (TV'de, bilgisayarda ya da ikisinde de).</summary>
    public ResultTarget ExtraTarget1 { get; init; } = ResultTarget.Tv;
    public ResultTarget ExtraTarget2 { get; init; } = ResultTarget.Tv;
    public ResultTarget ExtraTarget3 { get; init; } = ResultTarget.Tv;
    /// <summary>Serbest alan çevirisinin (Num 5) sonucu nerede gösterilir.</summary>
    public ResultTarget FreeAreaTarget { get; init; } = ResultTarget.Tv;
    public SubtitleStyle Style { get; init; } = new();
    public string SourceLanguage { get; init; } = "en";
    public string TargetLanguage { get; init; } = "tr";
    public DubbingSettings Dubbing { get; init; } = new();
    /// <summary>Anahtar girildiyse çeviri DeepL'le yapılır; kapalıysa ya da DeepL'e ulaşılamazsa cihaz üstü model.</summary>
    public bool OnlineTranslation { get; init; }
    /// <summary>Anahtar girildiyse çeviri iki aşamalı olur: cihaz üstü model hemen, Claude'un Türkçesi ardından.</summary>
    public bool AiTranslation { get; init; }
    /// <summary>Claude modeli: varsayılan Haiku (hızlı, düşük maliyet); en iyi kalite için Opus.</summary>
    public string AiModel { get; init; } = "claude-haiku-5-5";
    /// <summary>Anlık altyazı: yeni satır gelince eskisi hemen kalkar; geç gelen eski çeviriler gösterilmez.</summary>
    public bool InstantSubtitles { get; init; } = true;
    /// <summary>İngilizce→Türkçe için uygulamayla gelen GTA6 listesini önce kullanır.</summary>
    public bool ReadyGameSubtitles { get; init; } = true;
    /// <summary>Oynanan oyunun adı: Claude karakterleri ve terimleri baştan bilir; çeviri hafızası oyuna göre ayrı tutulur.</summary>
    public string GameName { get; init; } = "";
    /// <summary>Oyuncunun notları ve sözlüğü ("Ghost = Ghost", "Price erkek"); her istekte Claude'a gönderilir.</summary>
    public string GameNotes { get; init; } = "";
    /// <summary>Deneysel: oyunun sesi dinlenir, altyazısı olmayan konuşmalar da çevrilir (Whisper, bilgisayarda).</summary>
    public bool ListenToGame { get; init; }
    /// <summary>Görüntü nereden alınır: PS5 (Remote Play) ya da bilgisayardaki Xbox uygulamasının penceresi.</summary>
    public GameSource Source { get; init; } = GameSource.PlayStation;
    /// <summary>Xbox modunda okunacak pencerenin başlığında geçen metin.</summary>
    public string WindowTitle { get; init; } = "Xbox";

    /// <summary>Ek bölgenin sayısı; <see cref="ExtraRegion"/> 1..ExtraRegionCount arasında çalışır.</summary>
    public const int ExtraRegionCount = 3;

    /// <summary>1, 2 ya da 3 numaralı ek bölge; kapalıysa null.</summary>
    public CropRegion? ExtraRegion(int slot) => slot switch { 1 => ExtraRegion1, 2 => ExtraRegion2, 3 => ExtraRegion3, _ => null };

    public UserSettings WithExtraRegion(int slot, CropRegion? region) => slot switch
    {
        1 => this with { ExtraRegion1 = region },
        2 => this with { ExtraRegion2 = region },
        3 => this with { ExtraRegion3 = region },
        _ => this,
    };

    /// <summary>Ek bölgenin çevirisinin gösterileceği yer.</summary>
    public ResultTarget ExtraTarget(int slot) => slot switch { 1 => ExtraTarget1, 2 => ExtraTarget2, 3 => ExtraTarget3, _ => ResultTarget.Tv };

    public UserSettings WithExtraTarget(int slot, ResultTarget target) => slot switch
    {
        1 => this with { ExtraTarget1 = target },
        2 => this with { ExtraTarget2 = target },
        3 => this with { ExtraTarget3 = target },
        _ => this,
    };
}

/// <summary>Oyun görüntüsünün kaynağı.</summary>
public enum GameSource { PlayStation, XboxApp }

/// <summary>Tek seferlik çevirinin sonucunun gösterileceği yer.</summary>
public enum ResultTarget { Tv, Pc, Both }

/// <summary>Hesap kimliği, PS5 ve TV anahtarları (gerçekte DPAPI ile şifreli dosya).</summary>
public interface IAppStore
{
    void Save<T>(string key, T value);
    T? Load<T>(string key);
    void Remove(string key);
}

public interface ISettingsStore
{
    UserSettings Load();
    void Save(UserSettings settings);
}

/// <summary>Çeviri sürerken bilgisayarın boşta uykuya geçmesini engeller.</summary>
public interface ISleepGuard
{
    void Begin();
    void End();
}

/// <summary>TV uygulamasını açık tutan görevli (gerçekte TvKeeper).</summary>
public interface IKeeper
{
    void Start(TimeSpan interval);
    void Stop();
    void Reconnect();
    /// <summary>Kullanıcı "TV'yi yeniden bağla" dedi: TV uygulaması hemen yeniden başlatılır, TV cevap vermezse uyandırılır.</summary>
    void RepairNow();
    /// <summary>TV'nin son denemedeki durumu (denetlenemeyen TV'lerde Unknown).</summary>
    CouchSubs.Core.LgTv.TvReach Reach { get; }
}

/// <summary>Cihaz üstü çeviri modeli: kurulu mu, indir, çevirmen oluştur.</summary>
public interface ITranslationModel
{
    bool IsSupported(string source, string target);
    bool IsInstalled(string source, string target);
    Task DownloadAsync(string source, string target, IProgress<double> progress, CancellationToken cancellationToken);
    ITextTranslator Create(string source, string target);
}

/// <summary>Dış dünyayla (PS5, PSN, TV, OCR, çeviri) konuşan her şey; testlerde sahtesi kullanılır.</summary>
public interface IAppServices
{
    Task<IReadOnlyList<ConsoleInfo>> DiscoverConsolesAsync();
    Task<byte[]> AccountIdFromRedirectAsync(Uri redirect);
    Task<RegisteredConsole> RegisterAsync(string host, byte[] accountId, uint pin);
    Task<IReadOnlyList<LgTv>> DiscoverTvsAsync();
    /// <summary>TV ile eşleşir ve TV uygulamasını sunucu adresiyle başlatmayı dener.</summary>
    Task<TvPairing> PairTvAsync(LgTv tv, string? key, string server);
    IStreamSession MakeStream(RegisteredConsole console, byte[] accountId);
    /// <summary>Görüntüyü başlığında <paramref name="titleContains"/> geçen pencereden (Xbox uygulaması) alan oturum.</summary>
    IStreamSession MakeWindowStream(string titleContains) => throw new NotSupportedException();
    /// <param name="appConnected">TV uygulaması bilgisayara bağlı mı (Samsung'da bağlıyken TV'ye dokunulmaz).</param>
    /// <param name="onMoved">TV ağda yeni bir adreste bulununca çağrılır.</param>
    IKeeper MakeKeeper(LgTv tv, string? key, IReadOnlyDictionary<string, string> parameters, Func<bool> appConnected, Action<LgTv> onMoved);
    /// <summary>Uygulamayla gelen TV paketinin sürümü (geliştirici derlemesinde paket olmayabilir).</summary>
    string? BundledTvAppVersion { get; }
    Task<bool> IsDevModeOnAsync(string host);
    Task<string> FetchDevKeyAsync(string host, string passphrase);
    Task<string?> InstalledTvAppVersionAsync(string host, string devKey);
    Task InstallTvAppAsync(string host, string devKey);
    /// <summary>LG geliştirici modunun süresini baştan başlatır; kalan saati döner (bilinmiyorsa null).</summary>
    Task<int?> RenewDevSessionAsync(string host, string devKey);
    /// <summary>Samsung ve Android TV için uygulamayla gelen paket (geliştirici derlemesinde olmayabilir).</summary>
    BundledTvApp? BundledApp(TvBrand brand);
    Task<bool> IsSamsungDevModeOnAsync(string host);
    Task InstallSamsungAppAsync(string host, BundledTvApp app, Action<TvInstallEvent> onEvent);
    Task<bool> IsAndroidDebugOnAsync(string host);
    /// <summary>Ağda ADB'si açık cihazlar.</summary>
    Task<IReadOnlyList<string>> ScanAndroidTvsAsync();
    /// <summary>Eksikse ya da eskiyse kurar; TV'deki sürümü döner.</summary>
    Task<string> InstallAndroidAppAsync(string host, BundledTvApp app, Action<TvInstallEvent> onEvent);
    /// <summary>Oyun dili için yazı tanıyıcı; bilgisayarda hiç OCR dili yoksa null.</summary>
    ITextReader? MakeReader(string language);
    /// <summary>
    /// Oyun dilinin kendi yazı tanıma paketi yüklü mü. Değilse okuyucu sistemin diliyle (ör. Türkçe) okur ve İngilizce
    /// altyazı "thıs.messs" gibi bozulur; kullanıcıya paketi yüklemesi söylenir.
    /// </summary>
    bool HasOcrLanguage(string language) => true;
    ITranslationModel Translation { get; }
    /// <summary>DeepL çevirmeni; <paramref name="fallback"/> DeepL'e ulaşılamayan satırları çevirir. Bu derlemede yoksa null.</summary>
    ITextTranslator? MakeOnlineTranslator(string key, ITextTranslator? fallback) => null;
    Task PrepareGamePacksAsync() => Task.CompletedTask;
    string GamePackStatus => "Hazır çeviri paketi bulunamadı.";
    ITextTranslator WithGamePacks(ITextTranslator fallback) => fallback;
    Task<OnlineKeyCheck> CheckOnlineKeyAsync(string key) => Task.FromResult(new OnlineKeyCheck(OnlineKeyState.Unreachable));
    /// <summary>Claude çevirmeni (iki aşamalı); <paramref name="fallback"/> hemen gösterilen cihaz üstü çeviri. Bu derlemede yoksa null.</summary>
    /// <param name="game">Oyun adı ve oyuncunun notları (her istekte okunur; oyun sırasında değişebilir).</param>
    ITextTranslator? MakeAiTranslator(string key, string model, ITextTranslator? fallback, Func<bool> dubbing,
        Func<(string Name, string Notes)> game) => null;
    Task<OnlineKeyCheck> CheckAiKeyAsync(string key, string model) => Task.FromResult(new OnlineKeyCheck(OnlineKeyState.Unreachable));
    /// <summary>Türkçe dublaj modeli; bu derlemede yoksa null.</summary>
    IDubbingModel? Dubbing => null;
    /// <summary>Hızlı dublaj: sistemin kendi Türkçe sesi (Windows'ta Microsoft Tolga); yoksa null.</summary>
    IDubbingModel? FastDubbing => null;
    /// <summary>Bilgisayardan ses çalma (dublaj).</summary>
    IAudioOutput? Audio => null;
    /// <summary>Uygulama güncellemesi; geliştirici derlemesinde null.</summary>
    IUpdater? Updater => null;
    /// <summary>Windows Güvenlik Duvarı izni; Windows dışında ve testlerde null (hiçbir şey önerilmez).</summary>
    IFirewall? Firewall => null;
    /// <summary>Yerel tanı günlüğüne bir satır (tür, milisaniye, metin): çeviri ve dublaj zamanlaması. Testlerde yok sayılır.</summary>
    void WriteDiagnostic(string kind, long milliseconds, string text) { }
    /// <summary>Oyun sesini yazıya çeviren model (Whisper); bu derlemede yoksa null.</summary>
    IGameSpeechModel? GameSpeech => null;
    /// <summary>Konuşanı sesinden tanıyan model (karakter sesleriyle dublaj); bu derlemede yoksa null.</summary>
    CouchSubs.Core.Dubbing.ISpeakerModel? Speaker => null;
    /// <summary>Bulutta seslendirme (ElevenLabs, yalnız ana karakterler); anahtar yoksa ya da testlerde null.</summary>
    ICloudVoice? CloudVoice => null;
    /// <summary>Toplanan karakter seslerinin kök klasörü (%LOCALAPPDATA%\CouchSubs\sesler); testlerde null.</summary>
    string? CharacterVoicesRoot => null;
    /// <summary>İngilizce replik ve konuşmacı indeksi olan hazır ses paketleri.</summary>
    string? RecordedDubbingRoot => null;
}

/// <param name="Launched">false ise TV uygulaması açılamadı; büyük olasılıkla TV'de kurulu değil.</param>
public sealed record TvPairing(string Key, bool Launched);

/// <param name="Path">Paket dosyası.</param>
public sealed record BundledTvApp(string Path, string Version);

public enum TvInstallEventKind { SignIn, ApproveOnTv, Progress }

/// <summary>Samsung ve Android TV kurulumu sırasında kullanıcıdan bir şey isteyen olay.</summary>
public sealed record TvInstallEvent(TvInstallEventKind Kind, Uri? Url = null);

/// <summary>
/// SignIn: Samsung sertifikası için tarayıcıda Samsung hesabıyla giriş bekleniyor. ApproveOnTv: Android TV ekranında
/// hata ayıklama izni bekleniyor.
/// </summary>
public enum TvAppKind { Unknown, Working, UpToDate, DevModeOff, NeedsPassphrase, Failed, SignIn, ApproveOnTv }

/// <summary>TV uygulamasının kurulum durumu.</summary>
public sealed record TvAppState(TvAppKind Kind, string? Version = null, DevModeError? Error = null, Uri? Url = null, string? Reason = null)
{
    public static readonly TvAppState Unknown = new(TvAppKind.Unknown);
}

/// <summary>Durum noktasının rengi: bağlı (yeşil), sorun var (turuncu), boşta (gri).</summary>
public enum StatusTone { Idle, Warning, Good }

public enum OnboardingStep { Welcome, SecondAccount, PsnLogin, Console, Tv, Translation, Test, Done }

public enum AppError { InvalidPin, InvalidLogin, MissingAccount, WrongAccount, RegistrationFailed }

/// <summary>Kullanıcıya gösterilecek, ne yapması gerektiğini söyleyen hata.</summary>
public sealed class AppException(AppError error, string message) : Exception(message)
{
    public AppError Error { get; } = error;

    public static string Describe(AppError error, Localizer text) => text[error switch
    {
        AppError.InvalidPin => "The code must be 8 digits.",
        AppError.InvalidLogin => "Sign-in did not complete. Please try again.",
        AppError.MissingAccount => "Sign in to PlayStation Network first.",
        AppError.WrongAccount => "The PS5 did not recognise this account. Get the code from the PS5 user signed in with the account you used in CouchSubs, or sign in again with that user's account.",
        _ => "The PS5 refused the code. Open Pair Device again on the PS5 and enter the new code.",
    }];
}

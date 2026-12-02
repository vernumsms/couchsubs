// SPDX-License-Identifier: AGPL-3.0-only

using System.IO;
using System.Net.Http;
using System.Text.Json;
using CouchSubs.Core;
using CouchSubs.Core.Dubbing;
using CouchSubs.Core.LgTv;
using CouchSubs.RemotePlay;
using CouchSubs.Shell;
using CouchSubs.Translation;
using CouchSubs.TvInstall.Android;
using CouchSubs.TvInstall.Samsung;

namespace CouchSubs.App.Services;

/// <summary>Uygulama denetleyicisinin gerçek dünya bağlantıları (PS5, PSN, TV, OCR, çeviri).</summary>
public sealed class LiveServices : IAppServices
{
    private static readonly Task<(ReadySubtitlePack? Pack, string Status)> GamePacks = Task.Run(() =>
    {
        try
        {
            var folder = Path.Combine(AppContext.BaseDirectory, "game-packs");
            var pack = ReadySubtitlePack.Load([
                (Path.Combine(folder, "gta-6.json.gz"), "25e67628710f32a2406e3377acb63e512e662ce92883dc814f929193be5fe1b3"),
                (Path.Combine(folder, "pool-gta-6.json.gz"), "e29ea73678c593e0702208425ef1971011899a3c516ff5bb781e33eb2f93598b"),
                // Tüm okunabilir kaynakların sıralanmasından sonra metin düzeyinde incelenen 276 değişiklik.
                (Path.Combine(folder, "gta-6-compared.json.gz"), "06ca9069e8bc0f1de5376d6ca7dbab3b8b39abf6f076a12fe48891aac4919d54"),
                // Dublaj incelemesinde tam kaynak iziyle kurtarılan repliklerin gözden geçirilmiş Türkçeleri.
                (Path.Combine(folder, "gta-6-dubbing-recovered.json.gz"), "e82a7f111eef622f64f0443fb90014255ec8dba18a84ba99c702c6f8a88dc80b"),
                // Yalnız İngilizce kaynağıyla tek tek incelenmiş düzeltmeler en son uygulanır.
                (Path.Combine(folder, "gta-6-reviewed.json.gz"), "aa461757801bea18865555cc8f60f8b21d356bdb44b649f8dda4e23e26e11493"),
                // Console Translator ve Game Caption karşılaştırmasından seçilmiş ek kalite düzeltmeleri.
                (Path.Combine(folder, "gta-6-quality-reviewed.json.gz"), "f2b51e60eadf95ddf01d30ef1a22075a818d80bdff170b2a15513c63da050fb8"),
                // Son oyun oturumunda kaynakla doğrulanan sekiz tam satır ve yalnız incelenmiş OCR okumaları.
                (Path.Combine(folder, "gta-6-session-reviewed.json.gz"), "0ac3f2a06bca3d75b27b2eac1de5a929247d1f2313fad44cae6d9acdd9aa3dc6"),
                // Tam taramada kaynakla incelenen anlam, eksik bilgi ve kayıpsız biçim düzeltmeleri.
                (Path.Combine(folder, "gta-6-full-audit-reviewed.json.gz"), "26daddcc42572a1a085d18550f216b82033766f3583fdeb011084e0402b7ff1f")]);
            return ((ReadySubtitlePack?)pack, $"GTA6 listesi ve gözden geçirilmiş çeviriler hazır · {pack.Count:N0} çeviri kaydı. {pack.ExcludedCount:N0} sorunlu kayıt mevcut çevirmene bırakıldı.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return ((ReadySubtitlePack?)null, "Hazır GTA6 listesi açılamadı. Mevcut çevirmen kullanılacak. " + error.Message);
        }
    });

    public Task PrepareGamePacksAsync() => GamePacks;
    private static readonly SubtitleUpdates NewSubtitles = new(Path.Combine(AppPaths.Data, "subtitle-updates", "gta6"));
    public string GamePackStatus => GamePacks.IsCompletedSuccessfully ? GamePacks.Result.Status : "GTA6 çevirileri hazırlanıyor…";
    public ITextTranslator WithGamePacks(ITextTranslator fallback) => GamePacks.IsCompletedSuccessfully && GamePacks.Result.Pack is { } pack
        ? new PackFirstTranslator(text => pack.Find(text) ?? NewSubtitles.Find(text), fallback, () => NewSubtitles.Revision) : fallback;

    public ITranslationModel Translation { get; } = new MarianModel();

    public ITextTranslator? MakeOnlineTranslator(string key, ITextTranslator? fallback) => new DeepLTranslator(key, fallback);

    public Task<OnlineKeyCheck> CheckOnlineKeyAsync(string key) => DeepLTranslator.CheckAsync(key);

    public ITextTranslator? MakeAiTranslator(string key, string model, ITextTranslator? fallback, Func<bool> dubbing,
        Func<(string Name, string Notes)> game) =>
        new ClaudeTranslator(new AnthropicCompletion(key, model), fallback, AiLog, dubbing, AiMemory, game);

    /// <summary>Oyuna özel kalıcı çeviri hafızası; uygulama kapanırken bekleyen değişiklikler yazılır.</summary>
    private static readonly TranslationMemory AiMemory = CreateMemory();

    private static TranslationMemory CreateMemory()
    {
        var memory = new TranslationMemory(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CouchSubs", "hafiza"));
        AppDomain.CurrentDomain.ProcessExit += (_, _) => memory.Flush();
        return memory;
    }

    public void WriteDiagnostic(string kind, long milliseconds, string text) => AiLog.Write(kind, milliseconds, text, null);

    public IGameSpeechModel? GameSpeech { get; } = new WhisperSpeechModel(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CouchSubs", "models", "whisper"));

    /// <summary>Yapay zekâ çevirisinin yerel günlüğü (kalite ve gecikmeyi incelemek için).</summary>
    private static readonly TranslationLog AiLog = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CouchSubs", "ceviri.log"));

    public Task<OnlineKeyCheck> CheckAiKeyAsync(string key, string model) => AnthropicCompletion.CheckAsync(key, model);
    public IDubbingModel? Dubbing { get; } = PocketDubbingModel.EngineBundled ? new PocketDubbingModel() : null;
    public ISpeakerModel? Speaker { get; } = new SpeakerEmbeddingModel(Path.Combine(AppPaths.Models, "speaker"));
    public string? CharacterVoicesRoot { get; } = Path.Combine(AppPaths.Data, "sesler");
    public string? RecordedDubbingRoot { get; } = IndexedDubbingPack.ResolveRoot(
        Path.Combine(AppContext.BaseDirectory, "dubbing-packs"), Path.Combine(AppPaths.Data, "dubbing-packs"));
    public ICloudVoice? CloudVoice { get; } = new ElevenLabsVoice((kind, milliseconds, text) => AiLog.Write(kind, milliseconds, text, null));
    public IDubbingModel? FastDubbing { get; } = WindowsVoiceModel.Available ? new WindowsVoiceModel() : null;
    public IAudioOutput? Audio { get; } = new WindowsAudioOutput();
    public IUpdater? Updater { get; } = new Updater();
    public IFirewall? Firewall { get; } = new WindowsFirewall();

    public Task<IReadOnlyList<ConsoleInfo>> DiscoverConsolesAsync() => ConsoleDiscovery.DiscoverAsync();

    public async Task<byte[]> AccountIdFromRedirectAsync(Uri redirect)
    {
        var code = PsnAccount.CodeFromRedirect(redirect)
                   ?? throw new AppException(AppError.InvalidLogin, AppException.Describe(AppError.InvalidLogin, Localizer.Current));
        return await PsnAccount.AccountIdAsync(code);
    }

    public Task<RegisteredConsole> RegisterAsync(string host, byte[] accountId, uint pin) => Registration.RegisterAsync(host, accountId, pin);

    public async Task<IReadOnlyList<LgTv>> DiscoverTvsAsync()
    {
        var lg = LgDiscovery.SearchAsync();
        var samsung = SamsungDiscovery.SearchAsync();
        return [.. await lg, .. await samsung];
    }

    public async Task<TvPairing> PairTvAsync(LgTv tv, string? key, string server)
    {
        // Bilgisayar Android TV'yi denetlemez; TV uygulaması bilgisayarı kendisi bulur.
        if (tv.Brand == TvBrand.AndroidTv) return new TvPairing("", true);
        if (tv.Brand == TvBrand.Samsung)
        {
            using var samsung = new SamsungClient(tv, key);
            var token = await samsung.ConnectAsync();
            try { await samsung.LaunchAsync(SamsungClient.AppId, new Dictionary<string, string> { ["server"] = server }); }
            catch (Exception) { /* TV uygulaması bilgisayarı kendisi de bulabilir */ }
            return new TvPairing(token, true);
        }
        using var client = new SsapClient(tv, key);
        var newKey = await client.ConnectAsync();
        try
        {
            await client.LaunchAsync(AppController.TvAppId, new Dictionary<string, string> { ["server"] = server });
            return new TvPairing(newKey, true);
        }
        catch (Exception)
        {
            return new TvPairing(newKey, false);
        }
    }

    public IStreamSession MakeStream(RegisteredConsole console, byte[] accountId) => new StreamSession(console, accountId);

    public IStreamSession MakeWindowStream(string titleContains) => new WindowCaptureSession(titleContains);

    public IKeeper MakeKeeper(LgTv tv, string? key, IReadOnlyDictionary<string, string> parameters, Func<bool> appConnected, Action<LgTv> onMoved)
    {
        if (tv.Brand == TvBrand.AndroidTv) return new IdleKeeper();
        if (tv.Brand == TvBrand.Samsung)
        {
            var samsungLocator = new TvLocator(tv, async target =>
            {
                var client = new SamsungClient(target, key);
                try
                {
                    await client.ConnectAsync();
                    return client;
                }
                catch
                {
                    client.Dispose();
                    throw;
                }
            }, () => SamsungDiscovery.SearchAsync(), onMoved);
            _ = Task.Run(() => TvMac.Learn(tv.Host));
            return new Keeper(new TvKeeper(samsungLocator.ConnectAsync, SamsungClient.AppId, parameters, appConnected,
                restart: async () =>
                {
                    await SamsungApps.RestartAsync(samsungLocator.Current.Host, SamsungClient.AppId);
                    AiLog.Write("tv-yeniden-baslatildi", 0, samsungLocator.Current.Host, null);
                    TvMac.Learn(samsungLocator.Current.Host);
                },
                wake: async () =>
                {
                    var host = samsungLocator.Current.Host;
                    if (await Task.Run(() => TvMac.Learn(host) ?? TvMac.Saved) is not { } mac) return;
                    await WakeOnLan.SendAsync(mac, host);
                    AiLog.Write("tv-uyandirildi", 0, $"{host} {WakeOnLan.FormatMac(mac)}", null);
                }));
        }
        var locator = new TvLocator(tv, async target =>
        {
            var client = new SsapClient(target, key);
            try
            {
                await client.ConnectAsync();
                return client;
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }, () => LgDiscovery.SearchAsync(), onMoved);
        return new Keeper(new TvKeeper(locator.ConnectAsync, AppController.TvAppId, parameters));
    }

    // --- TV uygulamasını kurma ---

    private static string? BundledTvPackage
    {
        get
        {
            var folder = Path.Combine(AppContext.BaseDirectory, "tv-app");
            return Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*.ipk").FirstOrDefault() : null;
        }
    }

    public string? BundledTvAppVersion =>
        BundledTvPackage is { } package ? DevModeInstaller.VersionOfPackage(Path.GetFileName(package)) : null;

    public Task<bool> IsDevModeOnAsync(string host) => DevModeInstaller.IsDevModeOnAsync(host);

    public Task<string> FetchDevKeyAsync(string host, string passphrase) =>
        DevModeInstaller.FetchKeyAsync(host, passphrase, new ProcessRunner(), DevModeTools.ForThisSystem());

    public Task<string?> InstalledTvAppVersionAsync(string host, string devKey) =>
        WithKeyFileAsync(devKey, file => Installer(host, file).InstalledVersionAsync());

    public async Task InstallTvAppAsync(string host, string devKey)
    {
        try
        {
            await WithKeyFileAsync<object?>(devKey, async file =>
            {
                if (BundledTvPackage is not { } package || BundledTvAppVersion is not { } version)
                    throw new DevModeException(DevModeError.InstallFailed, "uygulamanın yanında LG paketi (tv-app/*.ipk) yok");
                await Installer(host, file).InstallAsync(package, version);
                return null;
            });
        }
        catch (DevModeException error)
        {
            StartupGuard.Log("LG TV kurulumu", error);
            throw;
        }
    }

    public async Task<int?> RenewDevSessionAsync(string host, string devKey)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            return await WithKeyFileAsync(devKey, file => Installer(host, file).RenewSessionAsync(http));
        }
        catch (DevModeException)
        {
            return null;
        }
    }

    // --- Samsung ve Android TV (CouchSubs.TvInstall) ---

    /// <summary>Kalıcı dosyalar: ADB anahtarı ve Samsung sertifikaları.</summary>
    private static string DataDirectory(string name) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CouchSubs", name);

    public BundledTvApp? BundledApp(TvBrand brand)
    {
        var pattern = brand switch { TvBrand.Samsung => "*.wgt", TvBrand.AndroidTv => "*.apk", _ => null };
        var folder = Path.Combine(AppContext.BaseDirectory, "tv-app");
        if (pattern is null || !Directory.Exists(folder)) return null;
        var file = Directory.EnumerateFiles(folder, pattern).FirstOrDefault();
        return file is not null && TvInstall.Versions.OfBundledFile(file) is { } version ? new BundledTvApp(file, version) : null;
    }

    public Task<bool> IsSamsungDevModeOnAsync(string host) => SamsungTvInstaller.IsDevModeOnAsync(host);

    public async Task InstallSamsungAppAsync(string host, BundledTvApp app, Action<TvInstallEvent> onEvent)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(1) };
        var installer = new SamsungTvInstaller(host, DataDirectory("samsung"), new SamsungCertificates(http))
        {
            Progress = _ => onEvent(new TvInstallEvent(TvInstallEventKind.Progress)),
            SignIn = token => SamsungLogin.SignInAsync(url => onEvent(new TvInstallEvent(TvInstallEventKind.SignIn, new Uri(url))),
                TimeSpan.FromMinutes(10), token),
        };
        try
        {
            await Task.Run(() => installer.InstallAsync(app.Path));
        }
        catch (SamsungInstallException error)
        {
            StartupGuard.Log("Samsung TV kurulumu", error);
            throw new DevModeException(error.Error switch
            {
                SamsungInstallError.Unreachable => DevModeError.Unreachable,
                SamsungInstallError.LoginFailed => DevModeError.SignInFailed,
                SamsungInstallError.CertificateFailed => DevModeError.CertificateFailed,
                SamsungInstallError.TooOld => DevModeError.TooOld,
                _ => DevModeError.InstallFailed,
            }, error.Message);
        }
        catch (Exception error) when (error is not DevModeException)
        {
            StartupGuard.Log("TV kurulumu", error);
            throw new DevModeException(DevModeError.InstallFailed, error.Message);
        }
    }

    public Task<bool> IsAndroidDebugOnAsync(string host) => AndroidTvInstaller.IsReachableAsync(host);

    public Task<IReadOnlyList<string>> ScanAndroidTvsAsync() => AndroidTvInstaller.ScanAsync();

    public async Task<string> InstallAndroidAppAsync(string host, BundledTvApp app, Action<TvInstallEvent> onEvent)
    {
        var installer = new AndroidTvInstaller(host, DataDirectory("adb"))
        {
            OnApprovalNeeded = () => onEvent(new TvInstallEvent(TvInstallEventKind.ApproveOnTv)),
        };
        try
        {
            var (version, _) = await Task.Run(() => installer.EnsureInstalledAsync(app.Path, app.Version));
            return version;
        }
        catch (AndroidInstallException error)
        {
            StartupGuard.Log("Android TV kurulumu", error);
            throw new DevModeException(error.Error switch
            {
                AndroidInstallError.Unreachable => DevModeError.Unreachable,
                AndroidInstallError.NotApproved => DevModeError.NotApproved,
                _ => DevModeError.InstallFailed,
            }, error.Message);
        }
        catch (Exception error) when (error is not DevModeException)
        {
            StartupGuard.Log("TV kurulumu", error);
            throw new DevModeException(DevModeError.InstallFailed, error.Message);
        }
    }

    private static DevModeInstaller Installer(string host, string keyFile) => DevModeInstaller.ForTv(host, keyFile);

    /// <summary>ssh anahtarı dosyadan okur; dosya yalnız komut süresince durur.</summary>
    private static async Task<T> WithKeyFileAsync<T>(string key, Func<string, Task<T>> body)
    {
        var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        await File.WriteAllTextAsync(file, key);
        try
        {
            return await body(file);
        }
        finally
        {
            File.Delete(file);
        }
    }

    public ITextReader? MakeReader(string language)
    {
        var reader = WindowsOcrReader.Create(language);
        return reader is not null && language == "en" ? new ReviewedObjectiveReader(reader) : reader;
    }
    public bool HasOcrLanguage(string language) => WindowsOcrReader.HasLanguage(language);

    /// <summary>Denetlenemeyen TV'ler için: TV uygulaması kendisi bağlanır.</summary>
    private sealed class IdleKeeper : IKeeper
    {
        public void Start(TimeSpan interval) { }
        public void Stop() { }
        public void Reconnect() { }
        public void RepairNow() { }
        public TvReach Reach => TvReach.Unknown;
    }

    private sealed class Keeper(TvKeeper keeper) : IKeeper
    {
        public void Start(TimeSpan interval) => keeper.Start(interval);
        public void Stop() => keeper.Stop();
        public void Reconnect() => keeper.Reconnect();
        public void RepairNow() => keeper.RepairNow();
        public TvReach Reach => keeper.Reach;
    }

    /// <summary>
    /// TV'nin ağ kartı adresi (MAC): uyandırma paketi buna gönderilir. TV açıkken ARP ile öğrenilir ve saklanır; TV
    /// bekleme modunda ARP'ye cevap vermezse saklanan kullanılır.
    /// </summary>
    private static class TvMac
    {
        private static string FilePath => Path.Combine(AppPaths.Data, "tv-mac.txt");

        [System.Runtime.InteropServices.DllImport("iphlpapi.dll", ExactSpelling = true)]
        private static extern int SendARP(uint destIp, uint srcIp, byte[] macAddr, ref uint macAddrLen);

        public static byte[]? Saved
        {
            get
            {
                try { return File.Exists(FilePath) ? WakeOnLan.ParseMac(File.ReadAllText(FilePath)) : null; }
                catch (IOException) { return null; }
            }
        }

        /// <summary>ARP ile sorar; bulursa saklar ve döner.</summary>
        public static byte[]? Learn(string host)
        {
            try
            {
                if (!System.Net.IPAddress.TryParse(host, out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return null;
                var mac = new byte[6];
                uint length = 6;
                if (SendARP(BitConverter.ToUInt32(ip.GetAddressBytes()), 0, mac, ref length) != 0 || length != 6) return null;
                if (WakeOnLan.ParseMac(WakeOnLan.FormatMac(mac)) is null) return null;
                Directory.CreateDirectory(AppPaths.Data);
                File.WriteAllText(FilePath, WakeOnLan.FormatMac(mac));
                return mac;
            }
            catch (Exception) { return null; }
        }
    }

    /// <summary>OPUS-MT modelleri; şimdilik yalnız İngilizce→Türkçe.</summary>
    private sealed class MarianModel : ITranslationModel
    {
        private readonly ModelStore englishTurkish = new(Path.Combine(AppPaths.Models, "en-tr"));
        private MarianTranslator? translator;

        public bool IsSupported(string source, string target) => source == "en" && target == "tr";

        public bool IsInstalled(string source, string target) => IsSupported(source, target) && englishTurkish.IsInstalled;

        public Task DownloadAsync(string source, string target, IProgress<double> progress, CancellationToken cancellationToken) =>
            englishTurkish.DownloadAsync(progress, cancellationToken);

        // Model belleğe bir kez yüklenir; dil değişse de aynı çevirmen kullanılır. Yükleme 1–3 sn sürdüğü
        // için hemen arka planda başlar; ilk altyazı beklemez.
        public ITextTranslator Create(string source, string target)
        {
            if (translator is not null) return translator;
            translator = new MarianTranslator(englishTurkish.InstallDirectory);
            _ = translator.WarmUpAsync();
            return translator;
        }
    }
}

/// <summary>Şifreli depo (hesap, PS5, TV anahtarları).</summary>
public sealed class DpapiAppStore : IAppStore
{
    public void Save<T>(string key, T value) => SecureStore.Default.Save(key, value);
    public T? Load<T>(string key) => SecureStore.Default.Load<T>(key);
    public void Remove(string key) => SecureStore.Default.Remove(key);
}

/// <summary>Sıradan ayarlar: %LOCALAPPDATA%\CouchSubs\settings.json.</summary>
public sealed class FileSettingsStore : ISettingsStore
{
    private static readonly string FilePath = Path.Combine(AppPaths.Data, "settings.json");

    public UserSettings Load()
    {
        try { return JsonSerializer.Deserialize<UserSettings>(File.ReadAllText(FilePath)) ?? new UserSettings(); }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { return new UserSettings(); }
    }

    public void Save(UserSettings settings)
    {
        Directory.CreateDirectory(AppPaths.Data);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(settings));
    }
}

public sealed class WindowsSleepGuard : ISleepGuard
{
    public void Begin() => SleepGuard.Begin();
    public void End() => SleepGuard.End();
}

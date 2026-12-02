// SPDX-License-Identifier: AGPL-3.0-only

using System.Text.Json.Serialization;
using CouchSubs.Core;
using CouchSubs.Core.Dubbing;

namespace CouchSubs.Shell;

/// <summary>Dublajın nereden çalınacağı.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DubbingOutput>))]
public enum DubbingOutput
{
    /// <summary>TV uygulaması çalar; ses oyunun sesiyle aynı hoparlörden gelir.</summary>
    Tv,
    /// <summary>Bilgisayarın hoparlörü ya da kulaklığı.</summary>
    Computer,
}

/// <summary>Seslendirme motoru.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DubbingEngine>))]
public enum DubbingEngine
{
    /// <summary>pocket-tts: doğal sesler, bir kez indirilir; işlemciye yük, cümle başına bir iki saniye.</summary>
    Natural,
    /// <summary>Windows'un kendi Türkçe sesi: indirme yok, anında konuşur, daha mekanik.</summary>
    Fast,
}

public sealed record DubbingSettings
{
    public bool Enabled { get; init; }
    public DubbingEngine Engine { get; init; } = DubbingEngine.Natural;
    public DubbingOutput Output { get; init; } = DubbingOutput.Tv;
    public VoiceCast Cast { get; init; } = new();
    /// <summary>
    /// Oyun oynanırken karakterlerin sesleri bu bilgisayarda toplanır; dublaj her karakteri kendi sesine benzer bir
    /// sesle okur (yalnız doğal seste). Dublaj kapalıyken de toplanır ki açıldığında sesler hazır olsun.
    /// </summary>
    public bool CharacterVoices { get; init; } = true;
}

/// <summary>Seslendirme motoru (gerçekte uygulamayla gelen pocket-tts, bkz. <see cref="PocketTtsServer"/>).</summary>
public interface ISpeechSynthesizer : IAsyncDisposable
{
    Task StartAsync(CancellationToken cancellationToken = default);
    Task<SpeechAudio> SynthesizeAsync(string text, Uri voice, CancellationToken cancellationToken = default);
}

/// <param name="Audio">Seslendirilen satır; null: satır yan karaktere ait, seslendirilmez.</param>
/// <param name="Who">Kim okudu (günlük için), örn. "jason".</param>
public sealed record CloudSpeech(SpeechAudio? Audio, string Who);

/// <summary>
/// Bulutta seslendirme (ElevenLabs): yalnız ana karakterlerin satırları, her biri kendi sabit sesiyle okunur; yan
/// karakterler sessiz kalır. Seslendirilen satır hazır dublaja da yazılır, bir daha beklemeden ve bedava çalar.
/// </summary>
public interface ICloudVoice
{
    /// <summary>Anahtar ve ses seçimi var: bu oyunda satırları bulut okur.</summary>
    bool IsReady(string packDirectory);

    /// <summary>Konuşan hangi ana karakter (jason, lucia…); tanınamadıysa ya da yan karakterse null.</summary>
    string? Role(string packDirectory, SpokenLine line, VoicePrompt? prompt) => null;

    /// <summary>
    /// Satırı seslendirir. null: bulut hazır değil (anahtar ya da ses seçimi yok), satır her zamanki gibi okunur.
    /// </summary>
    /// <param name="packDirectory">Oyunun hazır dublaj klasörü (sesler\&lt;oyun&gt;\hazir).</param>
    /// <param name="prompt">Konuşanın sesinden tanınan karakter; tanınamadıysa null.</param>
    Task<CloudSpeech?> SpeakAsync(string packDirectory, SpokenLine line, VoicePrompt? prompt, CancellationToken cancellationToken = default);
}

/// <summary>Bilgisayardan ses çalar.</summary>
public interface IAudioOutput
{
    void Play(byte[] wav);
    void Stop();
}

/// <summary>Dublaj modeli: kurulu mu, indir, seslerin dosyaları, motor oluştur.</summary>
public interface IDubbingModel
{
    bool IsInstalled { get; }
    long DownloadBytes { get; }
    Task DownloadAsync(IProgress<double> progress, CancellationToken cancellationToken);
    byte[] VoiceFile(DubbingVoice voice);
    ISpeechSynthesizer CreateSynthesizer();
}

/// <summary>
/// Çevrilen cümleleri sırayla seslendirir (Mac: Dubber.swift). Bir cümle çalarken sonraki hazırlanır; oyun konuşması
/// hızlıysa geride kalan eski cümleler atlanır ki ses altyazının çok gerisinde kalmasın.
/// </summary>
public sealed class Dubber(IDubbingModel model, IAudioOutput audio, Func<SubtitleServer> server, Func<int> serverPort, Action<Action> post)
    : IAsyncDisposable
{
    /// <summary>Bekleyen en çok cümle: fazlası eskiden başlayarak atlanır.</summary>
    public const int Backlog = 3;
    private const string PreviewText = "Merhaba, oyundaki karakterleri Türkçe seslendireceğim.";

    private readonly object gate = new();
    private readonly Queue<(SpokenLine Line, DubbingVoice? Preview)> queue = new();
    private ISpeechSynthesizer? synthesizer;
    private bool working;
    /// <summary>Her yeni altyazıda artar; daha eski altyazının önceden hazırlanmış cümlesi çalınmaz.</summary>
    private int batch;
    private int generation;
    private int Generation { get { lock (gate) return generation; } }
    private SubtitleServer? publishedOn;

    public VoiceCast Cast { get; set; } = new();
    public DubbingOutput Output { get; set; } = DubbingOutput.Tv;

    /// <summary>
    /// Karakterin kendi sesinden yapılmış örnek (bkz. <see cref="CharacterVoices"/>); ikinci değer: konuşmacı adı yoksa
    /// son konuşmanın sesinden tanınsın mı. Örnek yoksa null, cümle hazır sesle okunur.
    /// </summary>
    public Func<SpokenLine, bool, VoicePrompt?>? CharacterVoice { get; set; }

    /// <summary>Satırın önceden hazırlanmış sesi (bkz. <see cref="DubbingPack"/>); yoksa null, satır canlı seslendirilir.</summary>
    public Func<SpokenLine, SpeechAudio?>? Prepared { get; set; }
    /// <summary>İngilizce replik ve konuşmacıyla eşleşmiş kayıt; Türkçe çeviri değişse de aynı repliği bulur.</summary>
    public Func<SpokenLine, SpeechAudio?>? IndexedPrepared { get; set; }
    /// <summary>Strict imported-pack mode: unidentified speakers and missing takes stay silent.</summary>
    public Func<bool>? IndexedOnly { get; set; }

    /// <summary>Bulutta seslendirme (bkz. <see cref="ICloudVoice"/>); null dönerse satır her zamanki gibi okunur.</summary>
    public Func<SpokenLine, VoicePrompt?, Task<CloudSpeech?>>? Cloud { get; set; }
    /// <summary>Hazır sesi kimin ağzından kaydedildi (jason, lucia…).</summary>
    public Func<SpokenLine, string?>? PreparedWho { get; set; }
    /// <summary>Şu an konuşan ana karakter; bilinmiyorsa null.</summary>
    public Func<SpokenLine, VoicePrompt?, string?>? Role { get; set; }
    /// <summary>Altyazı (ekranda belirdiği an) geldikten sonra konuşanı tanımak için beklenen en uzun süre.</summary>
    private const int IdentifyWindowMs = 900;
    /// <summary>Bundan sonra tanınan ses sıradaki konuşmacıya ait sayılır.</summary>
    private const int IdentifyLateMs = 1400;

    /// <summary>Karakterin örneğiyle yapılan seslendirme sesi tutturamadı (bkz. <see cref="VoicePrompt.Matches"/>).</summary>
    public Action<VoicePrompt>? CharacterVoiceFailed { get; set; }

    private readonly HashSet<string> publishedPrompts = new(StringComparer.Ordinal);
    private SubtitleServer? promptsOn;

    /// <summary>Örnek altyazı sunucusunda yayınlanır (bir kez); pocket-tts oradan alır.</summary>
    private Uri PublishPrompt(VoicePrompt prompt)
    {
        lock (gate)
        {
            var current = server();
            if (!ReferenceEquals(promptsOn, current))
            {
                publishedPrompts.Clear();
                promptsOn = current;
            }
            if (publishedPrompts.Add(prompt.Path)) current.Publish(prompt.Wav, prompt.Path);
        }
        return new Uri($"http://127.0.0.1:{serverPort()}{prompt.Path}");
    }

    /// <summary>Satırın sesi: karakterin kendi sesi varsa o, yoksa hazır ses. Hata dublajı durdurmaz.</summary>
    private (Uri Url, string? Character, VoicePrompt? Prompt) VoiceUrl(SpokenLine line, Uri fallback, bool identify)
    {
        if (CharacterVoice is not { } find) return (fallback, null, null);
        try
        {
            return find(line, identify) is { } prompt ? (PublishPrompt(prompt), prompt.Character, prompt) : (fallback, null, null);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Log?.Invoke("dublaj-karakter-sesi-hatasi", 0, error.Message);
            return (fallback, null, null);
        }
    }

    /// <summary>
    /// Karakterin örneğiyle seslendirir; çıkan ses karakterin perdesinden çok saparsa (başka biri gibi) aynı karakterin
    /// olağan örneğiyle, o da tutmazsa hazır sesle yeniden okunur.
    /// </summary>
    private async Task<SpeechAudio> SpeakAsCharacterAsync(ISpeechSynthesizer engine, string text, Uri url, VoicePrompt? prompt, Uri stock)
    {
        var audio = await engine.SynthesizeAsync(text, url);
        while (prompt is not null && !prompt.Matches(audio))
        {
            CharacterVoiceFailed?.Invoke(prompt);
            prompt = prompt.Fallback;
            audio = await engine.SynthesizeAsync(text, prompt is null ? stock : PublishPrompt(prompt));
        }
        return audio;
    }
    /// <summary>Yeni bir karaktere ses verildi; ayarlara kaydedilir (arayüz iş parçacığında).</summary>
    public event Action<VoiceCast>? CastChanged;
    public event Action<string>? Failed;

    /// <summary>Model yüklenir, ilk cümle beklemesin.</summary>
    public void Prepare()
    {
        if (!model.IsInstalled || IndexedOnly?.Invoke() == true) return;
        PublishVoices();
        var engine = Synthesizer();
        _ = Task.Run(async () =>
        {
            try { await engine.StartAsync(); }
            catch (Exception error) { post(() => Failed?.Invoke(error.Message)); }
        });
    }

    public void Speak(IReadOnlyList<SpokenLine> lines)
    {
        if (lines.Count == 0) return;
        if (IndexedOnly?.Invoke() == true) Stop();
        PublishVoices();
        int number;
        lock (gate)
        {
            // Yeni altyazı geldiyse öncekilerin henüz çalınmamış cümleleri geç kalmıştır, atılır. Çalan cümle ise
            // yarıda kesilmez: hızlı sahnelerde her yeni satırda kesilen ses anlaşılmıyordu. Çalan biter bitmez
            // yeni satıra geçilir (önceden hazırlanmış eski cümle de atlanır).
            queue.Clear();
            foreach (var line in lines) queue.Enqueue((line, null));
            while (queue.Count > Backlog) queue.Dequeue();
            batch++;
            batchAt = Environment.TickCount64;
            busy = working;
            if (!working)
            {
                working = true;
                number = ++generation;
            }
            else number = 0;
        }
        Log?.Invoke("dublaj-sira", lines.Count, string.Join(" / ", lines.Select(line => $"[{line.Speaker ?? "?"}] " + (line.Turkish.Length > 0 ? line.Turkish : line.English))) + (busy ? "  (önceki cümle çalıyor)" : ""));
        if (number != 0) _ = Task.Run(() => RunAsync(number));
    }

    /// <summary>
    /// Dublaj zamanlaması günlüğü (tür, milisaniye, metin): sıraya giriş, cümlenin hazırlanma süresi, çalmaya başlama
    /// gecikmesi, atlanan cümleler. Gecikmenin nerede biriktiğini gerçek oyun verisiyle görmek için.
    /// </summary>
    public Action<string, long, string>? Log { get; set; }

    /// <summary>Son altyazının sıraya girdiği an (ms).</summary>
    private long batchAt;
    private bool busy;

    /// <summary>Ayarlardaki "Dinle": deneme her zaman bilgisayardan çalar, kullanıcı o an bilgisayarın başında.</summary>
    public void Preview(DubbingVoice voice)
    {
        Stop();
        PublishVoices();
        int number;
        lock (gate)
        {
            queue.Enqueue((new SpokenLine("Listen.", PreviewText), voice));
            working = true;
            number = ++generation;
        }
        _ = Task.Run(() => RunAsync(number));
    }

    public void Stop()
    {
        lock (gate)
        {
            queue.Clear();
            working = false;
            generation++;
            audio.Stop();
            server().StopSpeech();
        }
    }

    public async ValueTask DisposeAsync()
    {
        Stop();
        if (synthesizer is { } engine)
        {
            synthesizer = null;
            await engine.DisposeAsync();
        }
    }

    private ISpeechSynthesizer Synthesizer()
    {
        lock (gate) return synthesizer ??= model.CreateSynthesizer();
    }

    private async Task RunAsync(int number)
    {
        Task<(SpeechAudio Audio, bool Preview, int Batch, string Text, long QueuedAt)?>? next = Next(number);
        while (next is not null)
        {
            var result = await next;
            // Durdurulduysa hiçbir şey çalınmaz.
            if (number != Generation) return;
            if (result is not { } ready) break;
            // Bu cümle çalarken sonraki hazırlanır.
            next = Next(number);
            // Hazırlanırken yeni altyazı geldiyse bu eski cümle atlanır; ses ekrandaki satırın gerisinde kalmasın.
            bool stale;
            lock (gate) stale = !ready.Preview && ready.Batch != batch;
            if (stale)
            {
                Log?.Invoke("dublaj-atlandi", Environment.TickCount64 - ready.QueuedAt, ready.Text);
                continue;
            }
            if (!ready.Preview)
                Log?.Invoke("dublaj-caliyor", Environment.TickCount64 - ready.QueuedAt, $"{ready.Audio.Duration:F1} sn ses | {ready.Text}");
            await PlayAsync(ready.Audio, ready.Preview ? DubbingOutput.Computer : Output, number, ready.Batch, ready.Preview);
            if (number != Generation) return;
        }
        lock (gate)
        {
            if (number != generation) return;
            if (queue.Count == 0) { working = false; return; }
        }
        // Bir cümle seslendirilemediyse sıradakilerle sürer.
        await RunAsync(number);
    }

    private Task<(SpeechAudio, bool, int, string, long)?>? Next(int number)
    {
        SpokenLine line;
        DubbingVoice? preview;
        int lineBatch;
        long lineBatchAt;
        var backgrounds = new List<SpokenLine>();
        lock (gate)
        {
            // Geç başlayan eski döngü yeni altyazının cümlesini alıp atmasın.
            if (queue.Count == 0 || number != generation) return null;
            (line, preview) = queue.Dequeue();
            lineBatch = batch;
            lineBatchAt = batchAt;
            if (preview is null)
            {
                // Arka plan replikleri sıra beklemez, ana repliğin üstüne kısık sesle karışır. Sıradaki ilk replik arka
                // plansa ve ardından bir ana replik geliyorsa ana replik öne alınır.
                if (line.Background && queue.TryPeek(out var after) && after.Preview is null && !after.Line.Background)
                {
                    backgrounds.Add(line);
                    line = queue.Dequeue().Line;
                }
                while (backgrounds.Count < 2 && queue.TryPeek(out var next) && next.Preview is null && next.Line.Background)
                    backgrounds.Add(queue.Dequeue().Line);
            }
        }
        DubbingVoice voice;
        var backgroundVoices = new List<DubbingVoice>();
        if (preview is { } chosen)
        {
            voice = chosen;
        }
        else
        {
            var assigned = false;
            VoiceCast? copy = null;
            lock (gate)
            {
                voice = Cast.VoiceFor(line, out var newVoice);
                assigned |= newVoice;
                foreach (var background in backgrounds)
                {
                    backgroundVoices.Add(Cast.VoiceFor(background, out newVoice));
                    assigned |= newVoice;
                }
                if (assigned) copy = Cast.Copy();
            }
            if (copy is not null) post(() => CastChanged?.Invoke(copy));
        }
        // Yapay zekâ sahneye göre bir ton seçtiyse o, seçmediyse İngilizce metinden tahmin.
        string Text(SpokenLine spoken) => SpeechText.Prepare(spoken.Turkish, spoken.Emotion ?? SpeechEmotions.Guess(spoken.English));
        Uri Url(DubbingVoice chosenVoice) => new($"http://127.0.0.1:{serverPort()}/voices/{chosenVoice.FileName()}.wav");
        var text = Text(line);
        var url = Url(voice);
        var extra = backgrounds.Select((background, i) => (Text: Text(background), Url: Url(backgroundVoices[i]))).ToList();
        // Tek başına kalan arka plan repliği de kısık çalınır.
        var alone = preview is null && line.Background && extra.Count == 0;
        var logText = (line.Turkish.Length > 0 ? line.Turkish : line.English) + (extra.Count > 0 ? $"  (+{extra.Count} arka plan)" : "");
        var mainLine = line;
        var backgroundLines = backgrounds;
        var isPreview = preview is not null;
        return Task.Run<(SpeechAudio, bool, int, string, long)?>(async () =>
        {
            try
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                VoicePrompt? prompt = null;
                var stockUrl = url;
                // Önceden hazırlanmış ses varsa beklemeden o çalınır.
                SpeechAudio? prepared = null;
                if (!isPreview && IndexedPrepared is { } indexed)
                {
                    try { prepared = indexed(mainLine); }
                    catch (Exception error) when (error is not OutOfMemoryException) { Log?.Invoke("dublaj-indeks-ses-hatasi", 0, error.Message); }
                }
                var indexedRecording = prepared is not null;
                if (!isPreview && !indexedRecording && IndexedOnly?.Invoke() == true) return null;
                if (prepared is null && !isPreview && Prepared is { } find)
                {
                    try { prepared = find(mainLine); }
                    catch (Exception error) when (error is not OutOfMemoryException) { Log?.Invoke("dublaj-hazir-ses-hatasi", 0, error.Message); }
                }
                // Kısa cümleler ("Evet.", "Bu iyi mi?") herkesin ağzından çıkar: hazır ses ancak konuşan, sesin
                // kaydedildiği karakterse çalar; değilse bulut doğru karakterle okur ya da yan karakterse susar.
                // Uzun cümleler hikâyeye özgü, beklemeden çalar.
                // Uzunlarda yalnız beklemeden bir kez bakılır: başka bir ana karakter konuşuyorsa yine atlanır.
                if (!indexedRecording && prepared is not null && PreparedWho?.Invoke(mainLine) is { } savedWho && Role is { } role)
                {
                    var shortLine = DubbingPack.Key(mainLine.Turkish).Split(' ').Length <= 8;
                    var identify = mainLine.Speaker is null && !mainLine.Background;
                    var (_, _, speaking) = VoiceUrl(mainLine, url, identify);
                    while (shortLine && speaking is null && identify && Environment.TickCount64 - lineBatchAt < IdentifyWindowMs)
                    {
                        await Task.Delay(250);
                        if (number != Generation) return null;
                        (_, _, speaking) = VoiceUrl(mainLine, url, identify);
                    }
                    if (Environment.TickCount64 - lineBatchAt > IdentifyLateMs) speaking = null; // geç tanındı: artık sıradaki konuşuyor olabilir
                    var now = role(mainLine, speaking);
                    if (shortLine ? !string.Equals(now, savedWho, StringComparison.OrdinalIgnoreCase)
                                  : now is not null && !string.Equals(now, savedWho, StringComparison.OrdinalIgnoreCase))
                    {
                        Log?.Invoke("dublaj-hazir-atlandi", clock.ElapsedMilliseconds, $"[kayıt {savedWho}, konuşan {now ?? "yan"}] {mainLine.Turkish}");
                        prepared = null;
                    }
                }
                // Bulut (ElevenLabs): yalnız ana karakterler okunur; yan karakterler ve arka plan replikleri sessiz.
                // Bulut hazır değilse (null) satır her zamanki gibi okunur.
                if (prepared is null && !isPreview && Cloud is { } cloud)
                {
                    var identify = mainLine.Speaker is null && !mainLine.Background;
                    var (_, character, found) = VoiceUrl(mainLine, url, identify);
                    // Çeviri çoğu zaman altyazıyla aynı anda hazır, karakter henüz konuşmaya başlamamış: konuşan
                    // tanınamadıysa sesin birikmesi için kısa aralıklarla yeniden dinlenir (en çok ~1,2 sn).
                    while (found is null && identify && Environment.TickCount64 - lineBatchAt < IdentifyWindowMs)
                    {
                        await Task.Delay(250);
                        if (number != Generation) return null;
                        (_, character, found) = VoiceUrl(mainLine, url, identify);
                    }
                    // Geç tanınan ses çoğu zaman sıradaki konuşmacınındır (resepsiyonistin cümlesi Jason'ın sesiyle
                    // okunmuştu): pencere dışında tanınan kabul edilmez, satır sessiz kalır.
                    if (identify && found is not null && Environment.TickCount64 - lineBatchAt > IdentifyLateMs)
                    {
                        Log?.Invoke("dublaj-gec-tanindi", clock.ElapsedMilliseconds, $"[{found.Character}] {mainLine.Turkish}");
                        found = null;
                        character = null;
                    }
                    if (await cloud(mainLine, found) is { } spoken)
                    {
                        if (spoken.Audio is null)
                        {
                            Log?.Invoke("dublaj-yan-karakter", clock.ElapsedMilliseconds, $"[{spoken.Who} {character ?? "?"}] {mainLine.Turkish}");
                            return null;
                        }
                        var cloudAudio = spoken.Audio.Tightened();
                        logText = $"[bulut {spoken.Who}{(character is null ? "" : " " + character)}] {mainLine.Turkish}";
                        Log?.Invoke("dublaj-hazirlandi", clock.ElapsedMilliseconds, $"{cloudAudio.Duration:F1} sn ses | {logText}");
                        return (cloudAudio, false, lineBatch, logText, lineBatchAt);
                    }
                }
                if (prepared is not null) logText = "[hazır] " + logText;
                // Karakterin kendi sesi: adı varsa adından, yoksa son konuşmanın sesinden tanınır (yalnız ana replik).
                else if (!isPreview)
                {
                    var (cloneUrl, character, found) = VoiceUrl(mainLine, url, identify: mainLine.Speaker is null && !mainLine.Background);
                    url = cloneUrl;
                    prompt = found;
                    if (character is not null) logText = $"[{character}] " + logText;
                    for (var i = 0; i < extra.Count; i++)
                        extra[i] = (extra[i].Text, VoiceUrl(backgroundLines[i], extra[i].Url, identify: false).Url);
                }
                if (prepared is not null)
                    for (var i = 0; i < extra.Count; i++)
                        extra[i] = (extra[i].Text, VoiceUrl(backgroundLines[i], extra[i].Url, identify: false).Url);
                if (prepared is null && !model.IsInstalled) return null;
                var main = prepared is not null ? Task.FromResult(prepared) : SpeakAsCharacterAsync(Synthesizer(), text, url, prompt, stockUrl);
                var others = extra.Select(async (item, i) =>
                {
                    try
                    {
                        if (IndexedPrepared?.Invoke(backgroundLines[i]) is { } recording) return recording;
                        if (IndexedOnly?.Invoke() == true) return null;
                        return model.IsInstalled ? (await Synthesizer().SynthesizeAsync(item.Text, item.Url)).Tightened() : null;
                    }
                    // Arka plan seslendirilemediyse ana replik yine çalınır.
                    catch { return null; }
                }).ToList();
                var audio = indexedRecording ? await main : (await main).Tightened();
                foreach (var background in await Task.WhenAll(others))
                    if (background is not null) audio = audio.MixedWith(background);
                if (alone) audio = audio.Scaled(0.6f);
                if (preview is null) Log?.Invoke("dublaj-hazirlandi", clock.ElapsedMilliseconds, $"{audio.Duration:F1} sn ses | {logText}");
                return (audio, preview is not null, lineBatch, logText, lineBatchAt);
            }
            // Motor ne olursa olsun (pocket-tts, Windows sesi) bir cümlenin hatası dublajı durdurmaz.
            catch (Exception error)
            {
                post(() => Failed?.Invoke(error.Message));
                return null;
            }
        });
    }

    private async Task PlayAsync(SpeechAudio speech, DubbingOutput output, int number, int lineBatch, bool preview)
    {
        var wav = speech.ToWav();
        var milliseconds = (int)(speech.Duration * 1000);
        lock (gate)
        {
            // Stop/new-caption and playback dispatch must be atomic: an obsolete worker must never start
            // playing after the stop message for a newer line has already been sent.
            if (number != generation || (!preview && lineBatch != batch)) return;
            if (output == DubbingOutput.Tv) server().SendSpeech(wav, milliseconds);
            else audio.Play(wav);
        }
        await Task.Delay(milliseconds + (output == DubbingOutput.Tv ? 250 : 60));
    }

    /// <summary>pocket-tts sesleri altyazı sunucusundan alır (<c>/voices/&lt;ad&gt;.wav</c>).</summary>
    private void PublishVoices()
    {
        var current = server();
        if (ReferenceEquals(publishedOn, current) || !model.IsInstalled) return;
        foreach (var voice in DubbingVoices.All)
        {
            // Windows sesinin örnek dosyası yok; ses türü adresin adından anlaşılır.
            var file = model.VoiceFile(voice);
            if (file.Length > 0) current.Publish(file, $"/voices/{voice.FileName()}.wav");
        }
        publishedOn = current;
    }
}

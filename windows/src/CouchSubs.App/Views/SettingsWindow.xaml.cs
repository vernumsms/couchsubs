// SPDX-License-Identifier: AGPL-3.0-only

using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Navigation;
using CouchSubs.Core;
using CouchSubs.Shell;

namespace CouchSubs.App.Views;

public partial class SettingsWindow : Window
{
    private static readonly (string Code, string Name)[] Languages =
        [("en", "English"), ("ja", "Japanese"), ("de", "German"), ("fr", "French"), ("es", "Spanish")];

    /// <summary>Ek bölgeler ilk açıldığında (sağ üst köşe, sağ alt köşe, ekranın ortası) bu alanlarla başlar.</summary>
    private static readonly CropRegion[] ExtraDefaults = [new(0.05, 0.28, 0.60, 0.97), new(0.72, 0.95, 0.60, 0.97), new(0.35, 0.65, 0.30, 0.70)];

    private readonly AppController controller;
    private bool loading = true;
    /// <summary>Çerçevesi düzenlenen bölge: 0 altyazı, 1, 2 ve 3 ek bölgeler.</summary>
    private int area;

    internal SettingsWindow(AppController controller)
    {
        this.controller = controller;
        InitializeComponent();
        var settings = controller.Settings;
        TextSize.Value = Math.Clamp(settings.Style.FontSize, TextSize.Minimum, TextSize.Maximum);
        TextSizeValue.Text = ((int)TextSize.Value).ToString();
        Position.Value = settings.Style.BottomPercent;
        Placement.SelectedItem = Placement.Items.Cast<ComboBoxItem>().First(item => (string)item.Tag == settings.Style.Placement.ToString());
        ShowPlacement(settings.Style.Placement);
        BackgroundOpacity.Value = settings.Style.Background;
        Bold.IsChecked = settings.Style.Bold;
        Theme.SelectedItem = Theme.Items.Cast<ComboBoxItem>().First(item => (string)item.Tag == settings.Style.Theme.ToString());
        // Yalnız çeviri modeli olan diller listelenir; tek dil varsa seçim gösterilmez.
        foreach (var (code, name) in Languages.Where(l => controller.SupportsLanguage(l.Code)))
            GameLanguage.Items.Add(new ComboBoxItem { Content = Localizer.Current[name], Tag = code, IsSelected = code == settings.SourceLanguage });
        LanguageCard.Visibility = GameLanguage.Items.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        (settings.FreeAreaTarget switch { ResultTarget.Pc => FreePc, ResultTarget.Both => FreeBoth, _ => FreeTv }).IsChecked = true;
        Region.Frame = controller.LastFrame;
        ObsAddress.Text = $"http://localhost:{controller.ServerPort}/obs";
        ShowArea(0);
        // Num 8: oyunun o anki görüntüsü önizlemeye alınır.
        controller.SnapshotRequested += OnSnapshot;
        Closed += (_, _) => controller.SnapshotRequested -= OnSnapshot;
        Dubbing.Attach(controller);
        ShowDeepL();
        if (controller.HasDeepLKey) _ = ShowDeepLUsageAsync();
        ShowAi();
        AiModel.SelectedItem = AiModel.Items.Cast<ComboBoxItem>().FirstOrDefault(item => (string)item.Tag == settings.AiModel)
                               ?? AiModel.Items[0];
        InstantOn.IsChecked = settings.InstantSubtitles;
        ReadyGameOn.IsChecked = settings.ReadyGameSubtitles;
        GamePackStatus.DataContext = controller;
        ListenOn.IsChecked = settings.ListenToGame;
        ListenCard.Visibility = controller.GameSpeechAvailable ? Visibility.Visible : Visibility.Collapsed;
        GameName.Text = settings.GameName;
        GameNotes.Text = settings.GameNotes;
        (settings.Source == GameSource.XboxApp ? SourceXbox : SourcePlayStation).IsChecked = true;
        WindowTitle.Text = settings.WindowTitle;
        loading = false;
    }

    private void ShowAi()
    {
        var saved = controller.HasAiKey;
        AiNewKey.Visibility = saved ? Visibility.Collapsed : Visibility.Visible;
        AiSaved.Visibility = saved ? Visibility.Visible : Visibility.Collapsed;
        var wasLoading = loading;
        loading = true;
        AiOn.IsChecked = controller.Settings.AiTranslation;
        loading = wasLoading;
    }

    private void ShowAiStatus(OnlineKeyCheck check)
    {
        AiStatus.Visibility = Visibility.Visible;
        AiStatus.Text = check.State switch
        {
            OnlineKeyState.Valid => Localizer.Current["Key works. Lines are now refined by Claude."],
            OnlineKeyState.QuotaExceeded => Localizer.Current["Your Anthropic account has no credit left. Until you add credit, the translation model on this computer translates."],
            OnlineKeyState.Invalid => Localizer.Current["Anthropic did not accept this key. Copy it again from console.anthropic.com."],
            _ => Localizer.Current["Anthropic could not be reached. Check your internet connection."],
        };
    }

    private async void OnAiSave(object sender, RoutedEventArgs e)
    {
        AiSave.IsEnabled = false;
        try
        {
            var check = await controller.SetAiKeyAsync(AiKey.Password);
            ShowAiStatus(check);
            if (controller.HasAiKey) AiKey.Clear();
            ShowAi();
        }
        finally
        {
            AiSave.IsEnabled = true;
        }
    }

    private void OnAiToggle(object sender, RoutedEventArgs e) => Update(s => s with { AiTranslation = AiOn.IsChecked == true });

    private void OnAiModel(object sender, SelectionChangedEventArgs e)
    {
        if (AiModel.SelectedItem is ComboBoxItem { Tag: string model }) Update(s => s with { AiModel = model });
    }

    private void OnAiRemove(object sender, RoutedEventArgs e)
    {
        controller.RemoveAiKey();
        AiStatus.Visibility = Visibility.Collapsed;
        ShowAi();
    }

    private async void OnListenToggle(object sender, RoutedEventArgs e)
    {
        if (loading) return;
        var on = ListenOn.IsChecked == true;
        if (on && !controller.GameSpeechInstalled)
        {
            ListenOn.IsEnabled = false;
            ListenStatus.Visibility = Visibility.Visible;
            try
            {
                await controller.DownloadGameSpeechAsync(new Progress<double>(value =>
                    ListenStatus.Text = string.Format(Localizer.Current["Downloading the speech model… {0:0}%"], value * 100)));
            }
            catch (Exception error) when (error is System.Net.Http.HttpRequestException or System.IO.IOException or System.IO.InvalidDataException
                                              or TaskCanceledException or UnauthorizedAccessException)
            {
                ListenStatus.Text = Localizer.Current["The speech model could not be downloaded. Check the internet connection and try again."];
                loading = true;
                ListenOn.IsChecked = false;
                loading = false;
                ListenOn.IsEnabled = true;
                return;
            }
            ListenOn.IsEnabled = true;
        }
        Update(s => s with { ListenToGame = on });
        ListenStatus.Visibility = Visibility.Visible;
        ListenStatus.Text = controller.IsRunning
            ? Localizer.Current["Stop and start translating again for this to take effect."]
            : on ? Localizer.Current["Ready. Game speech is listened to when you start translating."] : "";
    }

    private void OnSourceChanged(object sender, RoutedEventArgs e)
    {
        if (loading) return;
        var source = sender == SourceXbox ? GameSource.XboxApp : GameSource.PlayStation;
        if (source != controller.Settings.Source) Update(s => s with { Source = source });
    }

    private void OnWindowTitleChanged(object sender, RoutedEventArgs e)
    {
        var title = WindowTitle.Text.Trim();
        if (title.Length > 0 && title != controller.Settings.WindowTitle) Update(s => s with { WindowTitle = title });
    }

    private void OnGameChanged(object sender, RoutedEventArgs e)
    {
        var name = GameName.Text.Trim();
        var notes = GameNotes.Text.Trim();
        if (name != controller.Settings.GameName || notes != controller.Settings.GameNotes)
            Update(s => s with { GameName = name, GameNotes = notes });
    }

    private void OnInstantToggle(object sender, RoutedEventArgs e) => Update(s => s with { InstantSubtitles = InstantOn.IsChecked == true });
    private void OnReadyGameToggle(object sender, RoutedEventArgs e) => Update(s => s with { ReadyGameSubtitles = ReadyGameOn.IsChecked == true });

    private void ShowDeepL()
    {
        var saved = controller.HasDeepLKey;
        DeepLNewKey.Visibility = saved ? Visibility.Collapsed : Visibility.Visible;
        DeepLSaved.Visibility = saved ? Visibility.Visible : Visibility.Collapsed;
        var wasLoading = loading;
        loading = true;
        DeepLOn.IsChecked = controller.Settings.OnlineTranslation;
        loading = wasLoading;
    }

    private void ShowDeepLStatus(OnlineKeyCheck check)
    {
        DeepLStatus.Visibility = Visibility.Visible;
        DeepLStatus.Text = check.State switch
        {
            OnlineKeyState.Valid => Localizer.Current.Format("This month: %1$@ of %2$@ characters used.",
                check.Used.ToString("N0"), check.Limit.ToString("N0")),
            OnlineKeyState.QuotaExceeded => Localizer.Current["This month's DeepL limit is used up. Until it renews, the translation model on this computer translates."],
            OnlineKeyState.Invalid => Localizer.Current["DeepL did not accept this key. Copy it again from your DeepL account page."],
            _ => Localizer.Current["DeepL could not be reached. Check your internet connection."],
        };
    }

    private async Task ShowDeepLUsageAsync() => ShowDeepLStatus(await controller.CheckDeepLKeyAsync());

    private async void OnDeepLSave(object sender, RoutedEventArgs e)
    {
        DeepLSave.IsEnabled = false;
        try
        {
            var check = await controller.SetDeepLKeyAsync(DeepLKey.Password);
            ShowDeepLStatus(check);
            if (controller.HasDeepLKey) DeepLKey.Clear();
            ShowDeepL();
        }
        finally
        {
            DeepLSave.IsEnabled = true;
        }
    }

    private void OnDeepLToggle(object sender, RoutedEventArgs e) => Update(s => s with { OnlineTranslation = DeepLOn.IsChecked == true });

    private void OnDeepLRemove(object sender, RoutedEventArgs e)
    {
        controller.RemoveDeepLKey();
        DeepLStatus.Visibility = Visibility.Collapsed;
        ShowDeepL();
    }

    private void OnLink(object sender, RequestNavigateEventArgs e) =>
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });

    /// <summary>Sekmelerin sırası: Altyazı, Çeviri, Oyun, Dublaj, Gelişmiş.</summary>
    public const int GameTab = 2;

    public static void Open(Window? owner, AppController controller, int tab = 0)
    {
        var window = new SettingsWindow(controller) { Owner = owner };
        window.Tabs.SelectedIndex = tab;
        window.ShowDialog();
    }

    private void Update(Func<UserSettings, UserSettings> change)
    {
        if (!loading) controller.Settings = change(controller.Settings);
    }

    private void OnTextSize(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (loading) return;
        var size = (int)Math.Round(e.NewValue);
        TextSizeValue.Text = size.ToString();
        Update(s => s with { Style = s.Style with { FontSize = size } });
    }

    private void OnFreeTarget(object sender, RoutedEventArgs e)
    {
        if (loading || sender is not RadioButton { Tag: string tag }) return;
        var target = Enum.Parse<ResultTarget>(tag);
        Update(s => s with { FreeAreaTarget = target });
    }

    /// <summary>Önizlemeyi oyunun şu anki görüntüsüyle yeniler (çerçeve olduğu gibi kalır).</summary>
    private void OnRefresh(object sender, RoutedEventArgs e) => Region.Frame = controller.LastFrame;

    private void OnSnapshot() => Dispatcher.Invoke(() => Region.Frame = controller.LastFrame);

    private void OnPosition(object sender, RoutedPropertyChangedEventArgs<double> e) =>
        Update(s => s with { Style = s.Style with { BottomPercent = (int)Math.Round(e.NewValue) } });

    private void OnPositionStart(object sender, System.Windows.Input.MouseButtonEventArgs e) => controller.SendTestSubtitle();

    private void OnPlacement(object sender, SelectionChangedEventArgs e)
    {
        if (Placement.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        var placement = Enum.Parse<SubtitlePlacement>(tag);
        ShowPlacement(placement);
        Update(s => s with { Style = s.Style with { Placement = placement } });
    }

    /// <summary>Elle ayarlanan yükseklik yalnız sabit yerleşimde anlamlıdır.</summary>
    private void ShowPlacement(SubtitlePlacement placement)
    {
        var isFixed = placement == SubtitlePlacement.Fixed;
        FixedPanel.Visibility = isFixed ? Visibility.Visible : Visibility.Collapsed;
        FollowsHint.Visibility = isFixed ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnBackground(object sender, RoutedPropertyChangedEventArgs<double> e) =>
        Update(s => s with { Style = s.Style with { Background = (int)Math.Round(e.NewValue) } });

    private void OnTheme(object sender, SelectionChangedEventArgs e)
    {
        if (Theme.SelectedItem is not ComboBoxItem { Tag: string tag } || !Enum.TryParse<SubtitleTheme>(tag, out var theme)) return;
        Update(s => s with { Style = s.Style with { Theme = theme } });
    }

    private void OnBold(object sender, RoutedEventArgs e) =>
        Update(s => s with { Style = s.Style with { Bold = Bold.IsChecked == true } });

    private void OnLanguage(object sender, SelectionChangedEventArgs e)
    {
        if (GameLanguage.SelectedItem is ComboBoxItem { Tag: string code }) Update(s => s with { SourceLanguage = code });
    }

    private void OnRegion(object? sender, CropRegion region)
    {
        var slot = area;
        Update(s => slot == 0 ? s with { Region = region } : s.WithExtraRegion(slot, region));
    }

    private void OnArea(object sender, RoutedEventArgs e)
    {
        if (!loading && sender is RadioButton { Tag: string tag }) ShowArea(int.Parse(tag));
    }

    /// <summary>Seçilen bölgenin çerçevesini gösterir; ek bölge kapalıysa çerçeve düzenlenemez.</summary>
    private void ShowArea(int slot)
    {
        area = slot;
        var wasLoading = loading;
        loading = true;
        var text = Localizer.Current;
        var settings = controller.Settings;
        if (slot == 0)
        {
            UseArea.Visibility = Visibility.Collapsed;
            ExtraTargetPanel.Visibility = Visibility.Collapsed;
            Region.IsEnabled = true;
            Region.DefaultRegion = new CropRegion();
            Region.ShowRegion(settings.Region);
            AreaHint.Text = text["Drag on the picture to draw the area where the game shows its subtitles. Drag the edges to resize it, or the inside to move it."];
        }
        else
        {
            var extra = settings.ExtraRegion(slot);
            UseArea.Visibility = Visibility.Visible;
            UseArea.IsChecked = extra is not null;
            ExtraTargetPanel.Visibility = Visibility.Visible;
            (settings.ExtraTarget(slot) switch { ResultTarget.Pc => ExtraPc, ResultTarget.Both => ExtraBoth, _ => ExtraTv }).IsChecked = true;
            Region.IsEnabled = extra is not null;
            Region.DefaultRegion = ExtraDefaults[slot - 1];
            Region.ShowRegion(extra ?? ExtraDefaults[slot - 1]);
            AreaHint.Text = text["Draw the area to translate, for example a quest panel. While you play, press its key (Num 1, 2 or 3) to read and translate it once. Choose where the result shows. It works even when CouchSubs is in the background."];
        }
        loading = wasLoading;
    }

    private void OnExtraTarget(object sender, RoutedEventArgs e)
    {
        if (loading || area == 0 || sender is not RadioButton { Tag: string tag }) return;
        var slot = area;
        var target = Enum.Parse<ResultTarget>(tag);
        Update(s => s.WithExtraTarget(slot, target));
    }

    private void OnUseArea(object sender, RoutedEventArgs e)
    {
        if (loading || area == 0) return;
        var on = UseArea.IsChecked == true;
        Region.IsEnabled = on;
        var slot = area;
        var region = Region.Region;
        Update(s => s.WithExtraRegion(slot, on ? region : null));
    }

    private void OnTest(object sender, RoutedEventArgs e) => controller.SendTestSubtitle();

    private void OnAbout(object sender, RoutedEventArgs e) => AboutWindow.Open(this);

    private void OnReset(object sender, RoutedEventArgs e)
    {
        var text = Localizer.Current;
        var answer = MessageBox.Show(this, text["The saved PS5, account and TV connection will be removed."], text["Set up again?"],
            MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.OK) return;
        controller.ResetSetup();
        Close();
    }

    private void OnDone(object sender, RoutedEventArgs e) => Close();

    private void OnObsCopy(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(ObsAddress.Text);
            ObsCopy.Content = Localizer.Current["Copied"];
        }
        catch (System.Runtime.InteropServices.COMException) { }
    }
}

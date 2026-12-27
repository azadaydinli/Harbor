using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Velopack;
using Velopack.Sources;
using Windows.Graphics;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Harbor;

public sealed class MainWindow : Window
{
    private readonly NavigationView _navigation;
    private readonly NavigationViewItem _composerItem;
    private readonly ChatComposerPage _composer;
    private readonly WhatsAppTransferPage _transfer;
    private readonly SemaphoreSlim _dialog = new(1, 1);

    public MainWindow()
    {
        Title = "Harbor";
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "app.ico"));

        _composer = new ChatComposerPage(this);
        _transfer = new WhatsAppTransferPage(this);
        var data = Ui.Shell("Data Transfer", null,
            Ui.ComingSoon("\uE8B7", "Şəkillər, videolar, səs yazıları və cihazın bütün əlçatan yaddaşı."));

        static NavigationViewItem Item(string text, string glyph, object? page) =>
            new() { Content = text, Icon = new FontIcon { Glyph = glyph }, Tag = page };
        var transferItem = Item("WhatsApp Transfer", "\uE8BD", _transfer);
        _composerItem = Item("Chat Composer", "\uE70F", _composer);
        var about = Item("Haqqında", "\uE946", null);
        about.SelectsOnInvoked = false;

        _navigation = new NavigationView
        {
            PaneDisplayMode = NavigationViewPaneDisplayMode.Auto, OpenPaneLength = 240,
            IsSettingsVisible = false, IsBackButtonVisible = NavigationViewBackButtonVisible.Collapsed,
            MenuItems =
            {
                new NavigationViewItemHeader { Content = "Köçürmə" }, Item("Data Transfer", "\uE8B7", data), transferItem,
                new NavigationViewItemHeader { Content = "Söhbətlər" }, _composerItem
            },
            FooterMenuItems = { about }
        };
        _navigation.SelectionChanged += (_, e) => _navigation.Content = (e.SelectedItem as NavigationViewItem)?.Tag;
        _navigation.ItemInvoked += async (_, e) => { if (e.InvokedItemContainer == about) await ShowAboutAsync(); };

        var root = new Grid { Children = { _navigation } };
        if (MicaController.IsSupported()) SystemBackdrop = new MicaBackdrop();
        else root.Background = (Brush)Application.Current.Resources["ApplicationPageBackgroundThemeBrush"];
        root.Loaded += (_, _) =>
        {
            var scale = root.XamlRoot.RasterizationScale;
            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
            var (width, height) = (Math.Min((int)(1080 * scale), area.Width), Math.Min((int)(700 * scale), area.Height));
            AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2, width, height));
            _ = CheckForUpdatesAsync();
        };
        Content = root;
        Ui.MatchTitleBar(this, root);
        _navigation.SelectedItem = transferItem;
        Closed += (_, _) => { _transfer.Close(); _composer.Processor.Close(); };
    }

    public void Compose(BackupChat chat, WhatsAppStore store, string ownerName, string ownerPhone)
    {
        _navigation.SelectedItem = _composerItem;
        _ = _composer.Processor.OpenAsync(chat, store, ownerName, ownerPhone);
    }

    // MARK: - Dialogs and pickers

    /// Windows allows one open dialog at a time; later ones wait their turn.
    public async Task<bool> ShowAsync(string title, object content, string? primary = null, string close = "Bağla")
    {
        await _dialog.WaitAsync();
        try
        {
            var dialog = new ContentDialog
            {
                Title = title, Content = content is string text ? new ScrollViewer { Content = Ui.Text(text) } : content,
                PrimaryButtonText = primary ?? "", CloseButtonText = close, XamlRoot = Content.XamlRoot,
                DefaultButton = primary is null ? ContentDialogButton.Close : ContentDialogButton.Primary
            };
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        finally { _dialog.Release(); }
    }

    public async Task<string?> PickFolderAsync(PickerLocationId start = PickerLocationId.DocumentsLibrary)
    {
        var picker = new FolderPicker { SuggestedStartLocation = start, FileTypeFilter = { "*" } };
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        return (await picker.PickSingleFolderAsync())?.Path;
    }

    public async Task<Windows.Storage.StorageFile?> PickFileAsync(string extension)
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.Downloads, FileTypeFilter = { extension } };
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        return await picker.PickSingleFileAsync();
    }

    private async Task ShowAboutAsync()
    {
        var version = Environment.ProcessPath is { } path
            ? System.Diagnostics.FileVersionInfo.GetVersionInfo(path).ProductVersion?.Split('+')[0] : null;
        await ShowAsync("Harbor", $"Versiya {version}\n\nAzad Aydınlı\nazad.aydinli@gmail.com");
    }

    // MARK: - Auto-update

    private async Task CheckForUpdatesAsync()
    {
        try
        {
            // Own channel: legacy WA Export builds (WAExport package) share this repo on the "win" channel.
            var manager = new UpdateManager(new GithubSource("https://github.com/azadaydinli/harbor", null, false),
                new UpdateOptions { ExplicitChannel = "harbor" });
            if (await manager.CheckForUpdatesAsync() is not { } update) return;
            if (!await ShowAsync("Yeni versiya mövcuddur",
                    $"Versiya {update.TargetFullRelease.Version} mövcuddur. İndi yeniləmək istəyirsiniz?", "Yenilə", "Sonra")) return;

            var bar = new ProgressBar { Maximum = 100, Width = 320 };
            var dialog = new ContentDialog { Title = "Yenilənir", Content = bar, XamlRoot = Content.XamlRoot };
            _ = dialog.ShowAsync();
            await manager.DownloadUpdatesAsync(update, p => DispatcherQueue.TryEnqueue(() => bar.Value = p));
            dialog.Hide();
            manager.ApplyUpdatesAndRestart(update);
        }
        catch { }      // offline or running outside an installation
    }
}

using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace Harbor;

/// iPhone → chats → export, or one chat into Chat Composer.
public sealed class WhatsAppTransferPage : UserControl
{
    private readonly MainWindow _window;
    private readonly ContentControl _body = new()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch
    };
    private readonly SelectorBarItem _iPhone = new() { Text = "iPhone" };
    private readonly SelectorBarItem _android = new() { Text = "Android" };
    private readonly SelectorBar _platform;
    private readonly DispatcherTimer _watch = new() { Interval = TimeSpan.FromSeconds(2) };

    private UIElement _iPhoneView = new Grid();
    private DeviceBackup? _backup;
    private CancellationTokenSource? _export;
    private BackupArchive? _archive;
    private List<(WhatsAppStore Store, List<BackupChat> Chats)> _apps = [];
    private string _ownerName = "", _ownerPhone = "";

    public WhatsAppTransferPage(MainWindow window)
    {
        _window = window;
        _platform = new SelectorBar { Items = { _iPhone, _android }, SelectedItem = _iPhone };
        _platform.SelectionChanged += (_, _) => Refresh();
        Content = Ui.Shell("WhatsApp Transfer", _platform, _body);
        _watch.Tick += async (_, _) => await FindDevicesAsync();
        Loaded += (_, _) => { if (_watching) _watch.Start(); };
        Unloaded += (_, _) => _watch.Stop();
        ShowSource();
    }

    public void Close()
    {
        _watch.Stop();
        _backup?.Cancel();
        _export?.Cancel();
        _archive?.Dispose();
    }

    private void Show(UIElement view)
    {
        _iPhoneView = view;
        Refresh();
    }

    private void Refresh() => _body.Content = _platform.SelectedItem == _android
        ? Ui.ComingSoon("\uE8EA", "Android telefonlardan WhatsApp köçürməsi.") : _iPhoneView;

    private async Task ShowErrorAsync(Exception error) => await _window.ShowAsync("Xəta", error.Message);

    // MARK: - Devices and backups

    private sealed record FoundDevice(ConnectedDevice Connection, DeviceInfo? Info, string Problem);

    private readonly StackPanel _deviceCards = Ui.Stack(4);
    private List<FoundDevice> _devices = [];
    private bool _watching, _searching;
    private string? _shown;

    private void ShowSource()
    {
        _archive?.Dispose();
        _archive = null;
        _apps = [];

        var backups = Ui.Stack(4);
        foreach (var backup in BackupLibrary.Saved())
            backups.Children.Add(Ui.SettingsCard("\uE81C", backup.DeviceName,
                $"iOS {backup.SystemVersion} · {backup.Date:dd.MM.yyyy HH:mm} · {Size(backup.Size)}",
                Ui.Row(8, Ui.Button("Aç", () => Open(backup.Folder)), Ui.Button("Sil", () => Delete(backup)))));
        backups.Children.Add(Ui.SettingsCard("\uE8B7", "Hazır backup", "Apple Devices və ya iTunes ilə alınmış iPhone backup qovluğu",
            Ui.Button("Qovluq seç…", ChooseBackup)));

        (_deviceCards.Parent as Panel)?.Children.Remove(_deviceCards);
        _shown = null;
        Show(Ui.Page(Ui.Stack(24, Ui.Section("Qoşulmuş cihaz", _deviceCards), Ui.Section("Backup-lar", backups))));
        _watching = true;
        _watch.Start();
        _ = FindDevicesAsync();
    }

    private void StopWatching()
    {
        _watching = false;
        _watch.Stop();
    }

    private async Task FindDevicesAsync()
    {
        if (_searching) return;
        _searching = true;
        var known = _devices.Where(d => d.Info is not null).ToDictionary(d => d.Connection);
        var (devices, serviceMissing) = await Task.Run(() =>
        {
            try
            {
                return (UsbMux.Devices().Select(connection =>
                {
                    if (known.TryGetValue(connection, out var device)) return device;
                    try { return new FoundDevice(connection, DeviceInfo.Read(connection), ""); }
                    catch (Exception e) { return new FoundDevice(connection, null, e.Message); }
                }).ToList(), false);
            }
            catch (HarborException e) { return (new List<FoundDevice>(), e.Error == HarborError.AppleServiceMissing); }
        });
        _searching = false;
        _devices = devices;

        var state = serviceMissing ? "missing" : string.Join("|", devices.Select(d => $"{d.Connection}{d.Info?.Name}{d.Problem}"));
        if (state == _shown) return;
        _shown = state;
        _deviceCards.Children.Clear();
        if (serviceMissing)
        {
            var store = Ui.Button("Microsoft Store (tövsiyə olunur)", GetAppleApp, accent: true);
            var direct = AppleSupport.IsAvailable ? Ui.Button("Birbaşa yüklə", () => InstallAppleSupport()) : null;
            foreach (var button in new[] { store, direct }) if (button is not null) button.HorizontalAlignment = HorizontalAlignment.Stretch;
            _deviceCards.Children.Add(Ui.SettingsCard("\uE7BA", "Apple drayveri lazımdır",
                $"Microsoft Store: {AppleApp.Name} proqramını quraşdırıb bir dəfə açın."
                    + (direct is null ? "" : "\nBirbaşa: drayver Apple-ın serverindən yüklənir (38 MB), admin şifrəsi lazımdır."),
                Ui.Stack(8, store, direct)));
            return;
        }
        if (devices.Count == 0)
            _deviceCards.Children.Add(Ui.SettingsCard("\uE8EA", "iPhone qoşulmayıb",
                "iPhone-u kabellə qoşun, kilidini açın və \"Etibar et\" seçin.", new ProgressRing { Width = 20, Height = 20 }));
        foreach (var device in devices)
        {
            var read = Ui.Button("Söhbətləri oxu", () => BackUp(device.Connection), accent: true);
            read.IsEnabled = device.Info?.Apps.Count > 0;
            var summary = device.Info is not { } info ? device.Problem
                : $"iOS {info.SystemVersion} · " + (info.Apps.Count == 0 ? "WhatsApp quraşdırılmayıb" : string.Join(" · ", info.Apps.Select(a => a.Title)));
            _deviceCards.Children.Add(Ui.SettingsCard("\uE8EA", device.Info?.Name ?? "iPhone", summary, read));
        }
    }

    /// Apple Devices needs Windows 10 22H2; iTunes brings the same service to older versions.
    private static (string Name, string StoreId) AppleApp => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19045)
        ? ("Apple Devices", "9NP83LWLPZ9K") : ("iTunes", "9PB2MZ1ZMB1S");

    private static async void GetAppleApp()
    {
        var store = new Uri($"ms-windows-store://pdp/?ProductId={AppleApp.StoreId}");
        var hasStore = await Windows.System.Launcher.QueryUriSupportAsync(store, Windows.System.LaunchQuerySupportType.Uri)
            == Windows.System.LaunchQuerySupportStatus.Available;
        // LTSC editions have no Store, but iTunes also comes as an ordinary installer.
        await Windows.System.Launcher.LaunchUriAsync(hasStore ? store : new Uri("https://www.apple.com/itunes/"));
    }

    /// Downloads Apple's package, or takes a copy that the user brought, and runs it.
    private async void InstallAppleSupport(string? file = null)
    {
        StopWatching();
        var cancel = _export = new CancellationTokenSource();
        var downloaded = "";
        string title = "Quraşdırılmadı", message;
        var offerFile = false;
        try
        {
            if (file is null)
            {
                var bar = new ProgressBar { Width = 320, Maximum = 1 };
                Show(Ui.Status("\uE896", "Apple drayveri yüklənir", "", bar, Ui.Button("Dayandır", cancel.Cancel)));
                file = downloaded = await AppleSupport.DownloadAsync(new Progress<double>(value => bar.Value = value), cancel.Token);
            }
            Show(Ui.Status("\uE72E", "Apple drayveri quraşdırılır", "Windows admin şifrəsini soruşacaq.", new ProgressRing()));
            var code = await AppleSupport.InstallAsync(file);
            (title, message) = code switch
            {
                0 => ("Apple drayveri quraşdırıldı", "iPhone-un kabelini çıxarıb yenidən qoşun və telefonda \"Etibar et\" seçin."),
                1641 or 3010 => ("Apple drayveri quraşdırıldı", "Kompüteri yenidən başladın, sonra iPhone-u qoşun."),
                1602 => (title, "Quraşdırma dayandırıldı."),
                1625 => (title, "Bu kompüterin siyasəti quraşdırmaya icazə vermir. İT şöbəsinə müraciət edin."),
                _ => (title, $"Admin şifrəsi daxil edilməyib və ya Windows quraşdırmanı tamamlaya bilməyib (kod {code}).")
            };
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { message = ""; }
        catch (InvalidDataException)
        {
            message = $"Bu, Harbor-un tanıdığı {AppleSupport.FileName} faylı deyil və ya fayl zədələnib.";
            offerFile = true;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException)
        {
            message = $"Fayl Apple-ın serverindən yüklənmədi. Başqa kompüterdə bu ünvandan yükləyib USB ilə gətirə bilərsiniz:\n\n{AppleSupport.Url}";
            offerFile = true;
        }
        catch (Exception e) { message = e.Message; }
        finally
        {
            _export = null;
            if (downloaded.Length > 0) try { File.Delete(downloaded); } catch (IOException) { }
        }
        ShowSource();
        if (message.Length == 0) return;
        if (!offerFile) await _window.ShowAsync(title, message);
        else if (await _window.ShowAsync(title, message, "Fayl seç…") && await _window.PickFileAsync(".msi") is { } picked)
            InstallAppleSupport(picked.Path);
    }

    private async void Delete(SavedBackup backup)
    {
        if (!await _window.ShowAsync("Bu backup kompüterdən silinsin?",
                "Artıq ixrac etdiyiniz söhbətlər qalacaq. Bu əməliyyat geri qaytarılmır.", "Sil", "Ləğv et")) return;
        try { BackupLibrary.Delete(backup); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { await ShowErrorAsync(e); }
        ShowSource();
    }

    private async void ChooseBackup()
    {
        if (await _window.PickFolderAsync(PickerLocationId.ComputerFolder) is { } folder) Open(folder);
    }

    // MARK: - Backup

    private async void BackUp(ConnectedDevice device)
    {
        StopWatching();
        var bar = new ProgressBar { Width = 320, Maximum = 1, IsIndeterminate = true };
        var label = Ui.Text("Hazırlanır…", "CaptionTextBlockStyle", secondary: true);
        var title = "iPhone-da kodu daxil edin";
        var copying = false;
        var stop = Ui.Button("Dayandır", () => _backup?.Cancel());
        Show(Ui.Status("\uE72E", title, "iPhone ekranında kod istəyəcək. Köçürmə başlayana qədər telefonun ekranını açıq saxlayın.", bar, label, stop));

        var backup = _backup = new DeviceBackup(device, BackupLibrary.Incoming, (fraction, received) => DispatcherQueue.TryEnqueue(() =>
        {
            if (_backup is null || received == 0) return;
            if (!copying)
            {
                copying = true;
                bar.IsIndeterminate = false;
                foreach (var element in new FrameworkElement[] { bar, label, stop }) (element.Parent as Panel)?.Children.Remove(element);
                Show(Ui.Status("\uE896", "Söhbətlər köçürülür", "Yalnız WhatsApp faylları saxlanılır. Kabeli ayırmayın.", bar, label, stop));
            }
            bar.Value = fraction;
            label.Text = $"{fraction * 100:0}% · {Size(received)} oxundu";
        }));
        try
        {
            var folder = await Task.Run(() =>
            {
                BackupLibrary.PrepareIncoming();
                backup.Run();
                return BackupLibrary.KeepIncoming(device.Udid);
            });
            _backup = null;
            Open(folder);
        }
        catch (Exception e)
        {
            _backup = null;
            try { BackupLibrary.DiscardIncoming(); } catch (IOException) { }
            ShowSource();
            if (e is not HarborException { Error: HarborError.Cancelled }) await ShowErrorAsync(e);
        }
    }

    // MARK: - Opening

    private async void Open(string folder, string? password = null)
    {
        StopWatching();
        Show(Ui.Status("\uE8BD", "Söhbətlər oxunur…", "", new ProgressRing()));
        try
        {
            var (archive, apps) = await Task.Run(() =>
            {
                var archive = new BackupArchive(folder, password);
                try
                {
                    var apps = WhatsAppKind.All.Select(kind => WhatsAppStore.Open(archive, kind)).OfType<WhatsAppStore>()
                        .Select(store => (store, store.Chats())).ToList();
                    return apps.Count > 0 ? (archive, apps) : throw new HarborException(HarborError.NoWhatsApp);
                }
                catch { archive.Dispose(); throw; }
            });
            _archive?.Dispose();
            (_archive, _apps) = (archive, apps);
            ShowChats(Math.Max(0, apps.FindIndex(a => a.Item2.Count > 0)));
        }
        catch (HarborException e) when (e.Error is HarborError.PasswordRequired or HarborError.WrongPassword)
        {
            AskPassword(folder, e.Error == HarborError.WrongPassword);
        }
        catch (Exception e)
        {
            ShowSource();
            await ShowErrorAsync(e);
        }
    }

    private void AskPassword(string folder, bool wrong)
    {
        var password = new PasswordBox { Width = 260, PlaceholderText = "Backup parolu" };
        void Unlock() { if (password.Password.Length > 0) Open(folder, password.Password); }
        password.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) Unlock(); };
        Show(Ui.Status("\uE72E", "Backup şifrəlidir",
            wrong ? "Parol yanlışdır. Yenidən cəhd edin." : "iPhone backup-ı üçün təyin etdiyiniz parolu daxil edin. Parol saxlanılmır.",
            password, Ui.Row(8, Ui.Button("Geri", ShowSource), Ui.Button("Aç", Unlock, accent: true))));
    }

    // MARK: - Chats

    private void ShowChats(int appIndex)
    {
        var (store, chats) = _apps[appIndex];
        var azeri = CultureInfo.GetCultureInfo("az-Latn-AZ");
        var rows = chats.Select(chat => (Chat: chat, Item: ChatRow(chat))).ToList();
        var selected = new HashSet<int>();

        var list = new ListView { SelectionMode = ListViewSelectionMode.Multiple };
        var search = new AutoSuggestBox { PlaceholderText = "Ad və ya nömrə", QueryIcon = new SymbolIcon(Symbol.Find), Width = 220 };
        var sort = new ComboBox { Items = { "Son mesaj", "Ad", "Mesaj sayı", "Media sayı" }, SelectedIndex = 0 };
        var all = new CheckBox { Content = "Hamısı", IsThreeState = false, MinWidth = 0 };
        var export = Ui.Button("İxrac et", () => Export(store, chats.Where(c => selected.Contains(c.Id)).ToList()), accent: true);
        var count = Ui.Text("", secondary: true);
        var compose = Ui.Button("Chat Composer-də aç",
            () => _window.Compose(chats.First(c => selected.Contains(c.Id)), store, _ownerName, _ownerPhone));
        compose.HorizontalAlignment = HorizontalAlignment.Stretch;

        void UpdateSelection()
        {
            var chosen = chats.Where(c => selected.Contains(c.Id)).ToList();
            count.Text = $"Söhbət: {chosen.Count} / {chats.Count}\nMesaj: {chosen.Sum(c => c.MessageCount)}\nMedia: {chosen.Sum(c => c.MediaCount)}";
            export.IsEnabled = chosen.Count > 0;
            compose.IsEnabled = chosen.Count == 1;
        }

        var filling = false;
        void Fill()
        {
            var query = search.Text.Trim();
            var digits = string.Concat(query.Where(char.IsDigit));
            var visible = rows.Where(r => query.Length == 0
                || azeri.CompareInfo.IndexOf(r.Chat.Title, query, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0
                || digits.Length >= 3 && r.Chat.Phone.Contains(digits));
            visible = sort.SelectedIndex switch
            {
                1 => visible.OrderBy(r => r.Chat.Title, StringComparer.Create(azeri, ignoreCase: true)),
                2 => visible.OrderByDescending(r => r.Chat.MessageCount),
                3 => visible.OrderByDescending(r => r.Chat.MediaCount),
                _ => visible.OrderByDescending(r => r.Chat.LastDate)
            };
            // Hidden rows keep their selection, so changes made here must not be recorded.
            filling = true;
            list.Items.Clear();
            foreach (var (chat, item) in visible.ToList())
            {
                list.Items.Add(item);
                if (selected.Contains(chat.Id)) list.SelectedItems.Add(item);
            }
            all.IsChecked = list.Items.Count > 0 && list.SelectedItems.Count == list.Items.Count;
            filling = false;
        }

        list.SelectionChanged += (_, e) =>
        {
            if (filling) return;
            foreach (ListViewItem item in e.RemovedItems.OfType<ListViewItem>()) selected.Remove((int)item.Tag);
            foreach (ListViewItem item in e.AddedItems.OfType<ListViewItem>()) selected.Add((int)item.Tag);
            all.IsChecked = list.Items.Count > 0 && list.SelectedItems.Count == list.Items.Count;
            UpdateSelection();
        };
        all.Click += (_, _) => { if (all.IsChecked == true) list.SelectAll(); else list.SelectedItems.Clear(); };
        search.TextChanged += (_, _) => Fill();
        sort.SelectionChanged += (_, _) => Fill();

        var name = new TextBox { Header = "Ad", Text = _ownerName };
        name.TextChanged += (_, _) => _ownerName = name.Text.Trim();
        var phone = PhoneBox.Create("Telefon", _ownerPhone, value => _ownerPhone = value);

        var side = Ui.Stack(16,
            Ui.Section("Seçim", Ui.Card(count)),
            Ui.Section("Telefonun sahibi", Ui.Card(Ui.Stack(8, name, phone,
                Ui.Text("HTML-də birinci tərəf kimi yazılacaq.", "CaptionTextBlockStyle", secondary: true)))),
            compose,
            Ui.Text("Tarix aralığı seçmək və baxış keçirmək üçün bir söhbət seçin.", "CaptionTextBlockStyle", secondary: true));

        var tools = Ui.Row(12, Ui.Button("Geri", ShowSource));
        if (_apps.Count > 1)
        {
            var apps = new SelectorBar();
            foreach (var (app, _) in _apps) apps.Items.Add(new SelectorBarItem { Text = app.Kind.Title });
            apps.SelectedItem = apps.Items[appIndex];
            apps.SelectionChanged += (_, _) => { if (apps.Items.IndexOf(apps.SelectedItem) is >= 0 and var i && i != appIndex) ShowChats(i); };
            tools.Children.Add(apps);
        }
        foreach (var control in new FrameworkElement[] { search, sort, all }) tools.Children.Add(control);
        foreach (var control in tools.Children.OfType<FrameworkElement>()) control.VerticalAlignment = VerticalAlignment.Center;

        var main = new Grid { RowSpacing = 8 };
        main.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        main.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(list, 1);
        main.Children.Add(Ui.Columns("*,auto", new ScrollViewer
        {
            Content = tools, HorizontalScrollMode = ScrollMode.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
        }, export));
        main.Children.Add(list);

        var layout = Ui.Columns("*,260", main, new ScrollViewer { Content = side });
        layout.Padding = new Thickness(0, 0, 16, 16);
        layout.ColumnSpacing = 16;
        Fill();
        UpdateSelection();
        Show(layout);
    }

    private static ListViewItem ChatRow(BackupChat chat)
    {
        var icon = new FontIcon { Glyph = chat.IsGroup ? "\uE902" : "\uE77B", FontSize = 18 };
        var title = Ui.Text(chat.Title);
        title.TextWrapping = TextWrapping.NoWrap;
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        var text = Ui.Stack(0, title);
        var detail = chat.IsGroup ? "Qrup" : chat.Phone == chat.Title ? "" : PhoneBox.Format(chat.Phone);
        if (detail.Length > 0) text.Children.Add(Ui.Text(detail, "CaptionTextBlockStyle", secondary: true));
        var row = Ui.Columns("auto,*,90,80,80", icon, text,
            Ui.Text($"{chat.MessageCount} mesaj", "CaptionTextBlockStyle", secondary: true),
            Ui.Text($"{chat.MediaCount} media", "CaptionTextBlockStyle", secondary: true),
            Ui.Text($"{chat.LastDate:dd.MM.yyyy}", "CaptionTextBlockStyle", secondary: true));
        row.Padding = new Thickness(0, 8, 0, 8);
        foreach (var child in row.Children.OfType<FrameworkElement>()) child.VerticalAlignment = VerticalAlignment.Center;
        var item = new ListViewItem { Content = row, Tag = chat.Id, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(item, chat.Title);
        return item;
    }

    // MARK: - Export

    private async void Export(WhatsAppStore store, List<BackupChat> chosen)
    {
        if (chosen.Count == 0 || await _window.PickFolderAsync() is not { } destination) return;
        var bar = new ProgressBar { Width = 320, Maximum = chosen.Count };
        var label = Ui.Text($"0 / {chosen.Count}", "CaptionTextBlockStyle", secondary: true);
        var cancel = _export = new CancellationTokenSource();
        var chats = _iPhoneView;
        Show(Ui.Status("\uE898", "Söhbətlər ixrac olunur", "", bar, label, Ui.Button("Dayandır", cancel.Cancel)));

        var failed = new List<string>();
        var done = 0;
        foreach (var chat in chosen)
        {
            try
            {
                await Task.Run(() => ChatExporter.Export(chat, store, _ownerName, _ownerPhone, destination, cancel.Token), cancel.Token);
                done++;
            }
            catch (OperationCanceledException) { break; }
            catch (Exception e) { failed.Add($"{chat.Title}: {e.Message}"); }
            bar.Value = done + failed.Count;
            label.Text = $"{done + failed.Count} / {chosen.Count}";
        }
        _export = null;
        Show(Ui.Status(failed.Count == 0 ? "\uE930" : "\uE7BA", $"{done} söhbət ixrac olundu",
            failed.Count == 0 ? "" : "İxrac olunmayanlar:\n" + string.Join("\n", failed.Take(10)),
            Ui.Row(8, Ui.Button("Söhbətlərə qayıt", () => Show(chats)),
                Ui.Button("Qovluğu aç", () => _ = Windows.System.Launcher.LaunchFolderPathAsync(destination), accent: true))));
    }

    private static string Size(long bytes) => bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.0} GB" : $"{bytes / (double)(1 << 20):0} MB";
}

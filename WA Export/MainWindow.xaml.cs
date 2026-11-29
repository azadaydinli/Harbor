using System.Diagnostics;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Velopack;
using Velopack.Sources;
using Windows.Graphics;
using Windows.Storage.Pickers;
using Windows.UI;
using WinRT.Interop;

namespace WAExport;

public sealed partial class MainWindow : Window
{
    private readonly ChatProcessor _proc = new();
    private bool _suppressDateEvents;
    private UpdateManager? _updateManager;

    public MainWindow()
    {
        InitializeComponent();
        ConfigureWindow();
        SubscribeToProcessor();
        _ = StartupAsync();
    }

    // MARK: - Window setup

    private void ConfigureWindow()
    {
        var hwnd      = WindowNative.GetWindowHandle(this);
        var windowId  = Win32Interop.GetWindowIdFromWindow(hwnd);
        var appWindow = AppWindow.GetFromWindowId(windowId);

        var scale = Content.XamlRoot?.RasterizationScale ?? 1.0;
        appWindow.Resize(new SizeInt32((int)(560 * scale), (int)(600 * scale)));
        appWindow.Title = "WA Export";
        appWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "app.ico"));
        VersionText.Text = GetAppVersion();
    }

    // MARK: - Processor binding

    private void SubscribeToProcessor()
    {
        _proc.PropertyChanged += (_, e) =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                switch (e.PropertyName)
                {
                    case nameof(ChatProcessor.HasChat):
                        UpdateChatVisibility();
                        break;
                    case nameof(ChatProcessor.ParsedChat):
                        UpdateChatInfo();
                        break;
                    case nameof(ChatProcessor.UseCustomDateRange):
                        DateRangeCard.Visibility = _proc.UseCustomDateRange ? Visibility.Visible : Visibility.Collapsed;
                        break;
                    case nameof(ChatProcessor.IsProcessing):
                        OpenFileButton.IsEnabled = !_proc.IsProcessing;
                        ProgressPanel.Visibility = _proc.IsProcessing ? Visibility.Visible : Visibility.Collapsed;
                        break;
                    case nameof(ChatProcessor.Progress):
                        ProgressBar.Value = _proc.Progress;
                        break;
                    case nameof(ChatProcessor.Status):
                        StatusText.Text = _proc.Status;
                        break;
                    case nameof(ChatProcessor.ErrorMessage):
                        if (_proc.ErrorMessage is { } msg)
                            _ = ShowErrorDialogAsync(msg);
                        break;
                    case nameof(ChatProcessor.MyDisplayName):
                        if (MyNameBox.Text != _proc.MyDisplayName) MyNameBox.Text = _proc.MyDisplayName;
                        break;
                    case nameof(ChatProcessor.OtherDisplayName):
                        if (OtherNameBox.Text != _proc.OtherDisplayName) OtherNameBox.Text = _proc.OtherDisplayName;
                        break;
                    case nameof(ChatProcessor.MyPhone):
                        if (MyPhoneBox.Text != _proc.MyPhone) MyPhoneBox.Text = _proc.MyPhone;
                        break;
                    case nameof(ChatProcessor.OtherPhone):
                        if (OtherPhoneBox.Text != _proc.OtherPhone) OtherPhoneBox.Text = _proc.OtherPhone;
                        break;
                }
            });
        };
    }

    private void UpdateChatVisibility()
    {
        var vis     = _proc.HasChat ? Visibility.Visible : Visibility.Collapsed;
        var isGroup = _proc.ParsedChat?.IsGroup == true;

        ChatInfoCard.Visibility          = vis;
        PartiesCard.Visibility           = (_proc.HasChat && !isGroup) ? Visibility.Visible : Visibility.Collapsed;
        GroupParticipantsCard.Visibility = (_proc.HasChat && isGroup)  ? Visibility.Visible : Visibility.Collapsed;
        ActionRow.Visibility             = vis;

        if (_proc.HasChat && isGroup)
            RebuildParticipantRows();
    }

    private bool _suppressParticipantEvents;

    private void RebuildParticipantRows()
    {
        _suppressParticipantEvents = true;
        ParticipantsPanel.Children.Clear();

        foreach (var p in _proc.Participants)
        {
            var isMe = p.SenderRaw == _proc.MySenderRaw;

            var grid = new Grid { ColumnSpacing = 8 };
            grid.Padding = new Thickness(14, 8, 14, 8);
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });

            var icon = new TextBlock
            {
                Text     = isMe ? "●" : "○",
                FontSize = 15,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = isMe
                    ? new SolidColorBrush(Color.FromArgb(255, 18, 128, 110))
                    : (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            };
            var selectBtn = new Button
            {
                Content = icon,
                Tag     = p.SenderRaw,
                Padding = new Thickness(4),
                VerticalAlignment = VerticalAlignment.Center,
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
            };
            selectBtn.Click += SelectMeButton_Click;

            var nameBox = new TextBox
            {
                Text            = p.DisplayName,
                PlaceholderText = p.SenderRaw,
                Tag             = p.SenderRaw,
            };
            nameBox.TextChanged += ParticipantNameBox_TextChanged;

            var phoneBox = new TextBox
            {
                Text            = p.Phone,
                PlaceholderText = "+994 __ ___ __ __",
                Tag             = p.SenderRaw,
            };
            phoneBox.TextChanged += ParticipantPhoneBox_TextChanged;

            Grid.SetColumn(selectBtn, 0);
            Grid.SetColumn(nameBox,   1);
            Grid.SetColumn(phoneBox,  2);
            grid.Children.Add(selectBtn);
            grid.Children.Add(nameBox);
            grid.Children.Add(phoneBox);

            ParticipantsPanel.Children.Add(grid);

            if (p != _proc.Participants.Last())
            {
                ParticipantsPanel.Children.Add(new Microsoft.UI.Xaml.Shapes.Rectangle
                {
                    Height = 1,
                    Margin = new Thickness(10, 0, 10, 0),
                    Fill   = (Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"]
                });
            }
        }

        _suppressParticipantEvents = false;
    }

    private void UpdateChatInfo()
    {
        if (_proc.ParsedChat is not { } chat) return;

        ChatNameText.Text = chat.ChatName;
        var msgs  = chat.Messages.Count(m => m.Content is not MessageContent.System);
        var media = chat.Messages.Count(m => m.Content is MessageContent.Media);
        ChatStatsText.Text = $"{msgs} mesaj · {media} media";

        MyNameBox.Text    = _proc.MyDisplayName;
        OtherNameBox.Text = _proc.OtherDisplayName;

        _suppressDateEvents = true;
        if (_proc.ChatDateRange is { } range)
        {
            StartDatePicker.MinDate = range.Min;
            StartDatePicker.MaxDate = range.Max;
            EndDatePicker.MinDate   = range.Min;
            EndDatePicker.MaxDate   = range.Max;
            StartDatePicker.Date    = range.Min;
            EndDatePicker.Date      = range.Max;
        }
        _suppressDateEvents = false;

        MyNameBox.PlaceholderText    = _proc.MySenderRaw;
        OtherNameBox.PlaceholderText = _proc.OtherSenderRaw;
    }

    // MARK: - File actions

    private async void OpenFileButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker();
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            picker.FileTypeFilter.Add(".zip");
            picker.SuggestedStartLocation = PickerLocationId.Downloads;

            var file = await picker.PickSingleFileAsync();
            if (file is null) return;

            // Copy to local temp to handle cloud-only files (OneDrive, SharePoint, etc.)
            // where file.Path exists on disk as a placeholder but has no real content.
            var tmpZip = Path.Combine(Path.GetTempPath(), $"WAExport_in_{Guid.NewGuid():N}.zip");
            using (var src = (await file.OpenReadAsync()).AsStreamForRead())
            using (var dst = File.Create(tmpZip))
                await src.CopyToAsync(dst);

            await _proc.ImportZipAsync(tmpZip, new Progress<double>(v =>
                DispatcherQueue.TryEnqueue(() => ProgressBar.Value = v)));
        }
        catch (Exception ex)
        {
            await ShowErrorDialogAsync(TranslateError(ex));
        }
    }

    private static string TranslateError(Exception ex)
    {
        if (ex.Message.Contains("End of Central Directory") || ex.Message.Contains("central directory"))
            return "ZIP faylı zədəlidir və ya tam yüklənməyib. Faylı yenidən yükləyib cəhd edin.";
        if (ex.Message.Contains("Access to the path") || ex.Message.Contains("access"))
            return $"Fayla giriş icazəsi yoxdur: {ex.Message}";
        if (ex.Message.Contains("disk space") || ex.Message.Contains("storage"))
            return "Yetərli disk yeri yoxdur.";
        // Messages from ZipHandler/ChatProcessor are already in Azerbaijani
        return ex.Message;
    }

    private async Task ShowErrorDialogAsync(string message)
    {
        try
        {
            var dialog = new ContentDialog
            {
                Title             = "Xəta",
                Content           = message,
                CloseButtonText   = "Bağla",
                XamlRoot          = Content.XamlRoot
            };
            await dialog.ShowAsync();
        }
        catch { }
    }

    private async void ExportButton_Click(object sender, RoutedEventArgs e)
    {
        if (_proc.ParsedChat is null) return;

        var picker = new FolderPicker();
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        picker.SuggestedStartLocation = PickerLocationId.DocumentsLibrary;
        picker.FileTypeFilter.Add("*");

        var folder = await picker.PickSingleFolderAsync();
        if (folder is null) return;

        var outputDir = Path.Combine(folder.Path, $"WA Export - {_proc.ParsedChat.ChatName}");
        await _proc.ExportToFolderAsync(outputDir);

        if (_proc.ErrorMessage is not null) return;

        var dialog = new ContentDialog
        {
            Title             = "İxrac tamamlandı",
            Content           = $"Fayl saxlandı:\n{outputDir}",
            PrimaryButtonText = "Qovluğu aç",
            CloseButtonText   = "Bağla",
            XamlRoot          = Content.XamlRoot
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            await Windows.System.Launcher.LaunchFolderPathAsync(outputDir);
    }

    private void PreviewButton_Click(object sender, RoutedEventArgs e)
    {
        _proc.RegeneratePreview();
        if (_proc.PreviewHtmlPath is not { } path) return;
        var preview = new PreviewWindow(path);
        preview.Activate();
    }

    // MARK: - Date range toggle

    private void DateToggle_Click(object sender, RoutedEventArgs e)
    {
        var useRange = (sender as FrameworkElement)?.Tag?.ToString() == "range";
        AllPeriodToggle.IsChecked  = !useRange;
        DateRangeToggle.IsChecked  = useRange;
        _proc.UseCustomDateRange   = useRange;
    }

    // MARK: - Date pickers

    private void StartDatePicker_DateChanged(CalendarDatePicker sender, CalendarDatePickerDateChangedEventArgs args)
    {
        if (_suppressDateEvents || args.NewDate is not { } d) return;
        _proc.CustomStartDate = d.DateTime;
    }

    private void EndDatePicker_DateChanged(CalendarDatePicker sender, CalendarDatePickerDateChangedEventArgs args)
    {
        if (_suppressDateEvents || args.NewDate is not { } d) return;
        _proc.CustomEndDate = d.DateTime;
    }

    // MARK: - Text fields

    private void MyNameBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_proc.MyDisplayName != MyNameBox.Text)
        {
            _proc.MyDisplayName = MyNameBox.Text;
            _proc.RegeneratePreview();
        }
    }

    private void OtherNameBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_proc.OtherDisplayName != OtherNameBox.Text)
        {
            _proc.OtherDisplayName = OtherNameBox.Text;
            _proc.RegeneratePreview();
        }
    }

    private void MyPhoneBox_TextChanged(object sender, TextChangedEventArgs e)
        => _proc.MyPhone = MyPhoneBox.Text;

    private void OtherPhoneBox_TextChanged(object sender, TextChangedEventArgs e)
        => _proc.OtherPhone = OtherPhoneBox.Text;

    // MARK: - Swap

    private void SwapButton_Click(object sender, RoutedEventArgs e) => _proc.SwapSides();

    // MARK: - Group participant handlers

    private void SelectMeButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string senderRaw })
        {
            _proc.MySenderRaw = senderRaw;
            _proc.RegeneratePreview();
            RebuildParticipantRows();
        }
    }

    private void ParticipantNameBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressParticipantEvents) return;
        if (sender is TextBox { Tag: string senderRaw } box)
        {
            var p = _proc.Participants.FirstOrDefault(x => x.SenderRaw == senderRaw);
            if (p is not null && p.DisplayName != box.Text)
            {
                p.DisplayName = box.Text;
                _proc.RegeneratePreview();
            }
        }
    }

    private void ParticipantPhoneBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressParticipantEvents) return;
        if (sender is TextBox { Tag: string senderRaw } box)
        {
            var p = _proc.Participants.FirstOrDefault(x => x.SenderRaw == senderRaw);
            if (p is not null && p.Phone != box.Text)
            {
                p.Phone = box.Text;
                _proc.RegeneratePreview();
            }
        }
    }

    private static string GetAppVersion()
    {
        try
        {
            var path = Environment.ProcessPath;
            if (path is not null)
            {
                var pv = System.Diagnostics.FileVersionInfo.GetVersionInfo(path).ProductVersion;
                if (!string.IsNullOrWhiteSpace(pv))
                    return $"v{pv.Split('+')[0]}";
            }
        }
        catch { }
        return "";
    }

    // MARK: - Migration to Harbor

    private const string HarborSetupUrl = "https://github.com/azadaydinli/harbor/releases/latest/download/harbor_setup.exe";

    private static string InstalledHarborExe =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Harbor", "current", "Harbor.exe");

    private async Task StartupAsync()
    {
        await WhenLoadedAsync();
        if (!await OfferHarborAsync())
            await CheckForUpdatesAsync();
    }

    private Task WhenLoadedAsync()
    {
        if (Content is not FrameworkElement root || root.XamlRoot is not null) return Task.CompletedTask;
        var tcs = new TaskCompletionSource();
        root.Loaded += (_, _) => tcs.TrySetResult();
        return tcs.Task;
    }

    // Returns true when the user chose to move to Harbor.
    private async Task<bool> OfferHarborAsync()
    {
        try
        {
            var installed = File.Exists(InstalledHarborExe);
            var offer = new ContentDialog
            {
                Title             = "WA Export artıq Harbor adlanır",
                Content           = installed
                    ? "Harbor kompüterinizdə artıq quraşdırılıb. Bundan sonra Harbor-dan istifadə edin.\n\nKöhnə WA Export-u Parametrlər → Proqramlar bölməsindən silə bilərsiniz."
                    : "Proqramın adı dəyişdi. Yeni versiyalar və yeniləmələr bundan sonra Harbor adı ilə gələcək.\n\nHarbor-u indi quraşdırmaq istəyirsiniz?",
                PrimaryButtonText = installed ? "Harbor-u aç" : "Harbor-u quraşdır",
                CloseButtonText   = "Sonra",
                DefaultButton     = ContentDialogButton.Primary,
                XamlRoot          = Content.XamlRoot
            };
            if (await offer.ShowAsync() != ContentDialogResult.Primary) return false;

            if (installed)
            {
                Process.Start(new ProcessStartInfo(InstalledHarborExe) { UseShellExecute = true });
                Application.Current.Exit();
                return true;
            }

            var bar  = new ProgressBar { Minimum = 0, Maximum = 100, Width = 320 };
            var text = new TextBlock   { Text = "Harbor yüklənir… 0%", Margin = new Thickness(0, 8, 0, 0) };
            var panel = new StackPanel { Spacing = 4 };
            panel.Children.Add(bar);
            panel.Children.Add(text);
            var progress = new ContentDialog { Title = "Harbor quraşdırılır", Content = panel, XamlRoot = Content.XamlRoot };
            _ = progress.ShowAsync();

            try
            {
                var setup = Path.Combine(Path.GetTempPath(), $"harbor_setup_{Guid.NewGuid():N}.exe");
                using (var http = new HttpClient())
                using (var resp = await http.GetAsync(HarborSetupUrl, HttpCompletionOption.ResponseHeadersRead))
                {
                    resp.EnsureSuccessStatusCode();
                    var total = resp.Content.Headers.ContentLength ?? 0;
                    await using var src = await resp.Content.ReadAsStreamAsync();
                    await using var dst = File.Create(setup);
                    var buffer = new byte[81920];
                    long read = 0;
                    int n;
                    while ((n = await src.ReadAsync(buffer)) > 0)
                    {
                        await dst.WriteAsync(buffer.AsMemory(0, n));
                        read += n;
                        if (total > 0)
                        {
                            var pct = (int)(read * 100 / total);
                            bar.Value = pct;
                            text.Text = $"Harbor yüklənir… {pct}%";
                        }
                    }
                }
                progress.Hide();
                Process.Start(new ProcessStartInfo(setup) { UseShellExecute = true });
                Application.Current.Exit();
            }
            catch (Exception ex)
            {
                progress.Hide();
                await ShowErrorDialogAsync(
                    $"Harbor yüklənə bilmədi:\n{ex.Message}\n\nHarbor-u bu ünvandan əl ilə yükləyə bilərsiniz:\ngithub.com/azadaydinli/harbor/releases/latest");
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    // MARK: - Auto-update

    private async Task CheckForUpdatesAsync()
    {
        try
        {
            _updateManager = new UpdateManager(
                new GithubSource("https://github.com/azadaydinli/wa-export", null, false));
            var update = await _updateManager.CheckForUpdatesAsync();
            if (update is null) return;

            var confirm = new ContentDialog
            {
                Title             = "Yeni versiya mövcuddur",
                Content           = $"Versiya {update.TargetFullRelease.Version} mövcuddur. İndi yeniləmək istəyirsiniz?",
                PrimaryButtonText = "Yenilə",
                CloseButtonText   = "Sonra",
                XamlRoot          = Content.XamlRoot
            };

            if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

            var progressBar = new ProgressBar { Minimum = 0, Maximum = 100, Width = 320 };
            var statusText  = new TextBlock   { Text = "Yüklənir… 0%", Margin = new Microsoft.UI.Xaml.Thickness(0, 8, 0, 0) };
            var panel = new StackPanel { Spacing = 4 };
            panel.Children.Add(progressBar);
            panel.Children.Add(statusText);

            var progressDialog = new ContentDialog
            {
                Title    = "Yenilənir",
                Content  = panel,
                XamlRoot = Content.XamlRoot
            };

            _ = progressDialog.ShowAsync();

            await _updateManager.DownloadUpdatesAsync(update, p =>
                DispatcherQueue.TryEnqueue(() =>
                {
                    progressBar.Value = p;
                    statusText.Text   = $"Yüklənir… {p}%";
                }));

            progressDialog.Hide();
            _updateManager.ApplyUpdatesAndRestart(update);
        }
        catch { }
    }
}

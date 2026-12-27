using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Harbor;

/// Edits one chat, from a ZIP or an iPhone backup, and exports it as HTML.
public sealed class ChatComposerPage : UserControl
{
    private readonly MainWindow _window;
    private readonly ContentControl _body = new()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch
    };
    private readonly CommandBar _commands = new() { DefaultLabelPosition = CommandBarDefaultLabelPosition.Right };
    private readonly AppBarButton _swap;
    private readonly ProgressBar _progress = new() { Width = 320, Maximum = 1 };

    public ChatProcessor Processor { get; } = new();

    public ChatComposerPage(MainWindow window)
    {
        _window = window;
        AppBarButton Command(string label, string glyph, Action click)
        {
            var button = new AppBarButton { Label = label, Icon = new FontIcon { Glyph = glyph } };
            button.Click += (_, _) => click();
            return button;
        }
        _swap = Command("Tərəfləri dəyiş", "\uE8CB", () => { Processor.SwapSides(); ShowEditor(); });
        _commands.PrimaryCommands.Add(Command("Başqa ZIP", "\uE8E5", ChooseZip));
        _commands.PrimaryCommands.Add(_swap);
        _commands.PrimaryCommands.Add(Command("Baxış", "\uE7B3", Preview));
        _commands.PrimaryCommands.Add(Command("İxrac et", "\uE898", Export));

        AllowDrop = true;
        DragOver += (_, e) =>
        {
            if (!Processor.IsProcessing && e.DataView.Contains(StandardDataFormats.StorageItems)) e.AcceptedOperation = DataPackageOperation.Copy;
        };
        Drop += async (_, e) =>
        {
            if (Processor.IsProcessing || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;
            var files = await e.DataView.GetStorageItemsAsync();
            if (files.OfType<StorageFile>().FirstOrDefault(f => f.FileType.Equals(".zip", StringComparison.OrdinalIgnoreCase)) is { } zip)
                await ImportAsync(zip);
        };
        Processor.PropertyChanged += (_, e) => DispatcherQueue.TryEnqueue(() =>
        {
            if (e.PropertyName == nameof(ChatProcessor.Progress)) _progress.Value = Processor.Progress;
            else if (e.PropertyName == nameof(ChatProcessor.IsProcessing)) Refresh();
            else if (e.PropertyName == nameof(ChatProcessor.ErrorMessage) && Processor.ErrorMessage is { } message)
                _ = _window.ShowAsync("Xəta", message);
        });
        Content = Ui.Shell("Chat Composer", _commands, _body);
        Refresh();
    }

    private void Refresh()
    {
        _commands.Visibility = Processor is { IsProcessing: false, HasChat: true } ? Visibility.Visible : Visibility.Collapsed;
        if (Processor.IsProcessing)
        {
            (_progress.Parent as Panel)?.Children.Remove(_progress);
            _progress.Value = 0;
            _body.Content = Ui.Status("\uE8BD", Processor.Status, "", _progress);
        }
        else if (Processor.HasChat) ShowEditor();
        else
            _body.Content = Ui.Status("\uE8B7", "Söhbət açın", "WhatsApp-dan ixrac edilmiş ZIP faylını bura atın və ya seçin.",
                Ui.Button("ZIP seç…", ChooseZip, accent: true));
    }

    // MARK: - Editor

    private void ShowEditor()
    {
        if (Processor.ParsedChat is not { } chat) return;
        _swap.Visibility = !chat.IsGroup && chat.Senders.Count >= 2 ? Visibility.Visible : Visibility.Collapsed;

        static TextBox Name(string header, string value, string placeholder, Action<string> changed)
        {
            var box = new TextBox { Header = header, Text = value, PlaceholderText = placeholder };
            box.TextChanged += (_, _) => changed(box.Text);
            return box;
        }

        var visible = chat.Messages.Where(m => m.Content is not MessageContent.System).ToList();
        var page = Ui.Stack(24, Ui.Section("Söhbət", Ui.Card(Ui.Stack(2,
            Ui.Text(chat.ChatName, "BodyStrongTextBlockStyle"),
            Ui.Text($"{(Processor.IsWhatsAppBusiness ? "WhatsApp Business" : "WhatsApp")} · {visible.Count} mesaj · {visible.Count(m => m.Content is MessageContent.Media)} media",
                "CaptionTextBlockStyle", secondary: true)))));

        if (chat.IsGroup)
        {
            var me = new ComboBox { Header = "Birinci tərəf (mesajları sağda görünəcək)", HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (var person in Processor.Participants)
                me.Items.Add(new ComboBoxItem { Content = person.DisplayName.Length > 0 ? person.DisplayName : person.SenderRaw, Tag = person.SenderRaw });
            me.SelectedIndex = Processor.Participants.ToList().FindIndex(p => p.SenderRaw == Processor.MySenderRaw);
            me.SelectionChanged += (_, _) => { if (me.SelectedItem is ComboBoxItem { Tag: string raw }) Processor.MySenderRaw = raw; };

            var people = Ui.Stack(8);
            foreach (var person in Processor.Participants)
            {
                var name = Name("", person.DisplayName, person.SenderRaw, value => person.DisplayName = value);
                name.Header = null;
                people.Children.Add(Ui.Columns("*,200", name, PhoneBox.Create(null, person.Phone, value => person.Phone = value)));
            }
            page.Children.Add(Ui.Section("İştirakçılar", Ui.Card(me), Ui.Card(people)));
        }
        else
        {
            page.Children.Add(Ui.Section("Birinci tərəf", Ui.Card(Ui.Columns("*,200",
                Name("Ad", Processor.MyDisplayName, Processor.MySenderRaw, value => Processor.MyDisplayName = value),
                PhoneBox.Create("Telefon", Processor.MyPhone, value => Processor.MyPhone = value)))));
            page.Children.Add(Ui.Section("Digər tərəf", Ui.Card(Ui.Columns("*,200",
                Name("Ad", Processor.OtherDisplayName, Processor.OtherSenderRaw, value => Processor.OtherDisplayName = value),
                PhoneBox.Create("Telefon", Processor.OtherPhone, value => Processor.OtherPhone = value)))));
        }

        if (Processor.ChatDateRange is { } range)
        {
            var toggle = new ToggleSwitch { Header = "Tarix aralığı seç", OnContent = "", OffContent = "", IsOn = Processor.UseCustomDateRange };
            CalendarDatePicker Picker(string header, DateTime value, Action<DateTime> changed)
            {
                var picker = new CalendarDatePicker
                {
                    Header = header, MinDate = range.Min.Date, MaxDate = range.Max.Date, Date = value.Date, DateFormat = "{day.integer(2)}.{month.integer(2)}.{year.full}"
                };
                picker.DateChanged += (_, e) => { if (e.NewDate is { } date) changed(date.DateTime); };
                return picker;
            }
            var dates = Ui.Row(16, Picker("Başlanğıc", Processor.CustomStartDate, value => Processor.CustomStartDate = value),
                Picker("Bitmə", Processor.CustomEndDate, value => Processor.CustomEndDate = value));
            dates.Visibility = toggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
            toggle.Toggled += (_, _) =>
            {
                Processor.UseCustomDateRange = toggle.IsOn;
                dates.Visibility = toggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
            };
            page.Children.Add(Ui.Section("Dövr", Ui.Card(Ui.Stack(8, toggle, dates))));
        }
        _body.Content = Ui.Page(page);
    }

    // MARK: - Files

    private async void ChooseZip()
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.Downloads, FileTypeFilter = { ".zip" } };
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(_window));
        if (await picker.PickSingleFileAsync() is { } zip) await ImportAsync(zip);
    }

    private async Task ImportAsync(StorageFile zip)
    {
        // Copy first: OneDrive placeholders exist on disk but have no content until opened through the storage API.
        var copy = Path.Combine(Path.GetTempPath(), $"Harbor_{Guid.NewGuid():N}.zip");
        try
        {
            using (var source = await zip.OpenStreamForReadAsync())
            using (var target = File.Create(copy))
                await source.CopyToAsync(target);
            await Processor.ImportZipAsync(copy, zip.Name);
        }
        catch (Exception e) { await _window.ShowAsync("Xəta", $"ZIP faylı oxunmadı: {e.Message}"); }
        finally { File.Delete(copy); }
    }

    private void Preview()
    {
        Processor.RegeneratePreview();
        if (Processor.PreviewHtmlPath is { } path) new PreviewWindow(path).Activate();
    }

    private async void Export()
    {
        if (Processor.ParsedChat is not { } chat || await _window.PickFolderAsync() is not { } parent) return;
        var folder = Path.Combine(parent, $"Harbor - {FileName.Safe(chat.ChatName, 80)}");
        await Processor.ExportToFolderAsync(folder);
        if (Processor.ErrorMessage is null && await _window.ShowAsync("İxrac tamamlandı", folder, "Qovluğu aç"))
            await Windows.System.Launcher.LaunchFolderPathAsync(folder);
    }
}

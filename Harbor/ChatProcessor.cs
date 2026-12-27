using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Harbor;

public class ChatProcessor : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Notify([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    // MARK: - Published state

    private ParsedChat? _parsedChat;
    public ParsedChat? ParsedChat { get => _parsedChat; private set { _parsedChat = value; Notify(); Notify(nameof(HasChat)); } }

    public bool HasChat => _parsedChat is not null;

    private string _status = "";
    public string Status { get => _status; private set { _status = value; Notify(); } }

    private string? _errorMessage;
    public string? ErrorMessage { get => _errorMessage; private set { _errorMessage = value; Notify(); } }

    private bool _isProcessing;
    public bool IsProcessing { get => _isProcessing; private set { _isProcessing = value; Notify(); } }

    private double _progress;
    public double Progress { get => _progress; private set { _progress = value; Notify(); } }

    private string? _previewHtmlPath;
    public string? PreviewHtmlPath { get => _previewHtmlPath; private set { _previewHtmlPath = value; Notify(); } }

    private bool _isWhatsAppBusiness;
    public bool IsWhatsAppBusiness { get => _isWhatsAppBusiness; private set { _isWhatsAppBusiness = value; Notify(); } }

    private ObservableCollection<ParticipantInfo> _participants = [];
    public ObservableCollection<ParticipantInfo> Participants { get => _participants; private set { _participants = value; Notify(); } }

    // MARK: - Identity

    private string _mySenderRaw = "";
    public string MySenderRaw { get => _mySenderRaw; set { _mySenderRaw = value; Notify(); } }

    private string _myDisplayName = "";
    public string MyDisplayName { get => _myDisplayName; set { _myDisplayName = value; Notify(); } }

    private string _myPhone = "";
    public string MyPhone { get => _myPhone; set { _myPhone = value; Notify(); } }

    private string _otherDisplayName = "";
    public string OtherDisplayName { get => _otherDisplayName; set { _otherDisplayName = value; Notify(); } }

    private string _otherPhone = "";
    public string OtherPhone { get => _otherPhone; set { _otherPhone = value; Notify(); } }

    public string OtherSenderRaw =>
        _parsedChat?.Senders.FirstOrDefault(s => s != _mySenderRaw) ?? _otherDisplayName;

    // MARK: - Date range

    private bool _useCustomDateRange;
    public bool UseCustomDateRange
    {
        get => _useCustomDateRange;
        set { _useCustomDateRange = value; Notify(); if (!_suppressRegen) RegeneratePreview(); }
    }

    private DateTime _customStartDate = DateTime.Today;
    public DateTime CustomStartDate
    {
        get => _customStartDate;
        set { _customStartDate = value; Notify(); if (!_suppressRegen) RegeneratePreview(); }
    }

    private DateTime _customEndDate = DateTime.Today;
    public DateTime CustomEndDate
    {
        get => _customEndDate;
        set { _customEndDate = value; Notify(); if (!_suppressRegen) RegeneratePreview(); }
    }

    private bool _suppressRegen;
    private string? _extractedDir;

    // MARK: - Computed

    public (DateTime Min, DateTime Max)? ChatDateRange
    {
        get
        {
            if (_parsedChat is null) return null;
            var dates = _parsedChat.Messages
                .Where(m => m.Content is not MessageContent.System)
                .Select(m => m.Date).ToList();
            if (dates.Count == 0) return null;
            return (dates.Min(), dates.Max());
        }
    }

    public ParsedChat? FilteredChat
    {
        get
        {
            if (_parsedChat is null) return null;
            if (!_useCustomDateRange) return _parsedChat;

            var start = _customStartDate.Date;
            var end   = _customEndDate.Date.AddDays(1).AddSeconds(-1);
            var msgs  = _parsedChat.Messages.Where(m => m.Date >= start && m.Date <= end).ToList();
            return new ParsedChat(msgs, _parsedChat.Senders, _parsedChat.ChatName, _parsedChat.IsGroup);
        }
    }

    // MARK: - Import

    /// `fileName` is the ZIP's original name: the chat's name comes from it.
    public async Task ImportZipAsync(string zipPath, string fileName)
    {
        Progress     = 0;
        ErrorMessage = null;
        PreviewHtmlPath = null;
        Status = "ZIP açılır…";
        IsProcessing = true;

        try
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"Harbor_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);

            await ZipHandler.ExtractAsync(zipPath, tempDir, new Progress<double>(v => Progress = v));
            Progress = 1;

            var chatFile =
                Directory.GetFiles(tempDir, "_chat.txt", SearchOption.TopDirectoryOnly).FirstOrDefault()
                ?? Directory.GetFiles(tempDir, "*.txt", SearchOption.TopDirectoryOnly)
                    .FirstOrDefault(f => !Path.GetFileName(f).StartsWith("."));
            if (chatFile is null) throw new Exception("Söhbət faylı (.txt) ZIP içində tapılmadı. ZIP faylı tam yüklənməyib və ya düzgün WhatsApp ixracı deyil.");

            Status = "Mesajlar oxunur…";
            var text     = File.ReadAllText(chatFile, System.Text.Encoding.UTF8);
            var (name, isBiz) = DeriveChatDetails(fileName);
            IsWhatsAppBusiness = isBiz;
            var chat = ChatParser.Parse(text, name);

            ReplaceMedia(tempDir);
            MyPhone = OtherPhone = "";
            ParsedChat    = chat;

            if (chat.IsGroup)
            {
                // Group chat: populate participants, user picks "me" via UI
                Participants = new ObservableCollection<ParticipantInfo>(
                    chat.Senders.Select(s => new ParticipantInfo { SenderRaw = s, DisplayName = s }));
                MySenderRaw      = chat.Senders.FirstOrDefault() ?? "";
                MyDisplayName    = "";
                OtherDisplayName = "";
            }
            else
            {
                // 1-1 chat: auto-detect sides
                Participants = [];
                var contact = chat.Senders.FirstOrDefault(s =>
                {
                    var sl = s.ToLowerInvariant();
                    var cl = name.ToLowerInvariant();
                    return sl == cl || sl.Contains(cl) || cl.Contains(sl);
                });
                if (contact is not null)
                {
                    OtherDisplayName = contact;
                    MySenderRaw      = chat.Senders.FirstOrDefault(s => s != contact) ?? chat.Senders.LastOrDefault() ?? "";
                }
                else
                {
                    MySenderRaw      = chat.Senders.LastOrDefault() ?? "";
                    OtherDisplayName = chat.Senders.FirstOrDefault() ?? name;
                }
                MyDisplayName = MySenderRaw;
            }

            FinishLoading();
        }
        catch (Exception ex) { ErrorMessage = ex.Message; }

        IsProcessing = false;
    }

    /// Opens one chat from an iPhone backup.
    public async Task OpenAsync(BackupChat chat, WhatsAppStore store, string ownerName, string ownerPhone)
    {
        if (IsProcessing) return;
        Progress     = 0;
        ErrorMessage = null;
        PreviewHtmlPath = null;
        Status = "Söhbət oxunur…";
        IsProcessing = true;
        try
        {
            var dir = Path.Combine(Path.GetTempPath(), $"Harbor_{Guid.NewGuid():N}");
            var loaded = await Task.Run(() =>
            {
                Directory.CreateDirectory(dir);
                var loaded = store.Load(chat);
                store.WriteMedia(loaded, dir);
                return loaded;
            });
            ReplaceMedia(dir);
            IsWhatsAppBusiness = store.Kind == WhatsAppKind.Business;
            MySenderRaw  = WhatsAppStore.Me;
            Participants = new ObservableCollection<ParticipantInfo>(loaded.Participants.Select(p => p.SenderRaw == WhatsAppStore.Me
                ? new ParticipantInfo { SenderRaw = p.SenderRaw, DisplayName = ownerName, Phone = ownerPhone }
                : new ParticipantInfo { SenderRaw = p.SenderRaw, DisplayName = p.DisplayName, Phone = PhoneBox.Format(p.Phone) }));
            MyDisplayName    = chat.IsGroup ? "" : ownerName;
            MyPhone          = chat.IsGroup ? "" : ownerPhone;
            OtherDisplayName = chat.IsGroup ? "" : chat.Title;
            OtherPhone       = chat.IsGroup ? "" : PhoneBox.Format(chat.Phone);
            ParsedChat       = loaded.Chat;
            FinishLoading();
        }
        catch (Exception ex) { ErrorMessage = ex.Message; }

        IsProcessing = false;
    }

    private void FinishLoading()
    {
        _suppressRegen = true;
        UseCustomDateRange = false;
        CustomStartDate = ChatDateRange?.Min ?? DateTime.Today;
        CustomEndDate   = ChatDateRange?.Max ?? DateTime.Today;
        _suppressRegen = false;
    }

    /// The folder holds a copy of the open chat's media; the previous chat's copy is removed.
    private void ReplaceMedia(string? dir)
    {
        var old = _extractedDir;
        _extractedDir = dir;
        if (old is not null && Directory.Exists(old))
            try { Directory.Delete(old, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }      // still open in a preview
    }

    public void Close() => ReplaceMedia(null);

    /// Copies of private chats that a previous run could not remove.
    public static void RemoveLeftovers()
    {
        foreach (var path in Directory.GetFileSystemEntries(Path.GetTempPath(), "Harbor_*"))
        {
            var name = Path.GetFileNameWithoutExtension(path)["Harbor_".Length..];
            if (!Guid.TryParse(name.Replace("in_", ""), out _)) continue;
            try { if (Directory.Exists(path)) Directory.Delete(path, true); else File.Delete(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    public IEnumerable<(string SenderRaw, string DisplayName, string Phone)> ResolvedGroupParticipants =>
        _parsedChat?.IsGroup == true
            ? _participants.Select(p => (p.SenderRaw, string.IsNullOrEmpty(p.DisplayName) ? p.SenderRaw : p.DisplayName, p.Phone))
            : [];

    public string ResolvedMyDisplayName =>
        _parsedChat?.IsGroup == true
            ? (_participants.FirstOrDefault(p => p.SenderRaw == MySenderRaw)?.DisplayName is { Length: > 0 } dn ? dn : MySenderRaw)
            : MyDisplayName;

    public string ResolvedMyPhone =>
        _parsedChat?.IsGroup == true
            ? (_participants.FirstOrDefault(p => p.SenderRaw == MySenderRaw)?.Phone ?? "")
            : MyPhone;

    public void RegeneratePreview()
    {
        if (FilteredChat is { } chat && _extractedDir is not null)
            GeneratePreviewHtml(chat, _extractedDir);
    }

    private void GeneratePreviewHtml(ParsedChat chat, string dir)
    {
        var html = HTMLGenerator.Generate(
            chat, MySenderRaw, ResolvedMyDisplayName, ResolvedMyPhone,
            OtherDisplayName, OtherPhone, IsWhatsAppBusiness,
            groupParticipants: ResolvedGroupParticipants,
            mediaBasePath: "", mediaDir: dir);

        var path = Path.Combine(dir, "_preview.html");
        File.WriteAllText(path, html, System.Text.Encoding.UTF8);
        PreviewHtmlPath = path;
    }

    public void SwapSides()
    {
        if (_parsedChat is null) return;
        var otherRaw = _parsedChat.Senders.FirstOrDefault(s => s != MySenderRaw) ?? "";
        MySenderRaw = otherRaw;
        (MyDisplayName, OtherDisplayName) = (OtherDisplayName, MyDisplayName);
        (MyPhone, OtherPhone)             = (OtherPhone, MyPhone);
        RegeneratePreview();
    }

    public async Task ExportToFolderAsync(string outputDir)
    {
        if (FilteredChat is not { } chat || _extractedDir is null) return;

        ErrorMessage = null;
        Status = "HTML yaradılır…";
        IsProcessing = true;

        try
        {
            await Task.Run(() =>
            {
                var mediaDir = Path.Combine(outputDir, "Media");
                Directory.CreateDirectory(outputDir);
                Directory.CreateDirectory(mediaDir);

                var referencedMedia = chat.Messages
                    .OfType<ChatMessage>()
                    .Where(m => m.Content is MessageContent.Media)
                    .Select(m => ((MessageContent.Media)m.Content).Filename)
                    .ToHashSet();

                var copied = 0;
                foreach (var file in Directory.GetFiles(_extractedDir))
                {
                    var fn = Path.GetFileName(file);
                    if (fn == "_chat.txt" || fn.StartsWith("_preview")) continue;
                    if (!referencedMedia.Contains(fn)) continue;
                    File.Copy(file, Path.Combine(mediaDir, fn), overwrite: true);
                    copied++;
                }

                var html     = HTMLGenerator.Generate(chat, MySenderRaw, ResolvedMyDisplayName, ResolvedMyPhone,
                    OtherDisplayName, OtherPhone, IsWhatsAppBusiness,
                    groupParticipants: ResolvedGroupParticipants, mediaDir: mediaDir);
                var htmlPath = Path.Combine(outputDir, "WhatsApp.html");
                File.WriteAllText(htmlPath, html, System.Text.Encoding.UTF8);

                if (copied == 0)
                    Directory.Delete(mediaDir);
            });
        }
        catch (Exception ex) { ErrorMessage = ex.Message; }

        IsProcessing = false;
    }

    private static (string chatName, bool isWhatsAppBusiness) DeriveChatDetails(string zipPath)
    {
        var base_ = Path.GetFileNameWithoutExtension(zipPath);

        // Prefix format (iOS / desktop): "WhatsApp Chat - Name"
        foreach (var p in new[] { "WhatsApp Business Chat - ", "WhatsApp Business Söhbəti - ", "WhatsApp Business Sohbeti - " })
            if (base_.StartsWith(p, StringComparison.OrdinalIgnoreCase)) return (base_[p.Length..], true);
        foreach (var p in new[] { "WhatsApp Chat - ", "WhatsApp Söhbəti - ", "WhatsApp Sohbeti - " })
            if (base_.StartsWith(p, StringComparison.OrdinalIgnoreCase)) return (base_[p.Length..], false);

        // Suffix format (Android Azerbaijani): "Name ilə WhatsApp söhbəti"
        foreach (var s in new[] { " ilə WhatsApp Biznes söhbəti", " ilə WhatsApp biznes söhbəti" })
            if (base_.EndsWith(s, StringComparison.OrdinalIgnoreCase)) return (base_[..^s.Length], true);
        foreach (var s in new[] { " ilə WhatsApp söhbəti", " ile WhatsApp sohbeti" })
            if (base_.EndsWith(s, StringComparison.OrdinalIgnoreCase)) return (base_[..^s.Length], false);

        return (base_, base_.Contains("Business", StringComparison.OrdinalIgnoreCase));
    }
}

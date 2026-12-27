using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ForkCode.Controls;
using ForkCode.Models;
using ForkCode.Services;
using ForkCode.Themes;

namespace ForkCode;

/// <summary>Hızlı aç satırı: dosya ya da komut.</summary>
public sealed record QuickItem(string Name, string Dir, string? FullPath, FileGlyph Glyph, string Hint = "", Action? Run = null);

public sealed class SearchHitItem
{
    public string FullPath { get; init; } = "";
    public int Line { get; init; }
    public int Col { get; init; }
    public int Length { get; init; }
    public string Pre { get; init; } = "";
    public string Match { get; init; } = "";
    public string Post { get; init; } = "";
    public string Tip { get; init; } = "";
}

public sealed class SearchGroup : ObservableObject
{
    public string Name { get; init; } = "";
    public string Dir { get; init; } = "";
    public string FullPath { get; init; } = "";
    public FileGlyph Glyph { get; init; } = null!;
    public List<SearchHitItem> Hits { get; } = new();
    private bool _expanded = true;
    public bool IsExpanded { get => _expanded; set => Set(ref _expanded, value); }
}

public partial class MainWindow : Window, IAgentHost
{
    private readonly AppSettings _settings = AppSettings.Instance;
    private readonly ObservableCollection<ChatItem> _chat = new();
    private readonly List<EditorTab> _tabs = new();
    private readonly EditorHost _host;
    private Conversation _conv = new();
    private SettingsPage? _settingsPage;
    private FileNode? _rootNode;
    private AgentService? _agent;
    private ToolExecutor? _shell;
    private string? _termDir; // where "cd" left the terminal panel
    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _termCts;
    private CancellationTokenSource? _searchCts;
    private double _terminalHeight = 220, _sidebarWidth = 260, _agentWidth = 440;
    private bool _stickToBottom = true;
    private bool _closingConfirmed;
    private List<QuickItem> _quickFiles = new();
    private readonly DispatcherTimer _workingTimer, _searchTimer, _autoSaveTimer;
    private int _workingDots;
    private readonly UsageMeter _usage = new();

    public MainWindow()
    {
        InitializeComponent();
        ChatList.ItemsSource = _chat;
        _chat.CollectionChanged += Chat_CollectionChanged;
        Composer.DataContext = _settings;
        UsageBox.DataContext = _usage;

        _host = new EditorHost(_settings);
        EditorHostSlot.Child = _host;
        _host.DirtyChanged += (id, d) => { if (TabById(id) is { } t) { t.IsDirty = d; if (d && _settings.AutoSave) RestartTimer(_autoSaveTimer!); } };
        _host.CursorChanged += c => { if (TabById(c.Id) is { } t) { t.Cursor = c; if (t == ActiveTab) { UpdateCursorStatus(); UpdateContextChip(); } } };
        _host.GestureForwarded += g => HandleGesture(g);
        _host.ZoomRequested += d => _settings.EditorFontSize = d == 0 ? 13.5 : _settings.EditorFontSize + d;
        _host.Failed += msg => Ui(() => { StatusText.Text = msg; AddItem(new NoticeChatItem { IsError = true, Text = msg + "\n" + L.T("WebView2 Runtime yüklü değilse:") + " https://developer.microsoft.com/microsoft-edge/webview2/" }); });

        StateChanged += (_, _) =>
        {
            RootGrid.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
            GlassFrame.CornerRadius = new CornerRadius(WindowState == WindowState.Maximized ? 0 : 14); // tam ekranda köşe yuvarlanmaz
            MaxIcon.Data =(Geometry)FindResource(WindowState == WindowState.Maximized ? "I.Restore" : "I.Max");
        };
        PreviewKeyDown += Window_PreviewKeyDown;
        Closing += MainWindow_Closing;

        _workingTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _workingTimer.Tick += (_, _) => WorkingText.Text = L.T("Çalışıyor") + new string('.', _workingDots = (_workingDots + 1) % 4);
        _searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
        _searchTimer.Tick += async (_, _) => { _searchTimer.Stop(); await RunSearchAsync(); };
        _autoSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        _autoSaveTimer.Tick += async (_, _) => { _autoSaveTimer.Stop(); await SaveAllAsync(quiet: true); };

        _settings.PropertyChanged += Settings_PropertyChanged;
        ThemeManager.ThemeChanged += ApplyWindowTheme;
        ModelCatalog.Changed += () => Ui(UpdateModelLabel);
        ApplyAllSettings();
        UpdateModelLabel();
        BuildSuggestions();
        BuildWelcomeActions();
        _ = ModelCatalog.RefreshAsync(_settings);

        // `ForkCode.exe <klasör>` ile doğrudan klasör açılabilir
        var args = Environment.GetCommandLineArgs().Skip(1).ToArray();
        var argFolder = args.FirstOrDefault(a => !a.StartsWith("--") && Directory.Exists(a));
        Loaded += async (_, _) =>
        {
            if (argFolder != null) await LoadFolderAsync(Path.GetFullPath(argFolder));
            else if (_settings.OpenLastFolder && !string.IsNullOrEmpty(_settings.LastFolder) && Directory.Exists(_settings.LastFolder))
                await LoadFolderAsync(_settings.LastFolder);
            UpdateWelcome();
            // Sınama ve resim çekme açılışlarında (--demo ...) ağa çıkılmaz.
            if (_settings.CheckForUpdates && !args.Any(a => a.StartsWith("--"))) _ = ShowNewerVersionAsync();
            if (args.Contains("--attachtest") && _rootNode != null)
            {
                AddAttachmentFile(Path.Combine(_rootNode.FullPath, "forkcode.ico"));
                AddAttachmentFile(Path.Combine(_rootNode.FullPath, "App.xaml"));
                AddAttachmentFile(Path.Combine(_rootNode.FullPath, "Themes"));
            }
            if (args.Contains("--demo"))
            {
                AddDemoItems();
                if (_rootNode != null && EnumerateProjectFiles(_rootNode.FullPath).FirstOrDefault(f => f.EndsWith(".cs")) is { } cs) OpenFile(cs, line: 12);
            }
            if (args.Contains("--settings")) OpenSettings();
            if (args.Contains("--providers")) OpenSettings(L.T("Sağlayıcılar"));
            if (args.Contains("--appearance")) OpenSettings(L.T("Görünüm"));
            if (args.Contains("--agentpage")) OpenSettings("Agent");
            if (args.Contains("--models")) _ = Dispatcher.BeginInvoke(() => RouteButton_Click(RouteButton, new RoutedEventArgs()), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            if (args.Contains("--modes")) _ = Dispatcher.BeginInvoke(() => ModeButton_Click(ModeButton, new RoutedEventArgs()), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            if (args.Contains("--quickopen")) ShowQuickOpen();
            if (args.Contains("--logos")) _ = Dispatcher.BeginInvoke(ShowLogoSheet, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            if (args.Contains("--search")) { SearchTab.IsChecked = true; SearchBox.Text = "Anim.FadeIn"; }
        };
    }

    private Version? _newer;

    private async Task ShowNewerVersionAsync()
    {
        var current = typeof(MainWindow).Assembly.GetName().Version;
        if (current is null || await UpdateCheck.NewerAsync(current) is not { } newer) return;
        _newer = newer;
        UpdateButton.Content = L.F("Yeni sürüm: {0}", newer.ToString(3));
        UpdateButton.Visibility = Visibility.Visible;
    }

    private void UpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_newer is null) return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(UpdateCheck.PageOf(_newer)) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { }
    }

    /// <summary>`ForkCode.exe --demo`: API çağırmadan chat arayüzünü örnek içerikle gösterir.</summary>
    private void AddDemoItems()
    {
        ChatTitle.Text = L.T("Login hatasını düzelt");
        _chat.Add(new UserChatItem { Text = L.T("Login olurken null reference hatası alıyorum, düzeltir misin?"), ContextFile = "src/Auth/LoginService.cs", Route = null });
        RouteItem(new ThinkingChatItem { Text = L.T("Kullanıcı login akışında NRE alıyor. Önce LoginService'e bakıp user lookup kısmını kontrol etmeliyim."), IsActive = false });
        RouteItem(new AssistantChatItem { Text = L.T("Bi login akışına bakayım.") });
        RouteItem(new ToolChatItem { Kind = ToolKind.Search, ToolName = "search", Verb = L.T("Aradı"), Detail = "FindUserAsync", State = ToolState.Done, Output = "src/Auth/LoginService.cs:42: var user = await _repo.FindUserAsync(email);" });
        RouteItem(new ToolChatItem { Kind = ToolKind.Read, ToolName = "read_file", Verb = L.T("Okudu"), Detail = "src/Auth/LoginService.cs", State = ToolState.Done });
        RouteItem(new AssistantChatItem { Text = L.T("Dosyayı buldum, klasör yapısına da bakayım.") });
        RouteItem(new ToolChatItem { Kind = ToolKind.Command, ToolName = "run_command", Verb = L.T("Çalıştırdı"), Detail = "Get-ChildItem -Force | Select-Object Name, Length", State = ToolState.Done, Output = "Name      Length\n----      ------\nsrc\nForkCode.sln  2104" });
        RouteItem(new ToolChatItem { Kind = ToolKind.Other, ToolName = "notify_user", Verb = L.T("Bildirdi"), State = ToolState.Done });
        RouteItem(new AssistantChatItem { Text = L.T("Aynı null hatası `ResetPasswordAsync` içinde de var, onu da düzelteceğim."), IsNote = true });
        RouteItem(new ToolChatItem { Kind = ToolKind.Read, ToolName = "read_file", Verb = L.T("Okudu"), Detail = "src/Auth/PasswordService.cs", State = ToolState.Done });
        RouteItem(new AssistantChatItem { Text = L.T("Sorun `FindUserAsync` sonucunun **null kontrolü yapılmadan** kullanılması. Kullanıcı bulunamazsa `user.PasswordHash` patlıyor.\n\nŞunu yapıyorum:\n- null kontrolü ekle\n- anlamlı bir hata dön") });
        var (diff, add, del) = DiffBuilder.Build(
            "public async Task<LoginResult> LoginAsync(string email, string password)\n{\n    var user = await _repo.FindUserAsync(email);\n    if (!_hasher.Verify(password, user.PasswordHash))\n        return LoginResult.Fail(\"Wrong password\");\n    return LoginResult.Ok(user);\n}",
            "public async Task<LoginResult> LoginAsync(string email, string password)\n{\n    var user = await _repo.FindUserAsync(email);\n    if (user is null)\n        return LoginResult.Fail(\"User not found\");\n    if (!_hasher.Verify(password, user.PasswordHash))\n        return LoginResult.Fail(\"Wrong password\");\n    return LoginResult.Ok(user);\n}");
        RouteItem(new ToolChatItem { Kind = ToolKind.Edit, ToolName = "edit_file", Verb = L.T("Düzenledi"), Detail = "src/Auth/LoginService.cs", Diff = diff, Added = add, Removed = del, IsExpanded = true, State = ToolState.Done, FullPath = "x", HadOriginal = true });
        RouteItem(new ToolChatItem { Kind = ToolKind.Edit, ToolName = "write_file", Verb = L.T("Yeniden yazdı"), Detail = "core/stats.py", Diff = diff, Added = 30, Removed = 12, State = ToolState.Done, FullPath = "x", HadOriginal = true });
        RouteItem(new ToolChatItem { Kind = ToolKind.Screen, ToolName = "screenshot", Verb = L.T("Ekran görüntüsü aldı"), Detail = L.T("tam ekran"), State = ToolState.Done });
        RouteItem(new ToolChatItem { Kind = ToolKind.Command, ToolName = "run_command", Verb = L.T("Çalıştırıyor"), Detail = "dotnet test", Output = "dotnet test --configuration Release", IsExpanded = true, State = ToolState.WaitingApproval });
        _usage.Add(new TokenUsage(37_300, 31_000, 900));
    }

    /// <summary>`--logos`: tüm üretici logolarını bir kartta gösterir (görsel kontrol için).</summary>
    private void ShowLogoSheet()
    {
        var wrap = new WrapPanel { Margin = new Thickness(6) };
        foreach (var v in new[] { "anthropic", "openai", "google", "meta", "mistral", "deepseek", "xai", "qwen", "moonshot", "zhipu", "microsoft", "nvidia", "cohere", "ollama", "groq", "minimax", "perplexity", "amazon", "openrouter", "custom", "orcaless" })
        {
            var sp = new StackPanel { Width = 72, Margin = new Thickness(4, 6, 4, 6) };
            sp.Children.Add(new BrandLogo { Vendor = v, Size = 32, HorizontalAlignment = HorizontalAlignment.Center });
            var t = new TextBlock { Text = ModelCatalog.VendorName(v), FontSize = 10.5, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 5, 0, 0) };
            t.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            sp.Children.Add(t);
            wrap.Children.Add(sp);
        }
        FloatMenu.Show(ChatTitle, wrap, System.Windows.Controls.Primitives.PlacementMode.Bottom, 560, -200, 40).StaysOpen = true;
    }
    // =========================================================== Pencere / tema
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetFocus();

    [DllImport("user32.dll")]
    private static extern bool IsChild(IntPtr parent, IntPtr child);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint code, uint mapType);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyWindowTheme();
    }

    private void ApplyWindowTheme()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        int dark = ThemeManager.Current?.IsLight == true ? 0 : 1;
        DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int)); // DWMWA_USE_IMMERSIVE_DARK_MODE
    }

    private int _themeFadeId;

    /// <summary>Eski görünümün resmini üstte tutup eriterek yeni temaya yumuşak geçer.</summary>
    private void SwitchTheme()
    {
        if (!Anim.Enabled || !IsLoaded || Shell.ActualWidth < 1 || WindowState == WindowState.Minimized) { ThemeManager.Apply(_settings.Theme); return; }
        var dpi = VisualTreeHelper.GetDpi(this);
        var shot = new System.Windows.Media.Imaging.RenderTargetBitmap((int)Math.Ceiling(Shell.ActualWidth * dpi.DpiScaleX), (int)Math.Ceiling(Shell.ActualHeight * dpi.DpiScaleY),
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        // Pencere zemini resme dahil değil; saydam kalan yerler yeni temayı erkenden göstermesin
        var bg = new DrawingVisual();
        using (var dc = bg.RenderOpen()) dc.DrawRectangle(Background, null, new Rect(Shell.RenderSize));
        shot.Render(bg);
        shot.Render(Shell); // geçiş ortasında yeniden değişirse yarım hali de resme girer, sıçrama olmaz
        shot.Freeze();

        ThemeFade.BeginAnimation(OpacityProperty, null);
        ThemeFade.Source = shot;
        ThemeFade.Opacity = 1;
        ThemeFade.Visibility = Visibility.Visible;
        ThemeManager.Apply(_settings.Theme);

        int id = ++_themeFadeId;
        // Yeni tema ilk kez çizildikten sonra başlat, yoksa animasyonun başı kaybolur
        Dispatcher.BeginInvoke(() =>
        {
            if (id != _themeFadeId) return;
            var fade = new System.Windows.Media.Animation.DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(750))
            {
                EasingFunction = new System.Windows.Media.Animation.SineEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseInOut },
            };
            fade.Completed += (_, _) =>
            {
                if (id != _themeFadeId) return;
                ThemeFade.Visibility = Visibility.Collapsed;
                ThemeFade.Source = null;
            };
            ThemeFade.BeginAnimation(OpacityProperty, fade);
        }, DispatcherPriority.ContextIdle);
    }

    private void ApplyAllSettings()
    {
        foreach (var p in new[] { nameof(AppSettings.UiScale), nameof(AppSettings.ShowStatusBar), nameof(AppSettings.TerminalFontSize),
                                  nameof(AppSettings.CompactExplorer), nameof(AppSettings.Shell), nameof(AppSettings.SendEditorContext), nameof(AppSettings.AgentMode), nameof(AppSettings.Approval),
                                  nameof(AppSettings.UiFont), nameof(AppSettings.UiTextStyle) })
            Settings_PropertyChanged(this, new PropertyChangedEventArgs(p));
    }

    private void Settings_PropertyChanged(object? sender, PropertyChangedEventArgs e) => Ui(() =>
    {
        switch (e.PropertyName)
        {
            case nameof(AppSettings.Theme): SwitchTheme(); break;
            case nameof(AppSettings.Animations): Anim.Enabled = _settings.Animations; break;
            case nameof(AppSettings.UiScale):
                RootGrid.LayoutTransform = Math.Abs(_settings.UiScale - 1) < 0.001 ? Transform.Identity : new ScaleTransform(_settings.UiScale, _settings.UiScale);
                break;
            case nameof(AppSettings.ShowStatusBar): StatusRow.Height = new GridLength(_settings.ShowStatusBar ? 27 : 0); break;
            case nameof(AppSettings.TerminalFontSize):
                TerminalOutput.FontSize = TerminalInput.FontSize = _settings.TerminalFontSize; break;
            case nameof(AppSettings.CompactExplorer):
                FileTree.Resources["TreeRowMargin"] = _settings.CompactExplorer ? new Thickness(0, -2, 0, -2) : new Thickness(0); break;
            case nameof(AppSettings.Shell):
                ShellLabel.Text = _settings.Shell switch { "pwsh" => "PowerShell 7", "cmd" => "cmd", _ => "Windows PowerShell" }; break;
            case nameof(AppSettings.SendEditorContext): UpdateContextChip(); break;
            case nameof(AppSettings.AgentMode): UpdateMode(); break;
            case nameof(AppSettings.Approval): UpdateApproval(); break;
            case nameof(AppSettings.UiFont): UiText.ApplyFont(_settings); break;
            case nameof(AppSettings.UiTextStyle): UiText.ApplyRendering(this, _settings); break;
            case nameof(AppSettings.RouterMode) or nameof(AppSettings.Effort) or nameof(AppSettings.FastModel) or nameof(AppSettings.BalancedModel)
                or nameof(AppSettings.PowerModel) or nameof(AppSettings.MaxModel) or nameof(AppSettings.SelectedModel):
                UpdateModelLabel(); break;
        }
    });

    // =========================================================== IAgentHost
    // Neyin sorulacağı Approvals'ta; kullanıcı sohbetin üstünden seçer. Geri alma her diff kartında durur.
    public string Approval => _settings.Approval;
    public void OnUsage(TokenUsage usage) => Ui(() => _usage.Add(usage));

    public void AddItem(ChatItem item) => Ui(() => RouteItem(item));

    // Codex tarzı çalışma listesi: düşünce, araç adımları VE aradaki kısa açıklamalar ("bi bakayım...")
    // tek listede toplanır. Listenin dışına sadece iş bitince son cevap ve iş ortasındaki önemli mesajlar çıkar.
    private ActivityGroupChatItem? _group;
    // Listenin altında akan son metin. Ardından yeni adım gelirse ve önemli değilse listeye katlanır;
    // gelmezse (iş bitti) cevap olarak dışarıda kalır.
    private AssistantChatItem? _pendingText;

    private void RouteItem(ChatItem item)
    {
        // notify_user aracının kendisi listede satır olarak görünmez; mesajı aşağıda not olarak gelir
        if (item is ToolChatItem { ToolName: "notify_user" }) return;

        if (item is AssistantChatItem { IsNote: true } note)
        {
            // Önemli bildirim: önceki anlatım listeye katlanır, liste kapanır, not dışarıda durur, sonraki adımlar yeni listeye
            if (_pendingText != null && !IsImportant(_pendingText.Text)) FoldPending();
            CloseGroup();
            _chat.Add(note);
            return;
        }
        if (item is AssistantChatItem a)
        {
            if (_pendingText != null) FoldPending();
            _chat.Add(a);
            _pendingText = a;
        }
        else if (item is ThinkingChatItem or ToolChatItem)
        {
            if (_pendingText != null)
            {
                if (IsImportant(_pendingText.Text)) { CloseGroup(); }  // önemli: dışarıda kalır, yeni liste başlar
                else FoldPending();
            }
            if (_group is null || !_group.IsActive) { _group = new ActivityGroupChatItem(); _chat.Add(_group); }
            _group.Add(item);
        }
        else
        {
            CloseGroup();
            _chat.Add(item);
        }
    }

    /// <summary>Alttaki ara metni ("bi bakayım...") çalışma listesinin içine taşır.</summary>
    private void FoldPending()
    {
        var t = _pendingText!;
        _pendingText = null;
        int at = _chat.IndexOf(t);
        if (at < 0) return;
        _chat.RemoveAt(at);
        if (_group is null || !_group.IsActive) { _group = new ActivityGroupChatItem(); _chat.Insert(at, _group); }
        _group.Add(t);
    }

    /// <summary>Ara metin kullanıcının görmesi gereken bir şey mi (bulgu, sorun, plan) yoksa "bi bakayım" gibi anlatım mı.</summary>
    private static bool IsImportant(string text)
    {
        var t = text.Trim();
        if (t.Length >= 450 || t.Contains("```")) return true;
        int listLines = t.Split('\n').Count(l => System.Text.RegularExpressions.Regex.IsMatch(l.TrimStart(), @"^([-*•]|\d+[.)])\s|^#{1,4}\s"));
        return listLines >= 2;
    }

    /// <summary>Listeyi kapatır (özet satırına katlanır). Alttaki metin cevap olarak dışarıda kalır.</summary>
    private void CloseGroup()
    {
        _pendingText = null;
        if (_group is null) return;
        _group.IsActive = false;
        _group.IsExpanded = false;
        _group = null;
    }

    private void ActivityHeader_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ActivityGroupChatItem g) g.IsExpanded = !g.IsExpanded;
    }

    public void OnFileChanged(string fullPath) => Ui(() =>
    {
        RefreshTree();
        bool isDir = Directory.Exists(fullPath);
        foreach (var tab in _tabs.ToList())
        {
            if (!isDir && !tab.FilePath.Equals(fullPath, StringComparison.OrdinalIgnoreCase)) continue;
            if (!File.Exists(tab.FilePath)) { _ = CloseTabAsync(tab, force: true); continue; }
            if (!tab.IsDirty) tab.ReloadFromDisk();
        }
        _quickFiles.Clear();
    });

    public void AppendTerminal(string line) => Ui(() =>
    {
        TerminalOutput.AppendText(line + Environment.NewLine);
        if (TerminalOutput.Text.Length > 300_000) TerminalOutput.Text = TerminalOutput.Text[^200_000..];
        TerminalOutput.ScrollToEnd();
    });

    private void Ui(Action a)
    {
        if (Dispatcher.CheckAccess()) a();
        else Dispatcher.BeginInvoke(a);
    }

    private static void RestartTimer(DispatcherTimer t) { t.Stop(); t.Start(); }

    // =========================================================== Klasör / gezgin
    private void OpenFolder_Click(object sender, RoutedEventArgs e) => PickFolder();

    private void FileMenu_Click(object sender, RoutedEventArgs e)
    {
        var b = (Button)sender;
        b.ContextMenu.PlacementTarget = b;
        b.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        b.ContextMenu.IsOpen = true;
    }

    private async void PickFolder()
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = L.T("Çalışma klasörünü seç") };
        if (dlg.ShowDialog(this) == true) await LoadFolderAsync(dlg.FolderName);
    }

    private async Task LoadFolderAsync(string path)
    {
        if (!await ConfirmDiscardAllAsync()) return;
        foreach (var t in _tabs.ToList()) await CloseTabAsync(t, force: true);
        _cts?.Cancel();

        _rootNode = new FileNode(path, true) { IsExpanded = true };
        FileTree.ItemsSource = _rootNode.Children;
        EmptyExplorer.Visibility = Visibility.Collapsed;
        var name = Path.GetFileName(path.TrimEnd('\\'));
        ExplorerTitle.Text = name.ToUpperInvariant();
        TitleText.Text = name;
        TerminalCwd.Text = path;
        Title = name + " — ForkCode";

        _settings.LastFolder = path;
        _shell = new ToolExecutor(path);
        _termDir = null;
        _quickFiles.Clear();
        SearchResults.ItemsSource = null;
        SearchSummary.Text = "";
        CreateAgent();
        ResetChat();
        StatusText.Text = path;
        UpdateWelcome();
        Anim.FadeIn(FileTree, 6, 200);
    }

    private void CreateAgent()
    {
        if (_rootNode is null) return;
        try { _agent = new AgentService(_rootNode.FullPath, _settings); }
        catch (Exception ex)
        {
            _agent = null;
            AddItem(new NoticeChatItem { IsError = true, Text = L.T("Agent başlatılamadı: ") + ex.Message });
        }
    }

    private void RefreshTree()
    {
        if (_rootNode is null) return;
        var expanded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Collect(FileNode n) { foreach (var c in n.Children) if (c.IsDirectory && c.IsExpanded) { expanded.Add(c.FullPath); Collect(c); } }
        Collect(_rootNode);
        _rootNode.Load();
        void Restore(FileNode n) { foreach (var c in n.Children) if (c.IsDirectory && expanded.Contains(c.FullPath)) { c.IsExpanded = true; Restore(c); } }
        Restore(_rootNode);
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) { RefreshTree(); _quickFiles.Clear(); }

    /// <summary>Klasör satırının herhangi bir yerine tek tıklama aç/kapa yapar (sadece oka değil).</summary>
    private void FileTree_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        DependencyObject? d = e.OriginalSource as DependencyObject;
        while (d != null && d is not TreeViewItem)
        {
            if (d is System.Windows.Controls.Primitives.ToggleButton) return; // ok kendi işini yapar
            d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        if (d is not TreeViewItem { DataContext: FileNode { IsDirectory: true } node } tvi) return;
        e.Handled = true; // çift tıklamada iki kez dönmesin
        if (e.ClickCount == 1) node.IsExpanded = !node.IsExpanded;
        tvi.IsSelected = true;
        tvi.Focus();
    }

    private void FileTree_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FileTree.SelectedItem is FileNode { IsDirectory: false } n) OpenFile(n.FullPath);
    }

    private void FileTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is FileNode { IsDirectory: false } n && Mouse.LeftButton == MouseButtonState.Pressed) OpenFile(n.FullPath);
    }

    private void FileTree_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && FileTree.SelectedItem is FileNode { IsDirectory: false } n) OpenFile(n.FullPath);
    }

    private void ActivityChanged(object sender, RoutedEventArgs e)
    {
        if (ExplorerView is null) return;
        bool search = SearchTab.IsChecked == true;
        var show = search ? SearchView : ExplorerView;
        (search ? ExplorerView : SearchView).Visibility = Visibility.Collapsed;
        Anim.FadeIn(show, 0, 160);
        if (Anim.Settled(SidebarCol) < 1) Anim.Length(SidebarCol, _sidebarWidth);
        if (search) Dispatcher.BeginInvoke(() => { FocusWpf(); SearchBox.Focus(); SearchBox.SelectAll(); }, DispatcherPriority.Input);
    }

    // =========================================================== Proje araması (kendi arka plan aramamız)
    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => RestartTimer(_searchTimer);
    private void SearchOption_Click(object sender, RoutedEventArgs e) => RestartTimer(_searchTimer);

    private async void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        _searchTimer.Stop();
        await RunSearchAsync();
    }

    private static readonly HashSet<string> BinaryExt = new(StringComparer.OrdinalIgnoreCase)
    {
        ".dll", ".exe", ".pdb", ".obj", ".bin", ".png", ".jpg", ".jpeg", ".gif", ".ico", ".bmp", ".webp", ".pdf", ".zip", ".7z", ".rar",
        ".gz", ".tar", ".woff", ".woff2", ".ttf", ".otf", ".mp3", ".mp4", ".wav", ".so", ".dylib", ".lib", ".a", ".class", ".jar", ".nupkg", ".snk", ".cache",
    };

    private async Task RunSearchAsync()
    {
        _searchCts?.Cancel();
        var q = SearchBox.Text;
        if (_rootNode is null) { SearchSummary.Text = L.T("Önce bir klasör aç."); return; }
        if (q.Length == 0) { SearchResults.ItemsSource = null; SearchSummary.Text = ""; return; }

        Regex rx;
        try
        {
            var pat = SearchRegex.IsChecked == true ? q : Regex.Escape(q);
            if (SearchWord.IsChecked == true) pat = $@"\b(?:{pat})\b";
            var o = RegexOptions.CultureInvariant | (SearchCase.IsChecked == true ? RegexOptions.None : RegexOptions.IgnoreCase);
            rx = new Regex(pat, o, TimeSpan.FromMilliseconds(250));
        }
        catch (ArgumentException ex) { SearchSummary.Text = L.T("Geçersiz regex: ") + ex.Message; return; }

        var globs = SearchGlob.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(g => g.Replace('\\', '/')).ToArray();
        var cts = _searchCts = new CancellationTokenSource();
        var root = _rootNode.FullPath;
        SearchSummary.Text = L.T("Aranıyor…");
        (List<SearchGroup> groups, int total, bool capped) res;
        try { res = await Task.Run(() => SearchFiles(root, rx, globs, cts.Token), cts.Token); }
        catch (OperationCanceledException) { return; }
        if (cts.IsCancellationRequested) return;

        SearchResults.ItemsSource = res.groups;
        SearchSummary.Text = res.total == 0 ? L.T("Sonuç yok")
            : L.F("{0} sonuç, {1} dosya", res.total + (res.capped ? "+" : ""), res.groups.Count);
        Anim.FadeIn(SearchResults, 4, 160);
    }

    private static (List<SearchGroup>, int, bool) SearchFiles(string root, Regex rx, string[] globs, CancellationToken ct)
    {
        const int MaxTotal = 5000, MaxPerFile = 400;
        var groups = new List<SearchGroup>();
        int total = 0;
        bool capped = false;
        var globRx = globs.Select(GlobToRegex).ToArray();

        foreach (var file in EnumerateProjectFiles(root))
        {
            ct.ThrowIfCancellationRequested();
            if (BinaryExt.Contains(Path.GetExtension(file))) continue;
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (globRx.Length > 0 && !globRx.Any(g => g(rel))) continue;
            string text;
            try
            {
                var fi = new FileInfo(file);
                if (fi.Length > 4_000_000) continue;
                text = File.ReadAllText(file);
            }
            catch { continue; }
            if (text.AsSpan(0, Math.Min(text.Length, 8000)).Contains('\0')) continue;

            SearchGroup? group = null;
            int lineNo = 0;
            foreach (var raw in text.Split('\n'))
            {
                lineNo++;
                var line = raw.TrimEnd('\r');
                Match m;
                try { m = rx.Match(line); } catch (RegexMatchTimeoutException) { continue; }
                if (!m.Success || m.Length == 0) continue;

                group ??= new SearchGroup
                {
                    Name = Path.GetFileName(file), FullPath = file, Glyph = FileIcons.For(file),
                    Dir = Path.GetDirectoryName(rel)?.Replace('\\', '/') ?? "",
                };
                int lead = line.Length - line.TrimStart().Length;
                int start = Math.Max(lead, m.Index - 14);
                var pre = (start > lead ? "…" : "") + line[start..m.Index];
                var post = line[(m.Index + m.Length)..];
                if (post.Length > 160) post = post[..160];
                group.Hits.Add(new SearchHitItem
                {
                    FullPath = file, Line = lineNo, Col = m.Index + 1, Length = m.Length,
                    Pre = pre, Match = m.Value.Length > 200 ? m.Value[..200] : m.Value, Post = post,
                    Tip = $"{rel}:{lineNo}",
                });
                total++;
                if (group.Hits.Count >= MaxPerFile) break;
                if (total >= MaxTotal) { capped = true; break; }
            }
            if (group != null) groups.Add(group);
            if (capped) break;
        }
        groups.Sort((a, b) => string.Compare(a.Dir + "/" + a.Name, b.Dir + "/" + b.Name, StringComparison.OrdinalIgnoreCase));
        return (groups, total, capped);
    }

    /// <summary>"*.cs" → dosya adına; "src/" veya "src/**/*.ts" → göreli yola uygulanır.</summary>
    private static Func<string, bool> GlobToRegex(string glob)
    {
        bool wild = glob.Contains('*') || glob.Contains('?');
        if (!wild) return rel => rel.Contains(glob, StringComparison.OrdinalIgnoreCase);
        var pattern = "^" + Regex.Escape(glob).Replace(@"\*\*/", "(.*/)?").Replace(@"\*\*", ".*").Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]") + "$";
        var r = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return glob.Contains('/') ? rel => r.IsMatch(rel) : rel => r.IsMatch(rel[(rel.LastIndexOf('/') + 1)..]);
    }

    private void SearchGroup_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is SearchGroup g) g.IsExpanded = !g.IsExpanded;
    }

    private void SearchHit_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is SearchHitItem h) OpenFile(h.FullPath, h.Line, h.Col, h.Length);
    }

    private void CollapseSearch_Click(object sender, RoutedEventArgs e)
    {
        if (SearchResults.ItemsSource is not List<SearchGroup> groups || groups.Count == 0) return;
        bool expand = groups.All(g => !g.IsExpanded);
        foreach (var g in groups) g.IsExpanded = expand;
    }

    // =========================================================== Hızlı aç (Ctrl+P) — Popup, WebView2'nin üstünde görünür
    private void QuickOpen_Click(object sender, RoutedEventArgs e) => ShowQuickOpen();
    private void CommandBox_MouseUp(object sender, MouseButtonEventArgs e) => ShowQuickOpen();

    private void ShowQuickOpen(string prefix = "")
    {
        if (_rootNode != null && _quickFiles.Count == 0)
        {
            var root = _rootNode.FullPath;
            _quickFiles = EnumerateProjectFiles(root).Take(20_000).Select(f =>
            {
                var rel = Path.GetRelativePath(root, f);
                return new QuickItem(Path.GetFileName(f), Path.GetDirectoryName(rel)?.Replace('\\', '/') ?? "", f, FileIcons.For(f));
            }).ToList();
        }
        FocusWpf();
        double w = RootGrid.ActualWidth;
        QuickOpenPopup.HorizontalOffset = Math.Max(0, (w - QuickOpenCard.Width - 48) / 2);
        QuickOpenPopup.VerticalOffset = 36;
        QuickOpenPopup.IsOpen = true;
        Anim.FadeIn(QuickOpenCard, -12, 170, 0.93);
        QuickOpenBox.Text = prefix;
        QuickOpenBox.CaretIndex = prefix.Length;
        FilterQuickOpen();
        Dispatcher.BeginInvoke(() => Keyboard.Focus(QuickOpenBox), DispatcherPriority.Input);
    }

    private void HideQuickOpen() => QuickOpenPopup.IsOpen = false;

    private void QuickOpenPopup_Closed(object? sender, EventArgs e)
    {
        if (ActiveTab is { } t) Dispatcher.BeginInvoke(() => _host.FocusEditor(), DispatcherPriority.Input);
    }

    private static IEnumerable<string> EnumerateProjectFiles(string dir)
    {
        var stack = new Stack<string>();
        stack.Push(dir);
        while (stack.Count > 0)
        {
            var d = stack.Pop();
            string[] files = [], dirs = [];
            try { files = Directory.GetFiles(d); dirs = Directory.GetDirectories(d); } catch { }
            foreach (var f in files) yield return f;
            foreach (var s in dirs) if (!FileNode.IgnoredDirs.Contains(Path.GetFileName(s))) stack.Push(s);
        }
    }

    private FileGlyph CmdGlyph(string icon) => new((Geometry)FindResource(icon), ThemeManager.Brush("Muted"));

    private List<QuickItem> Commands()
    {
        var list = new List<QuickItem>
        {
            new(L.T("Ayarlar"), "", null, CmdGlyph("I.Settings"), "Ctrl+,", () => OpenSettings()),
            new(L.T("Klasör aç"), "", null, CmdGlyph("I.FolderOpen"), "Ctrl+O", PickFolder),
            new(L.T("Yeni dosya"), "", null, CmdGlyph("I.Plus"), "Ctrl+N", () => NewFile_Click(this, new RoutedEventArgs())),
            new(L.T("Tümünü kaydet"), "", null, CmdGlyph("I.Check"), "Ctrl+Shift+S", () => _ = SaveAllAsync()),
            new(L.T("Satıra git"), "", null, CmdGlyph("I.ChevronRight"), "Ctrl+G", GotoLine),
            new(L.T("Projede ara"), "", null, CmdGlyph("I.Search"), "Ctrl+Shift+F", () => HandleGesture("Ctrl+Shift+F")),
            new(L.T("Terminal aç / kapat"), "", null, CmdGlyph("I.Terminal"), "Ctrl+J", ToggleTerminal),
            new(L.T("Kenar çubuğu aç / kapat"), "", null, CmdGlyph("I.PanelLeft"), "Ctrl+B", ToggleSidebar),
            new(L.T("Agent paneli aç / kapat"), "", null, CmdGlyph("I.PanelRight"), "Ctrl+I", ToggleAgent),
            new(L.T("Yeni sohbet"), "", null, CmdGlyph("I.Sparkle"), "", () => NewChat_Click(this, new RoutedEventArgs())),
            new(L.T("Sağlayıcılar ve API key'ler"), "", null, CmdGlyph("I.Plug"), "", () => OpenSettings(L.T("Sağlayıcılar"))),
            new(L.T("Model seç"), "", null, CmdGlyph("I.Route"), "", () => RouteButton_Click(this, new RoutedEventArgs())),
            new(L.T("Klavye kısayolları"), "", null, CmdGlyph("I.Keyboard"), "", () => OpenSettings(L.T("Kısayollar"))),
            new(L.T("Özel talimatlar"), "", null, CmdGlyph("I.User"), "", () => OpenSettings(L.T("Talimatlar"))),
            new(L.T("Hakkında"), "", null, CmdGlyph("I.Info"), "", () => OpenSettings(L.T("Hakkında"))),
        };
        foreach (var t in ThemeManager.All)
            list.Add(new(L.T("Tema: ") + t.Name, "", null, CmdGlyph("I.Palette"), t.Id == _settings.Theme ? "aktif" : "", () => _settings.Theme = t.Id));
        return list;
    }

    private void FilterQuickOpen()
    {
        var raw = QuickOpenBox.Text;
        List<QuickItem> items;
        if (raw.StartsWith('>'))
        {
            var q = raw[1..].Trim();
            items = Commands().Where(c => q.Length == 0 || c.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase)).ToList();
            QuickOpenMode.Text = L.T("Komutlar");
        }
        else if (raw.StartsWith(':'))
        {
            var q = raw[1..].Trim();
            items = new();
            if (ActiveTab is { } tab && int.TryParse(q.Split(':')[0], out int ln) && ln > 0)
            {
                int col = q.Contains(':') && int.TryParse(q.Split(':')[1], out int c) ? c : 1;
                items.Add(new QuickItem(L.F("Satır {0}", ln) + (col > 1 ? L.F(", sütun {0}", col) : ""), Path.GetFileName(tab.FilePath), null,
                    CmdGlyph("I.ChevronRight"), "Enter", () => { _host.Reveal(tab.Id, ln, col); }));
            }
            QuickOpenMode.Text = ActiveTab is null ? L.T("Açık dosya yok") : L.F("Satıra git · {0} satır", ActiveTab.Cursor?.Lines ?? 0);
        }
        else
        {
            var q = raw.Trim();
            if (_rootNode is null)
            {
                items = Commands().Take(3).ToList();
                QuickOpenMode.Text = L.T("Klasör açık değil");
            }
            else
            {
                IEnumerable<QuickItem> src = _quickFiles;
                if (q.Length > 0)
                    src = _quickFiles.Select(i => (i, s: Score(i, q))).Where(x => x.s > 0)
                        .OrderByDescending(x => x.s).ThenBy(x => x.i.Name.Length).Select(x => x.i);
                else
                {
                    // Önce açık sekmeler
                    var open = _tabs.Select(t => t.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    src = _quickFiles.OrderByDescending(i => open.Contains(i.FullPath!));
                }
                items = src.Take(80).ToList();
                QuickOpenMode.Text = L.F("{0} dosya", _quickFiles.Count);
            }
        }
        QuickOpenList.ItemsSource = items;
        if (items.Count > 0) QuickOpenList.SelectedIndex = 0;
    }

    // Fuzzy skor: isim başı > isimde geçiyor > yolda geçiyor > sıralı harf eşleşmesi
    private static int Score(QuickItem i, string q)
    {
        if (i.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase)) return 100;
        if (i.Name.Contains(q, StringComparison.OrdinalIgnoreCase)) return 80;
        var full = i.Dir + "/" + i.Name;
        if (full.Contains(q, StringComparison.OrdinalIgnoreCase)) return 50;
        int k = 0;
        foreach (var ch in full) if (k < q.Length && char.ToLowerInvariant(ch) == char.ToLowerInvariant(q[k])) k++;
        return k == q.Length ? 20 : 0;
    }

    private void QuickOpenBox_TextChanged(object sender, TextChangedEventArgs e) => FilterQuickOpen();

    private void QuickOpenBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape: HideQuickOpen(); e.Handled = true; break;
            case Key.Down:
                QuickOpenList.SelectedIndex = Math.Min(QuickOpenList.Items.Count - 1, QuickOpenList.SelectedIndex + 1);
                QuickOpenList.ScrollIntoView(QuickOpenList.SelectedItem); e.Handled = true; break;
            case Key.Up:
                QuickOpenList.SelectedIndex = Math.Max(0, QuickOpenList.SelectedIndex - 1);
                QuickOpenList.ScrollIntoView(QuickOpenList.SelectedItem); e.Handled = true; break;
            case Key.Enter: RunQuickItem(); e.Handled = true; break;
        }
    }

    private void QuickOpenList_MouseUp(object sender, MouseButtonEventArgs e) => RunQuickItem();

    private void RunQuickItem()
    {
        if (QuickOpenList.SelectedItem is not QuickItem qi) return;
        HideQuickOpen();
        if (qi.Run != null) Dispatcher.BeginInvoke(qi.Run, DispatcherPriority.Input);
        else if (qi.FullPath != null) OpenFile(qi.FullPath);
    }

    // =========================================================== Editör
    private EditorTab? ActiveTab => (EditorTabs.SelectedItem as TabItem)?.Tag as EditorTab;
    private EditorTab? TabById(string id) => _tabs.FirstOrDefault(t => t.Id == id);

    private void OpenFile(string path, int line = 0, int col = 1, int length = 0)
    {
        var tab = _tabs.FirstOrDefault(t => t.FilePath.Equals(path, StringComparison.OrdinalIgnoreCase));
        if (tab is null)
        {
            try
            {
                if (!File.Exists(path)) return;
                if (new FileInfo(path).Length > 10_000_000) { StatusText.Text = L.T("Dosya çok büyük (>10MB)"); return; }
                tab = new EditorTab(path, _host);
                tab.CloseRequested += t => _ = CloseTabAsync(t);
                _tabs.Add(tab);
                EditorTabs.Items.Add(tab.Tab);
            }
            catch (Exception ex) { StatusText.Text = L.T("Açılamadı: ") + ex.Message; return; }
        }
        EditorTabs.SelectedItem = tab.Tab;
        if (line > 0) _host.Reveal(tab.Id, line, col, length);
        UpdateWelcome();
        Dispatcher.BeginInvoke(() => _host.FocusEditor(), DispatcherPriority.Input);
    }

    private async Task<bool> CloseTabAsync(EditorTab tab, bool force = false)
    {
        if (!force && tab.IsDirty)
        {
            var r = MessageBox.Show(this, L.F("{0} dosyasındaki değişiklikler kaydedilsin mi?", Path.GetFileName(tab.FilePath)), "ForkCode", MessageBoxButton.YesNoCancel);
            if (r == MessageBoxResult.Cancel) return false;
            if (r == MessageBoxResult.Yes) await tab.SaveAsync();
        }
        int idx = EditorTabs.Items.IndexOf(tab.Tab);
        bool wasSelected = EditorTabs.SelectedItem == tab.Tab;
        EditorTabs.Items.Remove(tab.Tab);
        _tabs.Remove(tab);
        tab.Dispose();
        if (wasSelected && EditorTabs.Items.Count > 0) EditorTabs.SelectedIndex = Math.Min(idx, EditorTabs.Items.Count - 1);
        UpdateWelcome();
        return true;
    }

    private void CloseActive()
    {
        if (SettingsOpen) CloseSettings();
        else if (ActiveTab is { } t) _ = CloseTabAsync(t);
    }

    private async Task<bool> ConfirmDiscardAllAsync()
    {
        foreach (var t in _tabs.Where(t => t.IsDirty).ToList())
        {
            var r = MessageBox.Show(this, L.F("{0} dosyasındaki değişiklikler kaydedilsin mi?", Path.GetFileName(t.FilePath)), "ForkCode", MessageBoxButton.YesNoCancel);
            if (r == MessageBoxResult.Cancel) return false;
            if (r == MessageBoxResult.Yes) await t.SaveAsync();
        }
        return true;
    }

    private void UpdateWelcome()
    {
        bool empty = EditorTabs.Items.Count == 0;
        EditorTabs.Visibility = empty ? Visibility.Hidden : Visibility.Visible; // karşılama ekranı saydam, altından sekme şeridi görünmesin
        if (empty && WelcomePanel.Visibility != Visibility.Visible) Anim.FadeIn(WelcomePanel, 8, 220);
        else if (!empty) WelcomePanel.Visibility = Visibility.Collapsed;
        WelcomeSub.Text = _rootNode is null
            ? L.T("Bir klasör aç, dosyalarını düzenle, agent'a iş ver.")
            : L.F("{0} açık. Bir dosya seç ya da agent'a ne yapmak istediğini yaz.", Path.GetFileName(_rootNode.FullPath.TrimEnd('\\')));
        UpdateEditorVisibility();
    }

    private void UpdateEditorVisibility()
    {
        bool showEditor = ActiveTab != null;
        if (showEditor && EditorHostSlot.Visibility != Visibility.Visible) EditorHostSlot.Visibility = Visibility.Visible;
        else if (!showEditor) EditorHostSlot.Visibility = Visibility.Collapsed;
    }

    private void EditorTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource != EditorTabs) return;
        foreach (var t in _tabs) t.OnSelectionChanged();
        var tab = ActiveTab;
        if (tab != null) _host.Show(tab.Id);
        else _host.HideAll();
        UpdateEditorVisibility();
        UpdateContextChip();
        UpdateCursorStatus();
    }

    private void UpdateContextChip()
    {
        // Açık dosya artık otomatik eklenmiyor; sadece editörde seçim varsa o seçim eklenir.
        var tab = ActiveTab;
        if (tab != null && _settings.SendEditorContext && tab.Cursor is { Selection: > 0 } cur)
        {
            ContextChip.Text = L.F("{0} · seçim ({1} karakter)", RelPath(tab.FilePath), cur.Selection);
            var g = FileIcons.For(tab.FilePath);
            ContextChipIcon.Data = g.Icon;
            ContextChipIcon.Foreground = g.Color;
            ContextChipBox.Visibility = Visibility.Visible;
        }
        else ContextChipBox.Visibility = Visibility.Collapsed;
    }

    private string RelPath(string full) => _rootNode is null ? Path.GetFileName(full) : Path.GetRelativePath(_rootNode.FullPath, full).Replace('\\', '/');

    private static readonly Dictionary<string, string> LangNames = new()
    {
        ["plain"] = L.T("Düz metin"), ["csharp"] = "C#", ["cpp"] = "C / C++", ["js"] = "JavaScript / TypeScript", ["java"] = "Java", ["go"] = "Go",
        ["rust"] = "Rust", ["php"] = "PHP", ["python"] = "Python", ["config"] = L.T("Yapılandırma"), ["shell"] = "Shell", ["markup"] = "XML / HTML",
        ["css"] = "CSS", ["json"] = "JSON", ["md"] = "Markdown",
    };

    private void UpdateCursorStatus()
    {
        var c = ActiveTab?.Cursor;
        if (c is null) { StatusCursor.Text = StatusEol.Text = StatusLang.Text = ""; return; }
        StatusCursor.Text = L.F("Sat {0}, Süt {1}", c.Line, c.Col) + (c.Selection > 0 ? "  " + L.F("({0} seçili)", c.Selection) : "");
        StatusEol.Text = c.Eol;
        StatusLang.Text = LangNames.TryGetValue(c.Language, out var n) ? n : c.Language;
    }

    private void Save_Click(object sender, RoutedEventArgs e) => _ = SaveActiveAsync();
    private void SaveAll_Click(object sender, RoutedEventArgs e) => _ = SaveAllAsync();

    private async Task SaveAllAsync(bool quiet = false)
    {
        int n = 0;
        foreach (var t in _tabs.Where(t => t.IsDirty).ToList())
        {
            try { await t.SaveAsync(); n++; }
            catch (Exception ex) { StatusText.Text = L.T("Kaydedilemedi: ") + ex.Message; return; }
        }
        if (!quiet || n > 0) StatusText.Text = quiet ? L.F("Otomatik kaydedildi ({0})", n) : L.T("Tümü kaydedildi");
    }

    private async Task SaveActiveAsync()
    {
        var tab = ActiveTab;
        if (tab is null) return;
        try { await tab.SaveAsync(); StatusText.Text = L.T("Kaydedildi · ") + RelPath(tab.FilePath); }
        catch (Exception ex) { StatusText.Text = L.T("Kaydedilemedi: ") + ex.Message; }
    }

    private void NewFile_Click(object sender, RoutedEventArgs e)
    {
        if (_rootNode is null) { PickFolder(); return; }
        var name = Prompt.Ask(this, L.T("Yeni dosya"), L.T("yeni.txt"), L.T("Klasöre göre yol yaz, alt klasörler otomatik oluşur (ör. src/util/helper.cs)"));
        if (string.IsNullOrWhiteSpace(name)) return;
        try
        {
            var full = _shell!.Resolve(name);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            if (!File.Exists(full)) File.WriteAllText(full, "");
            RefreshTree();
            _quickFiles.Clear();
            OpenFile(full);
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }

    private void GotoLine()
    {
        var tab = ActiveTab;
        if (tab is null) return;
        var cur = tab.Cursor;
        var s = Prompt.Ask(this, L.T("Satıra git"), cur?.Line.ToString() ?? "", L.F("Satır veya satır:sütun (1 - {0})", cur?.Lines ?? 1));
        if (string.IsNullOrWhiteSpace(s)) { _host.FocusEditor(); return; }
        var parts = s.Split(':', ',');
        if (!int.TryParse(parts[0].Trim(), out int line)) return;
        int col = parts.Length > 1 && int.TryParse(parts[1].Trim(), out int c) ? c : 1;
        _host.Reveal(tab.Id, line, col);
        _host.FocusEditor();
    }

    // =========================================================== Ayarlar (tam sayfa)
    private void Settings_Click(object sender, RoutedEventArgs e) => OpenSettings();
    private void About_Click(object sender, RoutedEventArgs e) => OpenSettings(L.T("Hakkında"));
    private void CloseSettings_Click(object sender, RoutedEventArgs e) => CloseSettings();
    private bool SettingsOpen => SettingsOverlay.Visibility == Visibility.Visible;

    private void OpenSettings(string? section = null)
    {
        _settingsPage ??= new SettingsPage(_settings, p => { CloseSettings(); OpenFile(p); }, () => _rootNode?.FullPath);
        if (SettingsHost.Content != _settingsPage) SettingsHost.Content = _settingsPage;
        if (section != null) _settingsPage.ShowSection(section);
        if (SettingsOpen) return;
        FocusWpf();
        // WebView2 her şeyin üstüne çizdiği için ana alan tamamen gizlenir
        MainArea.Visibility = Visibility.Collapsed;
        Anim.FadeIn(SettingsOverlay, 14, 220, 0.97);
    }

    private void CloseSettings()
    {
        if (!SettingsOpen) return;
        SettingsOverlay.Visibility = Visibility.Collapsed;
        Anim.FadeIn(MainArea, 0, 180);
        if (ActiveTab != null) Dispatcher.BeginInvoke(() => _host.FocusEditor(), DispatcherPriority.Input);
    }

    // =========================================================== Boş durumlar
    private void BuildWelcomeActions()
    {
        (string icon, string text, string keys, Action run)[] rows =
        [
            ("I.FolderOpen", L.T("Klasör aç"), "Ctrl O", PickFolder),
            ("I.Search", L.T("Dosyaya git"), "Ctrl P", () => ShowQuickOpen()),
            ("I.Sparkle", L.T("Agent'a yaz"), "Ctrl L", FocusChat),
            ("I.Terminal", "Terminal", "Ctrl J", ToggleTerminal),
            ("I.Settings", L.T("Ayarlar"), "Ctrl ,", () => OpenSettings()),
        ];
        foreach (var (icon, text, keys, run) in rows)
        {
            var dock = new DockPanel();
            var kbd = new Border { Style = (Style)FindResource("Kbd"), Child = new TextBlock { Text = keys, FontSize = 10.5 } };
            ((TextBlock)kbd.Child).SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            DockPanel.SetDock(kbd, Dock.Right);
            dock.Children.Add(kbd);
            var ic = new IconView { Data = (Geometry)FindResource(icon), Size = 15, Margin = new Thickness(0, 0, 10, 0) };
            ic.SetResourceReference(IconView.ForegroundProperty, "Muted");
            dock.Children.Add(ic);
            dock.Children.Add(new TextBlock { Text = text, FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
            var b = new Button
            {
                Content = dock, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(12, 8, 8, 8),
                Margin = new Thickness(0, 0, 0, 2), BorderThickness = new Thickness(0), Background = Brushes.Transparent,
            };
            b.Click += (_, _) => run();
            WelcomeActions.Children.Add(b);
        }
    }

    private void BuildSuggestions()
    {
        (string icon, string title, string sub, string prompt)[] items =
        [
            ("I.Book", L.T("Projeyi açıkla"), L.T("Yapı, giriş noktaları, bağımlılıklar"), L.T("Bu projenin yapısını açıkla: ana klasörler, giriş noktası ve önemli bağımlılıklar.")),
            ("I.Bug", L.T("Hataları bul"), L.T("Şüpheli kodu tara ve düzelt"), L.T("Projedeki olası hataları bul ve düzelt. Her değişikliğin nedenini kısaca yaz.")),
            ("I.Hammer", L.T("Build et"), L.T("Derle, hata varsa çöz"), L.T("Projeyi build et, hata ya da uyarı varsa düzelt.")),
            ("I.Wand", L.T("README yaz"), L.T("Kurulum ve kullanım belgesi"), L.T("Bu proje için kurulum, kullanım ve yapıyı anlatan bir README.md yaz.")),
        ];
        foreach (var (icon, title, sub, prompt) in items)
        {
            var sp = new StackPanel();
            var ic = new IconView { Data = (Geometry)FindResource(icon), Size = 17, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 10) };
            ic.SetResourceReference(IconView.ForegroundProperty, "Accent");
            sp.Children.Add(ic);
            sp.Children.Add(new TextBlock { Text = title, FontSize = 12.5, FontWeight = FontWeights.Medium });
            var st = new TextBlock { Text = sub, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) };
            st.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            sp.Children.Add(st);
            var b = new Button { Content = sp, Margin = new Thickness(4) };
            b.SetResourceReference(StyleProperty, "Btn.Card");
            b.Click += (_, _) => { ChatInput.Text = prompt; Send_Click(b, new RoutedEventArgs()); };
            Suggestions.Children.Add(b);
        }
    }

    // =========================================================== Agent chat
    private void Chat_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_chat.Count == 0) { if (ChatEmpty.Visibility != Visibility.Visible) Anim.FadeIn(ChatEmpty, 10, 240); }
        else ChatEmpty.Visibility = Visibility.Collapsed;
        if (e.Action == NotifyCollectionChangedAction.Add)
        {
            _stickToBottom = true;
            // Yeni öğe yumuşakça belirsin
            if (Anim.Enabled && e.NewItems?[0] is ChatItem item)
                Dispatcher.BeginInvoke(() =>
                {
                    if (ChatList.ItemContainerGenerator.ContainerFromItem(item) is UIElement el) Anim.FadeIn(el, 6, 200);
                }, DispatcherPriority.Loaded);
        }
        UpdateWorkingIndicator();
    }

    private bool _busy;

    /// <summary>En altta zaten dönen bir adım listesi ("Düşünüyor…") varsa ikinci bir "Çalışıyor" göstergesi çıkmasın.</summary>
    private void UpdateWorkingIndicator()
    {
        bool show = _busy && !(_chat.Count > 0 && _chat[^1] is ActivityGroupChatItem { IsActive: true });
        if (show && WorkingIndicator.Visibility != Visibility.Visible) Anim.FadeIn(WorkingIndicator, 4, 160);
        else if (!show) WorkingIndicator.Visibility = Visibility.Collapsed;
    }

    private void ChatScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.ExtentHeightChange == 0 && e.ViewportHeightChange == 0)
            _stickToBottom = ChatScroll.VerticalOffset >= ChatScroll.ScrollableHeight - 8;
        else if (_stickToBottom)
            ChatScroll.ScrollToEnd();
    }

    private void ChatInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_cts is null) SendButton.IsEnabled = ChatInput.Text.Trim().Length > 0 || _attachments.Count > 0;
    }

    private void ChatInput_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if ((e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control) || (e.Key == Key.Insert && Keyboard.Modifiers == ModifierKeys.Shift))
        {
            if (TryPasteAttachment()) e.Handled = true;
            return;
        }
        if (e.Key == Key.Back && ChatInput.Text.Length == 0 && _attachments.Count > 0)
        {
            _attachments.RemoveAt(_attachments.Count - 1); RenderAttachments(); e.Handled = true; return;
        }
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            e.Handled = true;
            if (_cts is null) Send_Click(sender, e);
        }
    }

    private async void Send_Click(object sender, RoutedEventArgs e)
    {
        if (_cts != null) { _cts.Cancel(); return; } // çalışıyorsa = Durdur

        var text = ChatInput.Text.Trim();
        if (text.Length == 0 && _attachments.Count == 0) return;
        if (_rootNode is null) { AddItem(new NoticeChatItem { Text = L.T("Önce bir klasör aç (Ctrl+O).") }); return; }
        if (_agent is null) CreateAgent();
        if (_agent is null) return;

        var atts = _attachments.ToList();
        _attachments.Clear(); RenderAttachments();
        if (text.Length == 0) text = atts.All(a => a.IsImage) ? L.T("Bu görsele bak.") : L.T("Eklediğim dosyalara bak.");
        var images = atts.Where(a => a.IsImage).Select(a => new AgentService.ImageInput(a.Name, a.MediaType, a.ImageData!)).ToList();
        var filePart = AttachmentPrompt(atts.Where(a => a.IsFile));

        // Açık dosya + seçim bağlam olarak eklenir
        var prompt = filePart + text;
        string? ctxFile = null;
        var tab = ActiveTab;
        if (tab != null && _settings.SendEditorContext && tab.Cursor is { Selection: > 0 })
        {
            var (line, sel) = await _host.GetContextAsync(tab.Id);
            if (!string.IsNullOrEmpty(sel) && sel.Length < 20_000)
            {
                ctxFile = L.F("{0} · seçim ({1} satır)", RelPath(tab.FilePath), sel.Split('\n').Length);
                prompt = $"[Editor context] Selected text in {RelPath(tab.FilePath)} (around line {line}):\n```\n{sel}\n```\n\n" + prompt;
            }
        }

        var route = Router.Pick(_settings, text, _agent.ConversationModel);
        if (_chat.Count == 0) ChatTitle.Text = text.Length > 48 ? text[..48] + "…" : text;
        ChatInput.Clear();
        var mode = _settings.AgentMode;
        _chat.Add(new UserChatItem { Text = text, ContextFile = ctxFile, Attachments = atts, Route = (mode != "agent" ? AgentModes.Name(mode) + " · " : "") + route.Label });
        SetBusy(true);
        _cts = new CancellationTokenSource();
        try
        {
            await _agent.RunAsync(prompt, route, mode, this, _cts.Token, images);
        }
        catch (OperationCanceledException)
        {
            AddItem(new NoticeChatItem { Text = L.T("Durduruldu.") });
        }
        catch (Exception ex)
        {
            AddItem(new NoticeChatItem { IsError = true, Text = L.T("Hata: ") + ex.Message });
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            CloseGroup();
            SetBusy(false);
            RefreshTree();
            UpdateModelLabel();
            SaveConversation();
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        UpdateWorkingIndicator();
        if (busy) _workingTimer.Start(); else _workingTimer.Stop();
        SendIcon.Data = (Geometry)FindResource(busy ? "I.Stop" : "I.ArrowUp");
        SendButton.ToolTip = busy ? L.T("Durdur") : L.T("Gönder (Enter)");
        SendButton.IsEnabled = busy || ChatInput.Text.Trim().Length > 0;
        StatusText.Text = busy ? L.T("Agent çalışıyor…") : (_rootNode?.FullPath ?? L.T("Hazır"));
    }

    private void ResetChat()
    {
        SaveConversation();
        _agent?.Reset();
        _usage.Reset();
        _group = null; _pendingText = null;
        _chat.Clear();
        _conv = new Conversation();
        ChatTitle.Text = L.T("Yeni sohbet");
        UpdateModelLabel();
    }

    private void NewChat_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        ResetChat();
        FocusChat();
    }

    private void FocusChat()
    {
        if (Anim.Settled(AgentCol) < 1) { Anim.Length(AgentCol, _agentWidth); Anim.Length(AgentGap, 1); }
        FocusWpf();
        Dispatcher.BeginInvoke(() => { ChatInput.Focus(); Keyboard.Focus(ChatInput); }, DispatcherPriority.Input);
    }

    // =========================================================== Model / router seçici
    private void UpdateModelLabel()
    {
        // Router kademeleri kaldırıldı: her zaman seçili model + desteklediği düşünme seviyesi
        var modelRef = _settings.SelectedModel;
        var label = ModelCatalog.Display(modelRef);
        ModelLabel.Text = label;
        RouteIcon.Visibility = Visibility.Collapsed;
        RouteLogo.Visibility = Visibility.Visible;
        RouteLogo.Vendor = ModelCatalog.VendorOfRef(modelRef);

        var effort = ModelCatalog.ClampEffort(modelRef, _settings.Effort);
        EffortButton.Visibility = effort.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        EffortLabel.Text = effort.Length > 0 ? ModelCatalog.EffortName(effort) : "";
        StatusModel.Text = effort.Length > 0 ? label + " · " + ModelCatalog.EffortName(effort) : label;
        Dispatcher.BeginInvoke(FitComposerBar, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void ComposerBar_SizeChanged(object sender, SizeChangedEventArgs e) => FitComposerBar();

    /// <summary>Model butonu, effort + gönder butonuna yer bırakacak kadar genişleyebilir; fazlası "…" ile kısalır.</summary>
    private void FitComposerBar()
    {
        if (ComposerBar.ActualWidth <= 0) return;
        double effortW = 0;
        if (EffortButton.Visibility == Visibility.Visible)
        {
            EffortButton.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            effortW = EffortButton.DesiredSize.Width;
        }
        SendButton.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        RouteButton.MaxWidth = Math.Max(60, ComposerBar.ActualWidth - effortW - SendButton.DesiredSize.Width - 10 - 34);
    }

    // =========================================================== Ekler (resim / dosya)
    private readonly List<Attachment> _attachments = [];
    private static readonly HashSet<string> ImageExts = [".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".tif", ".tiff", ".ico"];

    private void AttachButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = L.T("Resim ya da dosya ekle") };
        if (_rootNode != null) dlg.InitialDirectory = _rootNode.FullPath;
        if (dlg.ShowDialog(this) == true) foreach (var f in dlg.FileNames) AddAttachmentFile(f);
        ChatInput.Focus();
    }

    private void Composer_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent(DataFormats.Bitmap))
        { e.Effects = DragDropEffects.Copy; e.Handled = true; }
    }

    private void Composer_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files) { foreach (var f in files) AddAttachmentFile(f); e.Handled = true; }
        else if (e.Data.GetData(DataFormats.Bitmap) is BitmapSource bmp) { AddAttachmentImage(bmp, L.T("görsel.png")); e.Handled = true; }
        ChatInput.Focus();
    }

    /// <summary>Ctrl+V: panoda resim ya da dosya varsa ek olarak al (metin normal yapışır).</summary>
    private bool TryPasteAttachment()
    {
        try
        {
            if (Clipboard.ContainsFileDropList())
            {
                foreach (var f in Clipboard.GetFileDropList()) if (f != null) AddAttachmentFile(f);
                return true;
            }
            if (Clipboard.ContainsImage() && Clipboard.GetImage() is { } img)
            {
                AddAttachmentImage(img, L.F("yapıştırılan-{0}.png", _attachments.Count(a => a.IsImage) + 1));
                return true;
            }
        }
        catch { }
        return false;
    }

    private void AddAttachmentFile(string path)
    {
        if (Directory.Exists(path)) { AddAttachment(new Attachment { Name = Path.GetFileName(path.TrimEnd('\\')) + "/", Path = path }); return; }
        if (!File.Exists(path) || _attachments.Any(a => a.Path == path)) return;
        if (ImageExts.Contains(Path.GetExtension(path).ToLowerInvariant()))
        {
            try
            {
                // Çok kareli formatlarda (ico, tiff) en büyük kare alınır
                var dec = BitmapDecoder.Create(new Uri(path), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                var bmp = dec.Frames.OrderByDescending(f => f.PixelWidth * f.PixelHeight).First();
                AddAttachmentImage(bmp, Path.GetFileName(path), path);
                return;
            }
            catch { /* çözülemeyen resim: dosya olarak eklenir */ }
        }
        AddAttachment(new Attachment { Name = Path.GetFileName(path), Path = path });
    }

    /// <summary>Resmi modele uygun boyuta indirir (uzun kenar ≤ 1568) ve PNG, çok büyükse JPEG olarak kodlar.</summary>
    private void AddAttachmentImage(BitmapSource src, string name, string? path = null)
    {
        double scale = Math.Min(1, 1568.0 / Math.Max(src.PixelWidth, src.PixelHeight));
        BitmapSource img = scale < 1 ? new TransformedBitmap(src, new ScaleTransform(scale, scale)) : src;
        if (img.Format != PixelFormats.Bgra32 && img.Format != PixelFormats.Bgr32) img = new FormatConvertedBitmap(img, PixelFormats.Bgra32, null, 0);
        byte[] Encode(BitmapEncoder enc) { enc.Frames.Add(BitmapFrame.Create(img)); using var ms = new MemoryStream(); enc.Save(ms); return ms.ToArray(); }
        var data = Encode(new PngBitmapEncoder());
        var media = "image/png";
        if (data.Length > 3_500_000) { data = Encode(new JpegBitmapEncoder { QualityLevel = 88 }); media = "image/jpeg"; }
        img.Freeze();
        AddAttachment(new Attachment { Name = name, Path = path, ImageData = data, MediaType = media, Thumb = img });
    }

    private void AddAttachment(Attachment a)
    {
        if (_attachments.Count >= 20) return;
        _attachments.Add(a);
        RenderAttachments();
    }

    private void RenderAttachments()
    {
        AttachStrip.Children.Clear();
        foreach (var a in _attachments)
        {
            var att = a;
            var grid = new Grid { Margin = new Thickness(0, 0, 6, 6), ToolTip = a.Path ?? a.Name, VerticalAlignment = VerticalAlignment.Top };
            FrameworkElement body;
            if (a.IsImage)
            {
                var ib = new Border { CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), Padding = new Thickness(2),
                                      Child = new Image { Source = a.Thumb, Height = 52, MaxWidth = 140, Stretch = Stretch.Uniform } };
                ib.SetResourceReference(Border.BorderBrushProperty, "Border");
                ib.SetResourceReference(Border.BackgroundProperty, "Raised");
                RenderOptions.SetBitmapScalingMode(ib.Child, BitmapScalingMode.HighQuality);
                body = ib;
            }
            else
            {
                var sp = new StackPanel { Orientation = Orientation.Horizontal };
                var ic = new IconView { Data = (Geometry)FindResource(a.Name.EndsWith('/') ? "I.Folder" : "I.File"), Size = 13, VerticalAlignment = VerticalAlignment.Center };
                ic.SetResourceReference(IconView.ForegroundProperty, "Muted");
                sp.Children.Add(ic);
                var t = new TextBlock { Text = a.Name, FontSize = 11.5, Margin = new Thickness(6, 0, 18, 0), MaxWidth = 200, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
                t.SetResourceReference(TextBlock.ForegroundProperty, "Text");
                sp.Children.Add(t);
                var b = new Border { CornerRadius = new CornerRadius(6), Padding = new Thickness(7, 5, 4, 5), Child = sp, BorderThickness = new Thickness(1) };
                b.SetResourceReference(Border.BackgroundProperty, "Raised");
                b.SetResourceReference(Border.BorderBrushProperty, "Border");
                body = b;
            }
            grid.Children.Add(body);
            var x = new Button { Width = 18, Height = 18, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
                                 Margin = new Thickness(0, 2, 2, 0), ToolTip = L.T("Kaldır"), Content = new IconView { Data = (Geometry)FindResource("I.X"), Size = 11 } };
            x.SetResourceReference(StyleProperty, "Btn.Icon");
            if (a.IsImage) x.SetResourceReference(BackgroundProperty, "Raised");
            x.Click += (_, _) => { _attachments.Remove(att); RenderAttachments(); };
            grid.Children.Add(x);
            AttachStrip.Children.Add(grid);
        }
        AttachStrip.Visibility = _attachments.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_cts is null) SendButton.IsEnabled = ChatInput.Text.Trim().Length > 0 || _attachments.Count > 0;
    }

    /// <summary>Dosya ekleri prompt'a eklenir: metin dosyasının içeriği, klasör/ikili dosya için sadece yolu.</summary>
    private string AttachmentPrompt(IEnumerable<Attachment> files)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var a in files)
        {
            var shown = a.Path is null ? a.Name : (_rootNode != null && a.Path.StartsWith(_rootNode.FullPath, StringComparison.OrdinalIgnoreCase) ? RelPath(a.Path) : a.Path);
            if (a.Path is null || Directory.Exists(a.Path)) { sb.Append($"[Attached folder: {shown}]\n\n"); continue; }
            string? text = null;
            try
            {
                var fi = new FileInfo(a.Path);
                if (fi.Length <= 200_000)
                {
                    var bytes = File.ReadAllBytes(a.Path);
                    if (!bytes.Take(8000).Contains((byte)0)) text = System.Text.Encoding.UTF8.GetString(bytes);
                }
            }
            catch { }
            if (text != null) sb.Append($"<attached_file path=\"{shown}\">\n{text.TrimEnd()}\n</attached_file>\n\n");
            else sb.Append($"[Attached file (binary or too large to inline, use tools if needed): {shown}]\n\n");
        }
        return sb.ToString();
    }

    private void RouteButton_Click(object sender, RoutedEventArgs e)
    {
        FocusWpf();
        ModelPicker.Open(RouteButton, _settings, System.Windows.Controls.Primitives.PlacementMode.Top, router: true, _settings.SelectedModel,
            r => { _settings.SelectedModel = r; _settings.RouterMode = "model"; },
            () => OpenSettings(L.T("Sağlayıcılar")));
    }

    /// <summary>Düşünme seviyesi menüsü: sadece seçili modelin desteklediği seviyeler (Models API / sağlayıcı listesinden).</summary>
    private void EffortButton_Click(object sender, RoutedEventArgs e)
    {
        FocusWpf();
        System.Windows.Controls.Primitives.Popup? popup = null;
        var levels = ModelCatalog.EffortsFor(_settings.SelectedModel);
        var cur = ModelCatalog.ClampEffort(_settings.SelectedModel, _settings.Effort);
        var sp = new StackPanel();
        sp.Children.Add(FloatMenu.Header(L.T("DÜŞÜNME SEVİYESİ")));
        string[] desc = [L.T("Hızlı ve ucuz"), L.T("Dengeli"), L.T("Dikkatli, önerilen"), L.T("Zor işler için"), L.T("En derin düşünme")];
        foreach (var lv in levels)
        {
            int i = Array.IndexOf(ModelCatalog.AllEfforts, lv);
            var bars = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Width = 22 };
            for (int k = 0; k < 5; k++)
            {
                var bar = new Border { Width = 3, Height = 4 + k * 2.2, Margin = new Thickness(0, 0, 1.4, 0), CornerRadius = new CornerRadius(1), VerticalAlignment = VerticalAlignment.Bottom };
                bar.SetResourceReference(Border.BackgroundProperty, k <= i ? (lv == cur ? "Accent" : "Muted") : "Border");
                bars.Children.Add(bar);
            }
            var key = lv;
            sp.Children.Add(FloatMenu.Row(bars, ModelCatalog.EffortName(lv), i >= 0 ? desc[i] : null, null, lv == cur,
                () => { _settings.Effort = key; popup!.IsOpen = false; }));
        }
        popup = FloatMenu.Show(EffortButton, sp, System.Windows.Controls.Primitives.PlacementMode.Top, 230);
    }
    // =========================================================== Agent modu (Agent / Plan / Yazı)
    private void UpdateMode()
    {
        var m = _settings.AgentMode;
        ModeText.Text = AgentModes.Name(m);
        ModeIcon.Data = (Geometry)FindResource(AgentModes.Icon(m));
        ChatInput.Tag = m switch
        {
            "plan" => L.T("Ne planlayalım? Agent okur ve adım adım plan çıkarır…"),
            "write" => L.T("Bir şey sor, kod iste, fikir al…"),
            _ => L.T("Bir şey sor ya da bir görev ver…"),
        };
    }

    private void ModeButton_Click(object sender, RoutedEventArgs e)
    {
        FocusWpf();
        System.Windows.Controls.Primitives.Popup? popup = null;
        var sp = new StackPanel();
        sp.Children.Add(FloatMenu.Header(L.T("MOD")));
        foreach (var (id, name, icon, desc) in AgentModes.All)
        {
            var ic = new IconView { Data = (Geometry)FindResource(icon), Size = 16 };
            ic.SetResourceReference(IconView.ForegroundProperty, id == _settings.AgentMode ? "Accent" : "Muted");
            var key = id;
            sp.Children.Add(FloatMenu.Row(ic, name, desc, null, id == _settings.AgentMode, () => { _settings.AgentMode = key; popup!.IsOpen = false; }));
        }
        popup = FloatMenu.Show(ModeButton, sp, System.Windows.Controls.Primitives.PlacementMode.Bottom, 260, -150);
    }

    // =========================================================== Onay seviyesi
    private void UpdateApproval()
    {
        var a = Approvals.All.First(x => x.Id == _settings.Approval);
        ApprovalText.Text = a.Name;
        ApprovalIcon.Data = (Geometry)FindResource(a.Icon);
        ApprovalIcon.SetResourceReference(IconView.ForegroundProperty, a.Id == Approvals.Full ? "Warn" : "Muted");
    }

    private void ApprovalButton_Click(object sender, RoutedEventArgs e)
    {
        FocusWpf();
        System.Windows.Controls.Primitives.Popup? popup = null;
        var sp = new StackPanel();
        sp.Children.Add(FloatMenu.Header(L.T("ONAY")));
        foreach (var (id, name, icon, desc) in Approvals.All)
        {
            var ic = new IconView { Data = (Geometry)FindResource(icon), Size = 16 };
            ic.SetResourceReference(IconView.ForegroundProperty, id == Approvals.Full ? "Warn" : id == _settings.Approval ? "Accent" : "Muted");
            var key = id;
            sp.Children.Add(FloatMenu.Row(ic, name, desc, null, id == _settings.Approval, () => { _settings.Approval = key; popup!.IsOpen = false; }));
        }
        popup = FloatMenu.Show(ApprovalButton, sp, System.Windows.Controls.Primitives.PlacementMode.Bottom, 330, -200);
    }

    // =========================================================== Sohbet geçmişi
    private void SaveConversation()
    {
        if (_chat.Count == 0) return;
        _conv.Title = ChatTitle.Text;
        _conv.Folder = _rootNode?.FullPath ?? _conv.Folder;
        _conv.Model = _agent?.ConversationModel ?? _conv.Model;
        _conv.Mode = _settings.AgentMode;
        _conv.Updated = DateTime.Now;
        _conv.Items = _chat.SelectMany(i => i is ActivityGroupChatItem g ? g.Steps.ToList() : [i]).Select(ChatHistory.Store).Where(s => s != null).ToList()!;
        if (_agent != null && _agent.Transcript.Count > 0)
            _conv.Transcript = _agent.Transcript.Select(t => new[] { t.Role, t.Text }).ToList();
        var c = _conv;
        Task.Run(() => ChatHistory.Save(c));
    }

    private async void History_Click(object sender, RoutedEventArgs e)
    {
        FocusWpf();
        var all = await Task.Run(() => ChatHistory.List());
        System.Windows.Controls.Primitives.Popup? popup = null;
        var root = new StackPanel();
        var search = new TextBox { Tag = L.T("Sohbetlerde ara"), FontSize = 12.5, Margin = new Thickness(4, 2, 4, 6), Padding = new Thickness(8, 6, 8, 6) };
        root.Children.Add(search);
        var list = new StackPanel();
        root.Children.Add(new ScrollViewer { Content = list, MaxHeight = 420, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });

        string Group(DateTime d) => (DateTime.Today - d.Date).TotalDays switch { < 1 => L.T("BUGÜN"), < 2 => L.T("DÜN"), < 7 => L.T("BU HAFTA"), < 31 => L.T("BU AY"), _ => L.T("DAHA ESKİ") };

        void Build()
        {
            list.Children.Clear();
            var q = search.Text.Trim();
            var items = all.Where(c => q.Length == 0 || c.Title.Contains(q, StringComparison.CurrentCultureIgnoreCase)
                                       || c.Items.Any(i => i.Kind == "user" && i.Text.Contains(q, StringComparison.CurrentCultureIgnoreCase))).ToList();
            string? last = null;
            foreach (var c in items)
            {
                var g = Group(c.Updated);
                if (g != last) { list.Children.Add(FloatMenu.Header(g, new Thickness(8, last == null ? 2 : 10, 8, 4))); last = g; }
                var ic = new IconView { Data = (Geometry)FindResource(AgentModes.Icon(c.Mode)), Size = 14 };
                ic.SetResourceReference(IconView.ForegroundProperty, "Muted");
                var folder = string.IsNullOrEmpty(c.Folder) ? "" : Path.GetFileName(c.Folder.TrimEnd('\\'));
                var sub = folder + (folder.Length > 0 ? " · " : "") + L.F("{0} mesaj", c.Items.Count(i => i.Kind == "user"));
                var conv = c;
                var row = FloatMenu.Row(ic, c.Title, sub, c.Updated.ToString("HH:mm"), c.Id == _conv.Id, () => { popup!.IsOpen = false; LoadConversation(conv); });

                // Silme butonu (hover'da görünür)
                var del = new Button { Width = 22, Height = 22, ToolTip = L.T("Sil"), Opacity = 0, Content = new IconView { Data = (Geometry)FindResource("I.Trash"), Size = 12 } };
                del.SetResourceReference(StyleProperty, "Btn.Icon");
                del.Click += (_, ev) => { ev.Handled = true; ChatHistory.Delete(conv.Id); all.Remove(conv); Build(); };
                var grid = new Grid();
                grid.Children.Add(row);
                del.HorizontalAlignment = HorizontalAlignment.Right; del.Margin = new Thickness(0, 0, 44, 0);
                grid.Children.Add(del);
                grid.MouseEnter += (_, _) => del.Opacity = 1;
                grid.MouseLeave += (_, _) => del.Opacity = 0;
                list.Children.Add(grid);
            }
            if (items.Count == 0)
            {
                var t = new TextBlock { Text = all.Count == 0 ? L.T("Henüz kayıtlı sohbet yok.") : L.T("Eşleşen sohbet yok."), FontSize = 12, Margin = new Thickness(10, 8, 10, 8) };
                t.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                list.Children.Add(t);
            }
        }
        search.TextChanged += (_, _) => Build();
        search.PreviewKeyDown += (_, ev) => { if (ev.Key == Key.Escape) { popup!.IsOpen = false; ev.Handled = true; } };
        Build();
        popup = FloatMenu.Show(HistoryButton, root, System.Windows.Controls.Primitives.PlacementMode.Bottom, 380, -340);
        _ = Dispatcher.BeginInvoke(() => Keyboard.Focus(search), DispatcherPriority.Input);
    }

    private void LoadConversation(Conversation c)
    {
        if (c.Id == _conv.Id) return;
        _cts?.Cancel();
        SaveConversation();
        _chat.Clear();
        _conv = c;
        _usage.Reset();
        ChatTitle.Text = c.Title;
        _group = null; _pendingText = null;
        foreach (var s in c.Items) RouteItem(ChatHistory.Restore(s));
        CloseGroup();
        if (_agent is null) CreateAgent();
        _agent?.LoadTranscript(c.Transcript.Where(t => t.Length == 2).Select(t => (t[0], t[1])), c.Model);
        if (AgentModes.All.Any(m => m.Id == c.Mode)) _settings.AgentMode = c.Mode;
        UpdateModelLabel();
        Dispatcher.BeginInvoke(() => ChatScroll.ScrollToEnd(), DispatcherPriority.Loaded);
    }

    private void ToolHeader_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ToolChatItem t && (t.HasOutput || t.HasDiff || t.HasImage)) t.IsExpanded = !t.IsExpanded;
    }

    private void Allow_Click(object sender, RoutedEventArgs e) => ((sender as FrameworkElement)?.DataContext as ToolChatItem)?.Resolve(true);
    private void Deny_Click(object sender, RoutedEventArgs e) => ((sender as FrameworkElement)?.DataContext as ToolChatItem)?.Resolve(false);

    private void Undo_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not ToolChatItem { FullPath: { } path } t) return;
        try
        {
            if (!t.HadOriginal) { if (File.Exists(path)) File.Delete(path); }
            else TextFile.Write(path, t.OriginalContent ?? "", t.OriginalEncoding);
            t.State = ToolState.Reverted;
            t.IsExpanded = false;
            _agent?.AddNote($"The user reverted your change to {RelPath(path)} ({t.Verb}); it is back to its previous state. Re-read it before editing again.");
            OnFileChanged(path);
            if (t.HadOriginal) OpenFile(path);
            StatusText.Text = L.T("Geri alındı · ") + RelPath(path);
        }
        catch (Exception ex) { StatusText.Text = L.T("Geri alınamadı: ") + ex.Message; }
    }

    private void OpenToolFile_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ToolChatItem { FullPath: { } p }) OpenFile(p);
    }

    private void CopyAssistant_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is AssistantChatItem a)
            try { Clipboard.SetText(a.Text); } catch { }
    }

    private void AutoScrollTextBox(object sender, TextChangedEventArgs e) => (sender as TextBox)?.ScrollToEnd();

    // =========================================================== Paneller (yumuşak aç/kapa)
    private void ToggleTerminal_Click(object sender, RoutedEventArgs e) => ToggleTerminal();
    private void ToggleSidebar_Click(object sender, RoutedEventArgs e) => ToggleSidebar();
    private void ToggleAgent_Click(object sender, RoutedEventArgs e) => ToggleAgent();

    private void ToggleTerminal()
    {
        if (Anim.Settled(TerminalRow) > 1) { _terminalHeight = Anim.Settled(TerminalRow); Anim.Length(TerminalRow, 0); }
        else
        {
            Anim.Length(TerminalRow, _terminalHeight);
            FocusWpf();
            Dispatcher.BeginInvoke(() => TerminalInput.Focus(), DispatcherPriority.Input);
        }
    }

    private void ToggleSidebar()
    {
        if (Anim.Settled(SidebarCol) > 1) { _sidebarWidth = Anim.Settled(SidebarCol); Anim.Length(SidebarCol, 0); }
        else Anim.Length(SidebarCol, _sidebarWidth);
    }

    private void ToggleAgent()
    {
        if (Anim.Settled(AgentCol) > 1) { _agentWidth = Anim.Settled(AgentCol); Anim.Length(AgentCol, 0); Anim.Length(AgentGap, 0); }
        else FocusChat();
    }

    private void ClearTerminal_Click(object sender, RoutedEventArgs e) => TerminalOutput.Clear();

    private async void TerminalInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control && _termCts != null && TerminalInput.SelectionLength == 0)
        {
            _termCts.Cancel(); e.Handled = true; return;
        }
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        var cmd = TerminalInput.Text.Trim();
        if (cmd.Length == 0 || _termCts != null) return;
        if (cmd is "cls" or "clear") { TerminalOutput.Clear(); TerminalInput.Clear(); return; }

        var shell = _shell ?? new ToolExecutor(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        TerminalInput.Clear();
        AppendTerminal($"> {cmd}");
        if (ToolExecutor.CdTarget(cmd, _termDir ?? shell.Root) is { } folder)
        {
            if (Directory.Exists(folder)) AppendTerminal(_termDir = folder);
            else AppendTerminal(L.F("Klasör bulunamadı: {0}", folder));
            return;
        }
        _termCts = new CancellationTokenSource();
        try
        {
            var result = await shell.RunCommandAsync(cmd, 600, AppendTerminal, _termCts.Token, _settings.Shell, _termDir);
            var exit = result.Split('\n').LastOrDefault(l => l.StartsWith("[exit code")) ?? "";
            if (exit.Length > 0 && !exit.Contains("[exit code 0]")) AppendTerminal(exit);
        }
        catch (OperationCanceledException) { AppendTerminal("^C"); }
        catch (Exception ex) { AppendTerminal(L.T("Hata: ") + ex.Message); }
        finally { _termCts.Dispose(); _termCts = null; RefreshTree(); }
    }

    // =========================================================== Kısayollar
    /// <summary>Win32 odağını WebView2'den alıp WPF penceresine verir (popup ve WPF kutuları klavye alsın diye).</summary>
    /// <summary>
    /// Editör (WebView2) odaktayken WPF'e tıklanınca Win32 odağı WebView2'de kalıyordu; bu yüzden
    /// sohbetteki yazılar seçilemiyor, seçim görünmüyordu. WPF tarafına her tıklamada odağı geri al.
    /// </summary>
    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        FocusWpf();
        base.OnPreviewMouseLeftButtonDown(e);
    }

    private void FocusWpf()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        var cur = GetFocus();
        // Odak bir alt pencerede (WebView2) ise ana pencereye al
        if (_host.IsKeyboardFocusWithin || (cur != hwnd && cur != IntPtr.Zero && IsChild(hwnd, cur))) SetFocus(hwnd);
    }

    /// <summary>WPF tuşunu editörün (JS) kullandığı biçime çevir: "Ctrl+Shift+F", "Ctrl+,".</summary>
    private static string? GestureOf(KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin or Key.None) return null;
        string? name = key switch
        {
            >= Key.A and <= Key.Z => key.ToString(),
            >= Key.D0 and <= Key.D9 => ((int)(key - Key.D0)).ToString(),
            >= Key.NumPad0 and <= Key.NumPad9 => ((int)(key - Key.NumPad0)).ToString(),
            >= Key.F1 and <= Key.F24 => key.ToString(),
            Key.Tab => "Tab", Key.Escape => "Escape", Key.Enter => "Enter", Key.Space => "Space",
            Key.Add => "+", Key.Subtract => "-", Key.Divide => "/", Key.Oem3 => "`",
            _ => null,
        };
        if (name is null)
        {
            uint ch = MapVirtualKey((uint)KeyInterop.VirtualKeyFromKey(key), 2) & 0x7FFF;
            if (ch == 0) return null;
            name = char.ToLowerInvariant((char)ch).ToString();
        }
        var m = Keyboard.Modifiers;
        bool altGr = (m & ModifierKeys.Control) != 0 && (m & ModifierKeys.Alt) != 0 && Keyboard.IsKeyDown(Key.RightAlt);
        if (altGr) return null;
        return ((m & ModifierKeys.Control) != 0 ? "Ctrl+" : "") + ((m & ModifierKeys.Shift) != 0 ? "Shift+" : "") +
               ((m & ModifierKeys.Alt) != 0 ? "Alt+" : "") + name;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Editör odaktaysa tuşları JS yakalar ve "key" mesajıyla geri yollar (çift işlem olmasın).
        if (_host.IsKeyboardFocusWithin) return;
        if (e.Key == Key.Escape && SettingsOpen && Keyboard.FocusedElement is not ComboBox) { CloseSettings(); e.Handled = true; return; }
        var g = GestureOf(e);
        if (g is null) return;
        if (!g.StartsWith("Ctrl+") && !g.StartsWith("F")) return;
        if (HandleGesture(g)) e.Handled = true;
    }

    /// <summary>Tek kısayol tablosu: WPF tuşları ve editörden gelen tuşlar buradan geçer.</summary>
    private bool HandleGesture(string g)
    {
        switch (g)
        {
            case "Ctrl+P": ShowQuickOpen(); return true;
            case "Ctrl+Shift+P": ShowQuickOpen(">"); return true;
            case "Ctrl+G": GotoLine(); return true;
            case "Ctrl+Shift+F":
                if (SearchTab.IsChecked == true) ActivityChanged(this, new RoutedEventArgs()); else SearchTab.IsChecked = true;
                if (Anim.Settled(SidebarCol) < 1) Anim.Length(SidebarCol, _sidebarWidth);
                return true;
            case "Ctrl+Shift+E": ExplorerTab.IsChecked = true; return true;
            case "Ctrl+S": _ = SaveActiveAsync(); return true;
            case "Ctrl+Shift+S": _ = SaveAllAsync(); return true;
            case "Ctrl+O": PickFolder(); return true;
            case "Ctrl+N": NewFile_Click(this, new RoutedEventArgs()); return true;
            case "Ctrl+W" or "Ctrl+F4": CloseActive(); return true;
            case "Ctrl+Tab" or "Ctrl+Shift+Tab":
                if (EditorTabs.Items.Count > 1)
                {
                    int n = EditorTabs.Items.Count, d = g.Contains("Shift") ? -1 : 1;
                    EditorTabs.SelectedIndex = ((EditorTabs.SelectedIndex + d) % n + n) % n;
                }
                return true;
            case "Ctrl+L": FocusChat(); return true;
            case "Ctrl+I": ToggleAgent(); return true;
            case "Ctrl+B": ToggleSidebar(); return true;
            case "Ctrl+J" or "Ctrl+`": ToggleTerminal(); return true;
            case "Ctrl+,": OpenSettings(); return true;
            case "Ctrl+F" or "Ctrl+H":
                if (ActiveTab is null) return false;
                _host.OpenFind(g == "Ctrl+H");
                _host.FocusEditor();
                return true;
            case "Ctrl+=" or "Ctrl++" or "Ctrl+Shift+=":
                _settings.EditorFontSize += 1; return true;
            case "Ctrl+-":
                _settings.EditorFontSize -= 1; return true;
        }
        return false;
    }

    // =========================================================== Pencere
    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (_closingConfirmed || !_settings.ConfirmUnsavedOnClose || !_tabs.Any(t => t.IsDirty))
        {
            _cts?.Cancel(); _termCts?.Cancel();
            _settings.Save();
            return;
        }
        e.Cancel = true;
        Dispatcher.BeginInvoke(async () =>
        {
            if (!await ConfirmDiscardAllAsync()) return;
            _closingConfirmed = true;
            Close();
        });
    }

    private void Min_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Max_Click(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}

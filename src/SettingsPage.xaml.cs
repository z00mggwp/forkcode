using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using ForkCode.Controls;
using ForkCode.Services;
using ForkCode.Themes;

namespace ForkCode;

public sealed record KeyInfo(string Name, string[] Keys);
public sealed record AboutRow(string Name, string Value);

/// <summary>Editör alanında sekme olarak açılan büyük ayarlar sayfası. Her değişiklik anında uygulanır.</summary>
public partial class SettingsPage : UserControl
{
    private readonly AppSettings _s;
    private readonly Action<string> _openFile;
    private readonly Func<string?> _root;
    private readonly List<StackPanel> _pages;
    private StackPanel _current;
    private bool _syncing;
    private static List<string>? _monoFonts;

    public static readonly KeyInfo[] Shortcuts =
    [
        new(L.T("Dosyaya git"), ["Ctrl", "P"]),
        new(L.T("Projede ara"), ["Ctrl", "Shift", "F"]),
        new(L.T("Dosyada bul / değiştir"), ["Ctrl", "F"]), new(L.T("Değiştir"), ["Ctrl", "H"]),
        new(L.T("Satıra git"), ["Ctrl", "G"]),
        new(L.T("Kaydet"), ["Ctrl", "S"]), new(L.T("Tümünü kaydet"), ["Ctrl", "Shift", "S"]),
        new(L.T("Sekmeyi kapat"), ["Ctrl", "W"]), new(L.T("Sonraki / önceki sekme"), ["Ctrl", "Tab"]),
        new(L.T("Yorum satırı yap / kaldır"), ["Ctrl", "/"]),
        new(L.T("Satırı taşı"), ["Alt", L.T("Yukarı/Aşağı")]), new(L.T("Satırı kopyala"), ["Shift", "Alt", L.T("Yukarı/Aşağı")]),
        new(L.T("Satırı sil"), ["Ctrl", "Shift", "K"]), new(L.T("Alta yeni satır"), ["Ctrl", "Enter"]),
        new(L.T("Yazıyı büyüt / küçült"), ["Ctrl", "+ / -"]),
        new(L.T("Agent'a yaz"), ["Ctrl", "L"]), new(L.T("Agent panelini aç/kapat"), ["Ctrl", "I"]),
        new(L.T("Kenar çubuğu"), ["Ctrl", "B"]), new("Terminal", ["Ctrl", "J"]),
        new(L.T("Klasör aç"), ["Ctrl", "O"]), new(L.T("Yeni dosya"), ["Ctrl", "N"]),
        new(L.T("Ayarlar"), ["Ctrl", ","]),
    ];

    public SettingsPage(AppSettings settings, Action<string> openFile, Func<string?> root)
    {
        InitializeComponent();
        _s = settings;
        _openFile = openFile;
        _root = root;
        LanguageCombo.ItemsSource = new[] { new ComboBoxItem { Content = L.T("Otomatik"), Tag = "auto" } }
            .Concat(L.Available.Select(l => new ComboBoxItem { Content = System.Globalization.CultureInfo.GetCultureInfo(l).NativeName, Tag = l })).ToList();
        DataContext = settings;
        _pages = [PageGeneral, PageAppearance, PageEditor, PageAgent, PageProviders, PageRouter, PageInstructions, PageTerminal, PageKeys, PageAbout];
        _current = PageGeneral;

        BuildThemeCards();
        BuildTierCards();
        FillModelPicks();
        BuildProviders();
        KeyList.ItemsSource = Shortcuts;
        PathText.Text = L.T("Ayarlar otomatik kaydedilir:") + "\n" + AppSettings.FilePath;
        FillAbout();
        UpdateModelSource();
        _ = LoadFontsAsync();

        ModelCatalog.Changed += OnCatalogChanged;
        ThemeManager.ThemeChanged += SyncThemeCards;
        Unloaded += (_, _) => { ModelCatalog.Changed -= OnCatalogChanged; ThemeManager.ThemeChanged -= SyncThemeCards; };
        _s.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppSettings.RouterMode)) SyncTierCards();
            if (e.PropertyName is nameof(AppSettings.FastModel) or nameof(AppSettings.BalancedModel) or nameof(AppSettings.PowerModel) or nameof(AppSettings.MaxModel))
                FillModelPicks();
        };
    }

    public void ShowSection(string name)
    {
        foreach (var rb in Nav.Children.OfType<RadioButton>())
            if ((string)rb.Content == name) rb.IsChecked = true;
    }

    // ------------------------------------------------------------------ gezinme
    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (_pages is null || sender is not RadioButton rb) return;
        var page = _pages.FirstOrDefault(p => (string)p.Tag == (string)rb.Content);
        if (page is null) return;
        if (SearchBox.Text.Length > 0) SearchBox.Text = "";
        foreach (var p in _pages) if (p != page) p.Visibility = Visibility.Collapsed;
        _current = page;
        Scroller.ScrollToTop();
        Anim.FadeIn(page, 8, 200);
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var q = SearchBox.Text.Trim();
        foreach (var page in _pages)
        {
            int hits = 0;
            foreach (var row in page.Children.OfType<SettingRow>())
            {
                bool match = q.Length == 0
                    || row.Title.Contains(q, StringComparison.CurrentCultureIgnoreCase)
                    || (row.Description?.Contains(q, StringComparison.CurrentCultureIgnoreCase) ?? false);
                row.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
                if (match) hits++;
            }
            var h1 = (Style)FindResource("H1");
            // Aramada sadece eşleşen satırlar ve sayfa başlıkları görünür
            foreach (var child in page.Children.OfType<FrameworkElement>().Where(c => c is not SettingRow))
                child.Visibility = q.Length == 0 || (hits > 0 && child is TextBlock tb && tb.Style == h1) ? Visibility.Visible : Visibility.Collapsed;
            page.Visibility = q.Length == 0 ? (page == _current ? Visibility.Visible : Visibility.Collapsed) : (hits > 0 ? Visibility.Visible : Visibility.Collapsed);
            page.Opacity = 1;
        }
        if (q.Length > 0)
        {
            // Arama modunda sayfalar alt alta listelenir
            for (int i = 0; i < _pages.Count; i++) _pages[i].Margin = new Thickness(0, 0, 0, _pages[i].Visibility == Visibility.Visible ? 24 : 0);
            Pages.RowDefinitions.Clear();
            foreach (var _ in _pages) Pages.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (int i = 0; i < _pages.Count; i++) Grid.SetRow(_pages[i], i);
        }
        else
        {
            Pages.RowDefinitions.Clear();
            foreach (var p in _pages) { Grid.SetRow(p, 0); p.Margin = new Thickness(0); }
        }
    }

    // ------------------------------------------------------------------ tema kartları
    private void BuildThemeCards()
    {
        foreach (var t in ThemeManager.All)
        {
            Brush B(string k) => new SolidColorBrush((Color)ColorConverter.ConvertFromString(t.Colors[k]));
            var preview = new Border { Height = 64, CornerRadius = new CornerRadius(7), Background = B("EditorBg"), BorderBrush = B("Border"), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 0, 9), ClipToBounds = true };
            var lines = new StackPanel { Margin = new Thickness(10, 9, 10, 0) };
            (string key, double w)[] bars = [("Syn.Keyword", 34), ("Syn.Function", 52), ("Syn.String", 40), ("Syn.Comment", 62)];
            for (int i = 0; i < bars.Length; i++)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(i == 2 ? 12 : 0, 0, 0, 5) };
                row.Children.Add(new Border { Width = bars[i].w, Height = 6, CornerRadius = new CornerRadius(3), Background = B(bars[i].key) });
                row.Children.Add(new Border { Width = 26, Height = 6, CornerRadius = new CornerRadius(3), Background = B("Editor.Text"), Opacity = 0.5, Margin = new Thickness(5, 0, 0, 0) });
                lines.Children.Add(row);
            }
            var side = new Border { Width = 18, HorizontalAlignment = HorizontalAlignment.Left, Background = B("Panel"), CornerRadius = new CornerRadius(6, 0, 0, 6) };
            var g = new Grid();
            g.Children.Add(side);
            lines.Margin = new Thickness(28, 9, 8, 0);
            g.Children.Add(lines);
            if (t.IsGlass)
            {
                // Yarı saydam tonların altına duvar kağıdı koy ki kart gerçek görünümü göstersin
                var tint = new Border { Background = B("EditorBg"), CornerRadius = new CornerRadius(6), Child = g };
                preview.Background = new ImageBrush(Wallpaper.SharpFor(t.IsMono)) { Stretch = Stretch.UniformToFill };
                preview.Child = tint;
            }
            else preview.Child = g;

            var content = new StackPanel();
            content.Children.Add(preview);
            var name = new DockPanel();
            name.Children.Add(new TextBlock { Text = t.Name, FontSize = 12.5, Foreground = ThemeManager.Brush("Text") });
            content.Children.Add(name);
            ((TextBlock)name.Children[0]).SetResourceReference(TextBlock.ForegroundProperty, "Text");

            var card = new RadioButton
            {
                Style = (Style)FindResource("TierCard"), GroupName = "theme", Content = content, Tag = t.Id, Width = 168,
                IsChecked = t.Id == _s.Theme,
            };
            card.Checked += (_, _) => { if (!_syncing) _s.Theme = t.Id; };
            ThemeCards.Children.Add(card);
        }
    }

    private void SyncThemeCards()
    {
        _syncing = true;
        foreach (var rb in ThemeCards.Children.OfType<RadioButton>()) rb.IsChecked = (string)rb.Tag == _s.Theme;
        _syncing = false;
    }

    // ------------------------------------------------------------------ router kartları
    private void BuildTierCards()
    {
        string[] icons = ["I.Route", "I.Bolt", "I.Gauge", "I.Brain", "I.Sparkle"];
        for (int i = 0; i < Router.Tiers.Length; i++)
        {
            var t = Router.Tiers[i];
            var sp = new StackPanel();
            var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
            var icon = new IconView { Data = (Geometry)FindResource(icons[i]), Size = 15, Margin = new Thickness(0, 0, 7, 0) };
            icon.SetResourceReference(IconView.ForegroundProperty, i == 0 ? "Accent" : "Text");
            head.Children.Add(icon);
            var title = new TextBlock { Text = t.Name, FontSize = 13, FontWeight = FontWeights.SemiBold };
            title.SetResourceReference(TextBlock.ForegroundProperty, "Text");
            head.Children.Add(title);
            sp.Children.Add(head);
            var desc = new TextBlock { Text = t.Description, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Height = 32 };
            desc.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            sp.Children.Add(desc);
            var card = new RadioButton { Style = (Style)FindResource("TierCard"), GroupName = "tier", Content = sp, Tag = t.Id, Width = 142 };
            card.Checked += (_, _) => { if (!_syncing) _s.RouterMode = t.Id; };
            TierCards.Children.Add(card);
        }
        SyncTierCards();
    }

    private void SyncTierCards()
    {
        _syncing = true;
        foreach (var rb in TierCards.Children.OfType<RadioButton>()) rb.IsChecked = (string)rb.Tag == _s.RouterMode;
        _syncing = false;
    }

    // ------------------------------------------------------------------ kademe modelleri (logolu seçici)
    private Button[] ModelPicks => [FastPick, BalancedPick, PowerPick, MaxPick];

    private string GetModel(string prop) => prop switch
    {
        "FastModel" => _s.FastModel, "BalancedModel" => _s.BalancedModel, "MaxModel" => _s.MaxModel, _ => _s.PowerModel,
    };

    private void SetModel(string prop, string id)
    {
        switch (prop)
        {
            case "FastModel": _s.FastModel = id; break;
            case "BalancedModel": _s.BalancedModel = id; break;
            case "MaxModel": _s.MaxModel = id; break;
            default: _s.PowerModel = id; break;
        }
    }

    private void FillModelPicks()
    {
        foreach (var b in ModelPicks)
        {
            var r = GetModel((string)b.Tag);
            var dock = new DockPanel();
            var chev = new IconView { Data = (Geometry)FindResource("I.ChevronDown"), Size = 12 };
            chev.SetResourceReference(IconView.ForegroundProperty, "Subtle");
            DockPanel.SetDock(chev, Dock.Right);
            dock.Children.Add(chev);
            dock.Children.Add(new BrandLogo { Vendor = ModelCatalog.VendorOfRef(r), Size = 16, Margin = new Thickness(0, 0, 8, 0) });
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            sp.Children.Add(new TextBlock { Text = ModelCatalog.Display(r), FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 150 });
            var prov = new TextBlock { Text = Providers.Name(ModelRef.Parse(r).Provider), FontSize = 11, Margin = new Thickness(7, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            prov.SetResourceReference(TextBlock.ForegroundProperty, "Subtle");
            sp.Children.Add(prov);
            dock.Children.Add(sp);
            b.Content = dock;
        }
    }

    private void ModelPick_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string prop } b) return;
        ModelPicker.Open(b, _s, PlacementMode.Bottom, router: false, GetModel(prop), r => SetModel(prop, r), () => ShowSection(L.T("Sağlayıcılar")));
    }

    private void OnCatalogChanged() => Dispatcher.BeginInvoke(() => { FillModelPicks(); UpdateModelSource(); UpdateProviderStatus(); });

    private void UpdateModelSource()
    {
        int n = ModelCatalog.Models.Count, prov = ModelCatalog.Models.Select(m => m.Provider).Distinct().Count();
        ModelSource.Text = L.F("{0} model, {1} sağlayıcı. Daha fazlası için Sağlayıcılar'dan key ekle.", n, prov);
    }

    private async void RefreshAll_Click(object sender, RoutedEventArgs e)
    {
        ModelSource.Text = L.T("Model listeleri çekiliyor…");
        await ModelCatalog.RefreshAsync(_s);
    }

    // ------------------------------------------------------------------ sağlayıcılar
    private readonly Dictionary<string, TextBlock> _providerStatus = new();

    private void BuildProviders()
    {
        foreach (var p in Providers.All)
        {
            var cfg = Providers.Config(_s, p.Id);
            var card = new Border { CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), Padding = new Thickness(14, 12, 14, 12), Margin = new Thickness(0, 0, 0, 10) };
            card.SetResourceReference(Border.BackgroundProperty, "Surface");
            card.SetResourceReference(Border.BorderBrushProperty, "Border");
            var sp = new StackPanel();

            // Başlık: logo, ad, açıklama, durum
            var head = new DockPanel();
            var status = new TextBlock { FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0), MaxWidth = 260, TextTrimming = TextTrimming.CharacterEllipsis };
            _providerStatus[p.Id] = status;
            DockPanel.SetDock(status, Dock.Right);
            head.Children.Add(status);
            head.Children.Add(new BrandLogo { Vendor = BrandLogo.ForProvider(p.Id), Size = 28, Margin = new Thickness(0, 0, 12, 0) });
            var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            titles.Children.Add(new TextBlock { Text = p.Name, FontSize = 13.5, FontWeight = FontWeights.SemiBold });
            var hint = new TextBlock { Text = p.Hint, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };
            hint.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            titles.Children.Add(hint);
            head.Children.Add(titles);
            sp.Children.Add(head);

            // Giriş satırı: key + base url + bağlan
            var row = new DockPanel { Margin = new Thickness(40, 10, 0, 0) };
            var connect = new Button { Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(8, 0, 0, 0) };
            connect.SetResourceReference(StyleProperty, "Btn.Outline");
            var cIcon = new IconView { Data = (Geometry)FindResource("I.Refresh"), Size = 13, Margin = new Thickness(0, 0, 6, 0) };
            var cText = new StackPanel { Orientation = Orientation.Horizontal };
            cText.Children.Add(cIcon);
            cText.Children.Add(new TextBlock { Text = L.T("Bağlan") });
            connect.Content = cText;
            DockPanel.SetDock(connect, Dock.Right);
            row.Children.Add(connect);

            PasswordBox? key = null;
            TextBox? url = null;
            var inputs = new StackPanel { Orientation = Orientation.Horizontal };
            if (p.Id != "ollama")
            {
                key = new PasswordBox { Width = 260, Password = cfg.ApiKey, ToolTip = p.EnvVar.Length > 0 ? L.F("Boşsa {0} ortam değişkeni kullanılır", p.EnvVar) : null };
                inputs.Children.Add(PasswordField.Create(key, L.T("API anahtarı")));
            }
            if (p.Id is "ollama" or "custom" or "openai" or "openrouter")
            {
                url = new TextBox { Width = p.Id is "ollama" or "custom" ? 260 : 220, Text = cfg.BaseUrl, Tag = p.DefaultBaseUrl.Length > 0 ? p.DefaultBaseUrl : "https://sunucu/v1", FontSize = 12, Margin = new Thickness(key != null ? 8 : 0, 0, 0, 0) };
                inputs.Children.Add(url);
            }
            row.Children.Add(inputs);
            sp.Children.Add(row);
            card.Child = sp;
            ProviderList.Children.Add(card);

            var pid = p.Id;
            if (key != null) key.PasswordChanged += (_, _) =>
            {
                if (pid == "anthropic") _s.ApiKey = key.Password.Trim();
                else { _s.Provider(pid).ApiKey = key.Password.Trim(); _s.ProvidersChanged(); }
            };
            if (url != null) url.TextChanged += (_, _) => { _s.Provider(pid).BaseUrl = url.Text.Trim(); _s.ProvidersChanged(); };
            connect.Click += async (_, _) =>
            {
                _s.Provider(pid).Enabled = true;
                _s.ProvidersChanged();
                status.Text = L.T("Bağlanıyor…");
                status.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                connect.IsEnabled = false;
                await ModelCatalog.RefreshProviderAsync(_s, p);
                connect.IsEnabled = true;
            };
        }
        UpdateProviderStatus();
    }

    private void UpdateProviderStatus()
    {
        foreach (var (id, tb) in _providerStatus)
        {
            if (ModelCatalog.Status.TryGetValue(id, out var st))
            {
                bool err = st.StartsWith(L.T("Bağlanamadı"));
                tb.Text = err ? st : L.T("Bağlı · ") + st;
                tb.ToolTip = st;
                tb.SetResourceReference(TextBlock.ForegroundProperty, err ? "DelFg" : "Success");
            }
            else
            {
                tb.Text = id == "anthropic" ? L.T("Varsayılan liste") : L.T("Bağlı değil");
                tb.SetResourceReference(TextBlock.ForegroundProperty, "Subtle");
            }
        }
    }
    // ------------------------------------------------------------------ fontlar
    private async Task LoadFontsAsync()
    {
        _monoFonts ??= await Task.Run(FindMonoFonts);
        var list = _monoFonts.ToList();
        if (!list.Contains(_s.EditorFont)) list.Insert(0, _s.EditorFont);
        var ui = (await Task.Run(Themes.UiText.InstalledFonts)).ToList();
        if (!ui.Contains(_s.UiFont)) ui.Insert(0, _s.UiFont);
        _syncing = true;
        FontCombo.ItemsSource = list;
        FontCombo.SelectedItem = _s.EditorFont;
        UiFontCombo.ItemsSource = ui;
        UiFontCombo.SelectedItem = _s.UiFont;
        _syncing = false;
        UpdatePreviewFont();
        Themes.UiText.ApplyRendering(UiFontPreviewCard, _s);
    }

    private void UiFontCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || UiFontCombo.SelectedItem is not string f) return;
        _s.UiFont = f;
    }

    private static readonly string[] Preferred = ["Cascadia Code", "Cascadia Mono", "JetBrains Mono", "Fira Code", "Consolas", "Source Code Pro", "IBM Plex Mono", "Hack", "Ubuntu Mono", "Lucida Console", "Courier New"];

    private static List<string> FindMonoFonts()
    {
        var found = new List<string>();
        foreach (var f in Fonts.SystemFontFamilies)
        {
            try
            {
                var tf = new Typeface(f, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
                if (!tf.TryGetGlyphTypeface(out var g) || g.Symbol) continue;
                var map = g.CharacterToGlyphMap;
                if (!map.TryGetValue('i', out var gi) || !map.TryGetValue('W', out var gw) || !map.TryGetValue('m', out var gm)) continue;
                var w = g.AdvanceWidths;
                if (Math.Abs(w[gi] - w[gw]) < 0.001 && Math.Abs(w[gi] - w[gm]) < 0.001) found.Add(f.Source);
            }
            catch { }
        }
        return found.Distinct()
            .OrderBy(n => Array.IndexOf(Preferred, n) is var i && i >= 0 ? i : 100)
            .ThenBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private void FontCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || FontCombo.SelectedItem is not string f) return;
        _s.EditorFont = f;
        UpdatePreviewFont();
    }

    private void UpdatePreviewFont()
    {
        FontPreview.FontFamily = new FontFamily(_s.EditorFont + ", Consolas");
        FontPreview.FontSize = _s.EditorFontSize;
        FontPreview.LineHeight = Math.Round(_s.EditorFontSize * _s.LineHeight);
    }

    // ------------------------------------------------------------------ talimatlar / hakkında
    private void CreateRules_Click(object sender, RoutedEventArgs e)
    {
        var root = _root();
        if (root is null) { MessageBox.Show(Window.GetWindow(this)!, L.T("Önce bir klasör aç."), "ForkCode"); return; }
        var path = Path.Combine(root, ".forkcode", "rules.md");
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "# Project rules\n\nForkCode reads this file in every chat.\n\n- \n");
        }
        _openFile(path);
    }

    private void FillAbout()
    {
        var v = Assembly.GetExecutingAssembly().GetName().Version;
        VersionText.Text = L.F("Sürüm {0}", v?.ToString(3) ?? "1.0.0");
        string wv;
        try { wv = Microsoft.Web.WebView2.Core.CoreWebView2Environment.GetAvailableBrowserVersionString(); }
        catch { wv = L.T("bulunamadı"); }
        AboutList.ItemsSource = new AboutRow[]
        {
            new(L.T("Arayüz"), "WPF · .NET " + Environment.Version.ToString(2)),
            new(L.T("Kod editörü"), "ForkCode Editor (HTML/JS, WebView2 " + wv + ")"),
            new("Anthropic SDK", typeof(Anthropic.AnthropicClient).Assembly.GetName().Version?.ToString(3) ?? "?"),
            new(L.T("Varsayılan model"), ModelCatalog.Display(_s.PowerModel)),
            new(L.T("İşletim sistemi"), Environment.OSVersion.VersionString),
        };
    }

    private void OpenSettingsFolder_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Path.GetDirectoryName(AppSettings.FilePath)}\"") { UseShellExecute = true }); }
        catch { }
    }

    private void OpenSettingsJson_Click(object sender, RoutedEventArgs e)
    {
        _s.Save();
        _openFile(AppSettings.FilePath);
    }
}

using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using ForkCode.Models;

namespace ForkCode.Services;

/// <summary>
/// Tüm ayarlar. Her değişiklik PropertyChanged yayar (UI anında uygular) ve kısa gecikmeyle diske yazılır.
/// </summary>
public sealed class AppSettings : ObservableObject
{
    private static AppSettings? _instance;
    public static AppSettings Instance => _instance ??= Load();

    private static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ForkCode");
    public static string FilePath => Path.Combine(Dir, "settings.json");

    private Timer? _saveTimer;
    private bool _loading;

    // ---------------- Genel
    private bool _openLast = true;
    public bool OpenLastFolder { get => _openLast; set => S(ref _openLast, value); }
    private string _lastFolder = "";
    public string LastFolder { get => _lastFolder; set => S(ref _lastFolder, value); }
    private string _language = "auto";
    /// <summary>auto | tr | en ... (Languages/ klasöründeki dosyalar). Yeniden başlatınca uygulanır.</summary>
    public string Language { get => _language; set => S(ref _language, value); }
    private bool _confirmClose = true;
    public bool ConfirmUnsavedOnClose { get => _confirmClose; set => S(ref _confirmClose, value); }

    private bool _updates = true;
    public bool CheckForUpdates { get => _updates; set => S(ref _updates, value); }

    // ---------------- Görünüm
    private string _theme = "glassblack";
    public string Theme { get => _theme; set => S(ref _theme, value); }
    private double _uiScale = 1.0;
    public double UiScale { get => _uiScale; set => S(ref _uiScale, Math.Clamp(Math.Round(value, 2), 0.8, 1.4)); }
    private string _uiFont = "Segoe UI";
    /// <summary>Arayüz (menü, sohbet, ayarlar) yazı tipi.</summary>
    public string UiFont { get => _uiFont; set => S(ref _uiFont, string.IsNullOrWhiteSpace(value) ? "Segoe UI" : value); }
    private string _uiText = "sharp";
    /// <summary>sharp = ClearType + piksel hizalı (keskin), smooth = ideal yerleşim + gri yumuşatma (macOS gibi).</summary>
    public string UiTextStyle { get => _uiText; set => S(ref _uiText, value is "smooth" ? "smooth" : "sharp"); }
    private bool _animations = true;
    public bool Animations { get => _animations; set => S(ref _animations, value); }
    private bool _statusBar = true;
    public bool ShowStatusBar { get => _statusBar; set => S(ref _statusBar, value); }
    private bool _compactTree;
    public bool CompactExplorer { get => _compactTree; set => S(ref _compactTree, value); }

    // ---------------- Editör
    private string _font = "Cascadia Mono";
    public string EditorFont { get => _font; set => S(ref _font, value); }
    private double _fontSize = 13.5;
    public double EditorFontSize { get => _fontSize; set => S(ref _fontSize, Math.Clamp(Math.Round(value * 2) / 2, 9, 28)); }
    private double _lineHeight = 1.55;
    public double LineHeight { get => _lineHeight; set => S(ref _lineHeight, Math.Clamp(Math.Round(value, 2), 1.1, 2.2)); }
    private int _tabSize = 4;
    public int TabSize { get => _tabSize; set => S(ref _tabSize, Math.Clamp(value, 1, 8)); }
    private bool _insertSpaces = true;
    public bool InsertSpaces { get => _insertSpaces; set => S(ref _insertSpaces, value); }
    private bool _lineNumbers = true;
    public bool LineNumbers { get => _lineNumbers; set => S(ref _lineNumbers, value); }
    private bool _currentLine = true;
    public bool HighlightCurrentLine { get => _currentLine; set => S(ref _currentLine, value); }
    private bool _guides = true;
    public bool IndentGuides { get => _guides; set => S(ref _guides, value); }
    private bool _brackets = true;
    public bool BracketMatching { get => _brackets; set => S(ref _brackets, value); }
    private bool _autoClose = true;
    public bool AutoCloseBrackets { get => _autoClose; set => S(ref _autoClose, value); }
    private bool _smoothScroll = true;
    public bool SmoothScrolling { get => _smoothScroll; set => S(ref _smoothScroll, value); }
    private bool _caretBlink = true;
    public bool CaretBlink { get => _caretBlink; set => S(ref _caretBlink, value); }
    private bool _autoSave;
    public bool AutoSave { get => _autoSave; set => S(ref _autoSave, value); }
    private bool _trim = true;
    public bool TrimTrailingWhitespace { get => _trim; set => S(ref _trim, value); }
    private bool _finalNewline = true;
    public bool InsertFinalNewline { get => _finalNewline; set => S(ref _finalNewline, value); }

    // ---------------- Agent
    private string _apiKey = "";
    [JsonConverter(typeof(SecretConverter))]
    public string ApiKey { get => _apiKey; set => S(ref _apiKey, value); }
    /// <summary>auto | fast | balanced | power | max</summary>
    private string _router = "power";
    public string RouterMode { get => _router; set => S(ref _router, value); }
    private string _fastModel = "claude-haiku-5-5";
    public string FastModel { get => _fastModel; set => S(ref _fastModel, value); }
    private string _balancedModel = "claude-sonnet-5-5";
    public string BalancedModel { get => _balancedModel; set => S(ref _balancedModel, value); }
    private string _powerModel = "claude-opus-5-5";
    public string PowerModel { get => _powerModel; set => S(ref _powerModel, value); }
    private string _maxModel = "claude-fable-5-2";
    public string MaxModel { get => _maxModel; set => S(ref _maxModel, value); }
    private string _effort = "high";
    public string Effort { get => _effort; set => S(ref _effort, value); }
    private bool _showThinking = true;
    public bool ShowThinking { get => _showThinking; set => S(ref _showThinking, value); }
    private bool _limitSteps = true;
    /// <summary>Kapalıysa agent adım sınırı olmadan çalışır.</summary>
    public bool LimitSteps { get => _limitSteps; set => S(ref _limitSteps, value); }
    private int _maxSteps = 60;
    public int MaxSteps { get => _maxSteps; set => S(ref _maxSteps, value <= 0 ? 0 : Math.Clamp(value, 5, 300)); }
    private string _approval = Approvals.Edits;
    /// <summary>ask | edits | full: agent neyi sormadan yapabilir.</summary>
    public string Approval { get => _approval; set => S(ref _approval, Approvals.Normalize(value)); }
    private string _instructions = "";
    public string CustomInstructions { get => _instructions; set => S(ref _instructions, value); }
    private bool _projectRules = true;
    public bool UseProjectRules { get => _projectRules; set => S(ref _projectRules, value); }
    private bool _sendContext = true;
    public bool SendEditorContext { get => _sendContext; set => S(ref _sendContext, value); }
    private bool _autoExpandEdits = true;
    /// <summary>Agent dosya düzenleyince diff sohbette açık gelsin mi.</summary>
    public bool AutoExpandEdits { get => _autoExpandEdits; set => S(ref _autoExpandEdits, value); }

    /// <summary>RouterMode == "model" iken kullanılan model ("sağlayıcı:model").</summary>
    private string _selectedModel = "claude-opus-5-5";
    public string SelectedModel { get => _selectedModel; set => S(ref _selectedModel, value); }
    /// <summary>Favori modeller ("sağlayıcı:model"); model seçicide en üstte, markaya göre gruplu.</summary>
    public List<string> FavoriteModels { get; set; } = [];

    public bool IsFavorite(string modelRef) => FavoriteModels.Contains(modelRef);

    public void ToggleFavorite(string modelRef)
    {
        if (!FavoriteModels.Remove(modelRef)) FavoriteModels.Add(modelRef);
        ProvidersChanged(); // Raise + gecikmeli kaydet
    }

    /// <summary>agent | plan | write</summary>
    private string _agentMode = "agent";
    public string AgentMode { get => _agentMode; set => S(ref _agentMode, value); }

    /// <summary>Sağlayıcı (router) ayarları: key, base url, açık/kapalı.</summary>
    public Dictionary<string, ProviderConfig> Providers { get; set; } = new();

    public ProviderConfig Provider(string id)
    {
        if (!Providers.TryGetValue(id, out var c)) Providers[id] = c = new ProviderConfig();
        return c;
    }

    /// <summary>Sağlayıcı ayarı değiştiğinde çağır: kaydeder ve "Providers" değişikliğini yayar.</summary>
    public void ProvidersChanged()
    {
        Raise(nameof(Providers));
        _saveTimer?.Dispose();
        _saveTimer = new Timer(_ => Save(), null, 400, Timeout.Infinite);
    }

    // ---------------- Terminal
    private string _shell = "powershell";
    public string Shell { get => _shell; set => S(ref _shell, value); }
    private double _termFont = 12;
    public double TerminalFontSize { get => _termFont; set => S(ref _termFont, Math.Clamp(Math.Round(value), 9, 22)); }

    // ------------------------------------------------------------
    private void S<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        if (!Set(ref field, value, name) || _loading) return;
        _saveTimer?.Dispose();
        _saveTimer = new Timer(_ => Save(), null, 400, Timeout.Infinite);
    }

    private static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), JsonOpts);
                if (s != null) { s._loading = false; return s; }
            }
        }
        catch { }
        return new AppSettings();
    }

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip };

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            lock (JsonOpts)
            {
                // Önce geçici dosyaya yaz, sonra yerine koy: yazarken kapanırsa ayarlar sıfırlanmasın
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOpts));
                File.Move(tmp, FilePath, true);
            }
        }
        catch { }
    }
}

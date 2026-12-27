using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;

namespace MiniTavern;

public partial class MainWindow : Window
{
    private readonly string _dataDir = System.IO.Path.Combine(AppContext.BaseDirectory, "data");
    private readonly string _localCharsDir = System.IO.Path.Combine(AppContext.BaseDirectory, "data", "characters");
    private readonly string _localWorldsDir = System.IO.Path.Combine(AppContext.BaseDirectory, "data", "worlds");
    private readonly string _chatsDir = System.IO.Path.Combine(AppContext.BaseDirectory, "data", "chats");
    private readonly string _imagesDir = System.IO.Path.Combine(AppContext.BaseDirectory, "data", "images");
    private readonly string _settingsFile = System.IO.Path.Combine(AppContext.BaseDirectory, "data", "settings.json");

    private readonly string _tavernCharsDir = System.IO.Path.Combine(AppContext.BaseDirectory, "sample_data");
    private readonly string _tavernWorldsDir = System.IO.Path.Combine(AppContext.BaseDirectory, "sample_data");

    private static string EnforceKoboldWrapper(string? exe) => (exe ?? "").Trim();

    private readonly ChatClient _client = new();
    private readonly ImageGenClient _imgClient = new();
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(2.2) };
    private readonly Dictionary<string, BitmapImage> _thumbCache = new();

    private AppSettings _settings = new();
    private List<CharacterCard> _cards = new();
    private CharacterCard? _currentCard;
    private List<WorldBook> _worlds = new();
    private WorldBook? _editingWorld;
    private ChatSession _chat = new();
    private bool _isLoadingUi = true;
    private bool _streaming = false;
    private CancellationTokenSource? _streamCts;
    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly DispatcherTimer _reloadDebounce = new() { Interval = TimeSpan.FromMilliseconds(400) };

    public MainWindow()
    {
        InitializeComponent();
        _toastTimer.Tick += (_, _) => { ToastBanner.Visibility = Visibility.Collapsed; _toastTimer.Stop(); };
        _reloadDebounce.Tick += (_, _) =>
        {
            _reloadDebounce.Stop();
            _thumbCache.Clear();
            LoadAllCards();
            LoadAllWorlds();
            if (_currentCard != null)
            {
                var updated = _cards.FirstOrDefault(c => c.Id == _currentCard.Id);
                if (updated != null)
                {
                    _currentCard = updated;
                    BgAvatarImage.Source = updated.HasAvatar ? LoadThumb(updated.FilePath, 420) : null;
                    RenderCardDetail();
                }
            }
        };
        Loaded += async (_, _) => await BootAsync();
        Closed += (_, _) => { foreach (var w in _watchers) w.Dispose(); };
    }

    private void SetupWatchers()
    {
        foreach (var w in _watchers) w.Dispose();
        _watchers.Clear();
        foreach (var dir in new[] { _localCharsDir, _tavernCharsDir, _localWorldsDir, _tavernWorldsDir })
        {
            if (!Directory.Exists(dir)) continue;
            try
            {
                var fsw = new FileSystemWatcher(dir) { NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size, EnableRaisingEvents = true };
                FileSystemEventHandler handler = (_, _) => Dispatcher.Invoke(() => { _reloadDebounce.Stop(); _reloadDebounce.Start(); });
                RenamedEventHandler rHandler = (_, _) => Dispatcher.Invoke(() => { _reloadDebounce.Stop(); _reloadDebounce.Start(); });
                fsw.Created += handler;
                fsw.Changed += handler;
                fsw.Deleted += handler;
                fsw.Renamed += rHandler;
                _watchers.Add(fsw);
            }
            catch { }
        }
    }

    private void OnWindowDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
    }

    private void OnWindowDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return;

        EnsureDirs();
        CharacterCard? lastCard = null;
        WorldBook? lastWorld = null;
        int cardCount = 0, worldCount = 0, failCount = 0;

        foreach (var src in files)
        {
            if (!File.Exists(src)) continue;
            string ext = System.IO.Path.GetExtension(src).ToLowerInvariant();
            string fname = System.IO.Path.GetFileName(src);

            if (ext == ".png")
            {
                string dest = System.IO.Path.Combine(_localCharsDir, fname);
                if (!string.Equals(System.IO.Path.GetFullPath(src), System.IO.Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase))
                    File.Copy(src, dest, overwrite: true);
                var parsed = CardParser.ParseFile(dest, $"local:{fname}", "local");
                if (parsed != null) { lastCard = parsed; cardCount++; }
                else { failCount++; }
            }
            else if (ext == ".json")
            {
                // Detect whether JSON is a World Info book or a Character Card
                bool isWorld = false;
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(src));
                    isWorld = doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("entries", out _);
                }
                catch { }

                if (isWorld)
                {
                    string dest = System.IO.Path.Combine(_localWorldsDir, fname);
                    if (!string.Equals(System.IO.Path.GetFullPath(src), System.IO.Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase))
                        File.Copy(src, dest, overwrite: true);
                    var wb = WorldInfoEngine.LoadFile(dest, $"local:{fname}", false);
                    if (wb != null) { lastWorld = wb; worldCount++; }
                    else { failCount++; }
                }
                else
                {
                    string dest = System.IO.Path.Combine(_localCharsDir, fname);
                    if (!string.Equals(System.IO.Path.GetFullPath(src), System.IO.Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase))
                        File.Copy(src, dest, overwrite: true);
                    var parsed = CardParser.ParseFile(dest, $"local:{fname}", "local");
                    if (parsed != null) { lastCard = parsed; cardCount++; }
                    else { failCount++; }
                }
            }
        }

        _thumbCache.Clear();
        LoadAllCards();
        LoadAllWorlds();

        if (lastCard != null)
        {
            var found = _cards.FirstOrDefault(c => c.Id == lastCard.Id);
            if (found != null) SelectCard(found, closeDrawers: false);
            ShowToast($"已拖入并更新角色卡: {lastCard.Name}" + (cardCount > 1 ? $" (共 {cardCount} 张)" : ""));
        }
        else if (lastWorld != null)
        {
            var found = _worlds.FirstOrDefault(w => w.Id == lastWorld.Id);
            if (found != null)
            {
                if (!_settings.ActiveWorlds.Contains(found.Id)) { _settings.ActiveWorlds.Add(found.Id); SaveSettings(); }
                OpenWorldEditor(found);
            }
            ShowToast($"已拖入并启用世界书: {lastWorld.Name}" + (worldCount > 1 ? $" (共 {worldCount} 本)" : ""));
        }
        else if (failCount > 0)
        {
            ShowToast("拖入的文件不是有效的角色卡(PNG/JSON)或世界书(JSON)");
        }
    }

    private void ShowToast(string msg)
    {
        ToastText.Text = msg;
        ToastBanner.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void EnsureDirs()
    {
        Directory.CreateDirectory(_dataDir);
        Directory.CreateDirectory(_localCharsDir);
        Directory.CreateDirectory(_localWorldsDir);
        Directory.CreateDirectory(_chatsDir);
        Directory.CreateDirectory(_imagesDir);
    }

    private void LoadSettings()
    {
        EnsureDirs();
        if (File.Exists(_settingsFile))
        {
            try
            {
                var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_settingsFile));
                if (loaded != null) _settings = loaded;
            }
            catch { }
        }
        _settings.KoboldExe = EnforceKoboldWrapper(_settings.KoboldExe);
    }

    private void SaveSettings()
    {
        EnsureDirs();
        var json = JsonSerializer.Serialize(_settings, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(_settingsFile, json);
        UpdateStatusBar();
    }

    private async Task BootAsync()
    {
        _isLoadingUi = true;
        LoadSettings();
        ApplySettingsToUi();
        LoadAllCards();
        LoadAllWorlds();
        SetupWatchers();
        _isLoadingUi = false;

        UpdateStatusBar();

        // Auto-select last active card or Seraphina
        var target = _cards.FirstOrDefault(c => c.Id == _settings.ActiveCardId)
                     ?? _cards.FirstOrDefault(c => c.FileName.Equals("default_Seraphina.png", StringComparison.OrdinalIgnoreCase))
                     ?? _cards.FirstOrDefault();
        if (target != null) SelectCard(target, closeDrawers: false);

        if (!_settings.EnvCheckDone)
        {
            var rep = AiAssistEngine.RunEnvironmentCheck(_settings);
            _settings.EnvCheckDone = true;
            SaveSettings();
            if (rep.IsLowSpecOrMobile)
            {
                ShowLowSpecGuideDialog(rep);
            }
            else if (rep.MissingItems.Count > 0)
            {
                LblTuneResult.Text = rep.HumanSummary;
            }
        }

        await TestApiAsync();
    }

    private void ApplySettingsToUi()
    {
        SldTemp.Value = Math.Clamp(_settings.Temperature, 0, 2);
        TxtTemp.Text = _settings.Temperature.ToString("0.00");
        SldTopP.Value = Math.Clamp(_settings.TopP, 0, 1);
        LblTopP.Text = _settings.TopP.ToString("0.00");
        SldRepPen.Value = Math.Clamp(_settings.RepPen, 1, 1.5);
        LblRepPen.Text = _settings.RepPen.ToString("0.00");
        SldMaxTokens.Value = Math.Clamp(_settings.MaxTokens, 64, 4096);
        LblMaxTokens.Text = _settings.MaxTokens.ToString();

        TxtLocalUrl.Text = string.IsNullOrWhiteSpace(_settings.LocalUrl) ? "http://127.0.0.1:49491/v1" : _settings.LocalUrl;
        CmbLocalModel.Text = _settings.LocalModel ?? "";
        TxtKoboldExe.Text = EnforceKoboldWrapper(_settings.KoboldExe);
        TxtKoboldPort.Text = (_settings.KoboldPort > 0 ? _settings.KoboldPort : 49491).ToString();
        TxtKoboldCtx.Text = (_settings.KoboldCtx > 0 ? _settings.KoboldCtx : 32768).ToString();
        TxtKoboldLayers.Text = _settings.KoboldGpuLayers.ToString();
        TxtKoboldCuda.Text = _settings.KoboldCuda ?? "0 1";
        ScanLocalGgufModels();
        if (!string.IsNullOrWhiteSpace(_settings.KoboldGguf)) CmbGgufPath.Text = _settings.KoboldGguf;

        TxtRemoteUrl.Text = string.IsNullOrWhiteSpace(_settings.RemoteApiUrl) ? "https://api.openai.com/v1" : _settings.RemoteApiUrl;
        TxtRemoteKey.Password = _settings.RemoteApiKey ?? "";
        CmbRemoteModel.Text = _settings.RemoteModel ?? "";
        ApplyConnectModeUi(_settings.ConnectionMode == "api" ? "api" : "local");

        TxtUserName.Text = _settings.UserName;
        TxtUserPersona.Text = _settings.UserPersona;
        TxtSysPrompt.Text = _settings.SystemPrompt;
        TxtPostHist.Text = _settings.PostHistoryInstructions;
        ChkShowThink.IsChecked = _settings.ShowThink;

        ChkEmbeddedWorld.IsChecked = _settings.UseEmbeddedWorld;
        TxtScanDepth.Text = _settings.ScanDepth.ToString();

        // AI辅助 / 生图设置
        TxtAssistChannelUrl.Text = string.IsNullOrWhiteSpace(_settings.AssistChannelUrl) ? "https://ai-prometheus-home.com/api/assist/channel" : _settings.AssistChannelUrl;
        TxtAssistChannelToken.Password = _settings.AssistChannelToken ?? "";
        ChkAssistAutoGuard.IsChecked = _settings.AssistAutoGuard;
        ApplyAssistModeUi(_settings.AssistMode == "rescue_paid" ? "rescue_paid" : "self_api");

        TxtComfyUrl.Text = string.IsNullOrWhiteSpace(_settings.ComfyUrl) ? "http://127.0.0.1:8188" : _settings.ComfyUrl;
        ChkComfyHighRes.IsChecked = _settings.ComfyHighRes;
        TxtWorkflowPath.Text = _settings.ComfyWorkflowPath ?? "";
        TxtImgPrefix.Text = _settings.ImgPromptPrefix ?? "";
        TxtImgNegative.Text = _settings.ImgNegativePrompt ?? "";
        TxtImgWebUrl.Text = _settings.ImgWebApiUrl ?? "";
        TxtImgWebKey.Password = _settings.ImgWebApiKey ?? "";
        TxtImgWebModel.Text = string.IsNullOrWhiteSpace(_settings.ImgWebApiModel) ? "dall-e-3" : _settings.ImgWebApiModel;
        ApplyImgProviderUi(_settings.ImgProvider == "webapi" ? "webapi" : "comfy");
    }

    private void ApplyAssistModeUi(string mode)
    {
        bool isRescue = mode == "rescue_paid";
        var pr = _settings.Pricing ?? new PricingConfig();
        CardModeRescue.BorderThickness = new Thickness(isRescue ? 2.0 : 1.0);
        CardModeSelf.BorderThickness = new Thickness(!isRescue ? 2.0 : 1.0);
        BtnSelectRescue.Content = isRescue ? "✓ 求救模式已启用" : "启用求救通道";
        BtnSelectSelf.Content = !isRescue ? "✓ 自连模式已启用" : "使用自连模式";
        LblPricingStrip.Text = $"可选增值：云端生图 预览{pr.CloudPreviewYuan:0.#}元 / 高清{pr.CloudHdYuan:0.#}元 · 环境一键补齐 {pr.EnvAutofixYuan:0.#}元/次 · 会员包月 {pr.VipMonthlyYuan:0.#}元享折扣";
        string modelTxt = string.IsNullOrWhiteSpace(_settings.DetectedModelLabel) ? _settings.EffectiveTextModel : _settings.DetectedModelLabel;
        LblAssistSummary.Text = isRescue
            ? $"状态：⭐ 付费求救模式（{pr.RescueYuan:0.#}元/次 · 网页直连）· 上下文上限 {_settings.ContextLimit}"
            : $"状态：🆓 自连模式（免费）· 模型 {modelTxt} · 上下文上限 {_settings.ContextLimit}";
    }

    private void ApplyImgProviderUi(string provider)
    {
        bool isWeb = provider == "webapi";
        PanelImgComfy.Visibility = isWeb ? Visibility.Collapsed : Visibility.Visible;
        PanelImgWeb.Visibility = isWeb ? Visibility.Visible : Visibility.Collapsed;
        BtnImgModeComfy.Background = !isWeb ? (Brush)FindResource("AccentGoldBg") : Brushes.Transparent;
        BtnImgModeComfy.BorderBrush = !isWeb ? (Brush)FindResource("AccentGold") : Brushes.Transparent;
        BtnImgModeWeb.Background = isWeb ? (Brush)FindResource("AccentGoldBg") : Brushes.Transparent;
        BtnImgModeWeb.BorderBrush = isWeb ? (Brush)FindResource("AccentGold") : Brushes.Transparent;
    }

    private void ApplyConnectModeUi(string mode)
    {
        bool isApi = mode == "api";
        PanelConnLocal.Visibility = isApi ? Visibility.Collapsed : Visibility.Visible;
        PanelConnApi.Visibility = isApi ? Visibility.Visible : Visibility.Collapsed;
        BtnModeLocal.Background = !isApi ? (Brush)FindResource("AccentGoldBg") : Brushes.Transparent;
        BtnModeLocal.BorderBrush = !isApi ? (Brush)FindResource("AccentGold") : Brushes.Transparent;
        BtnModeApi.Background = isApi ? (Brush)FindResource("AccentGoldBg") : Brushes.Transparent;
        BtnModeApi.BorderBrush = isApi ? (Brush)FindResource("AccentGold") : Brushes.Transparent;
    }

    private void UpdateStatusBar()
    {
        StatusCharText.Text = _currentCard?.Name ?? "未选角色";
        StatusTempText.Text = $"温度 {_settings.Temperature:0.00}";
        int wc = (_settings.ActiveWorlds?.Count ?? 0) + (_settings.UseEmbeddedWorld && _currentCard?.EmbeddedWorld != null ? 1 : 0);
        StatusWorldText.Text = $"世界书 {wc}";
        StatusModeText.Text = _settings.UsesVllm ? "vLLM" : (_settings.ConnectionMode == "api" ? "API" : "本地");
    }

    /* ---------------- Drawers ---------------- */
    private void CloseAllDrawers()
    {
        DrawerTemp.Visibility = Visibility.Collapsed;
        DrawerSettings.Visibility = Visibility.Collapsed;
        DrawerWorld.Visibility = Visibility.Collapsed;
        DrawerCards.Visibility = Visibility.Collapsed;
        DrawerConnect.Visibility = Visibility.Collapsed;
        DrawerAssist.Visibility = Visibility.Collapsed;
        foreach (var b in new[] { BtnTabTemp, BtnTabSettings, BtnTabWorld, BtnTabCards, BtnTabConnect, BtnTabAssist })
        {
            b.Background = Brushes.Transparent;
            b.BorderBrush = Brushes.Transparent;
        }
    }

    private void OnCloseDrawers(object sender, RoutedEventArgs e) => CloseAllDrawers();

    private void OnTabClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag) return;
        Border target = tag switch
        {
            "temp" => DrawerTemp,
            "settings" => DrawerSettings,
            "world" => DrawerWorld,
            "connect" => DrawerConnect,
            "assist" => DrawerAssist,
            _ => DrawerCards,
        };
        bool wasVisible = target.Visibility == Visibility.Visible;
        CloseAllDrawers();
        if (!wasVisible)
        {
            target.Visibility = Visibility.Visible;
            btn.Background = (Brush)FindResource("AccentGoldBg");
            btn.BorderBrush = (Brush)FindResource("AccentGold");
        }
    }

    /* ---------------- Temperature & API ---------------- */
    private void OnTempSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isLoadingUi) return;
        _settings.Temperature = Math.Round(SldTemp.Value, 2);
        TxtTemp.Text = _settings.Temperature.ToString("0.00");
        UpdateStatusBar();
    }

    private void OnTempTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isLoadingUi) return;
        if (double.TryParse(TxtTemp.Text, out double v))
        {
            v = Math.Clamp(Math.Round(v, 2), 0, 2);
            _settings.Temperature = v;
            if (Math.Abs(SldTemp.Value - v) > 0.005) SldTemp.Value = v;
            UpdateStatusBar();
        }
    }

    private void OnSamplerSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isLoadingUi) return;
        LblTopP.Text = SldTopP.Value.ToString("0.00");
        LblRepPen.Text = SldRepPen.Value.ToString("0.00");
        LblMaxTokens.Text = ((int)SldMaxTokens.Value).ToString();
    }

    private void OnConnModeSwitch(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string mode) return;
        ApplyConnectModeUi(mode);
        LblApiMsg.Text = mode == "api" ? "当前编辑：在线 API 模式（点击保存并启用）" : "当前编辑：本地模型模式（点击保存并启用）";
    }

    private void OnLocalPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string url)
        {
            TxtLocalUrl.Text = url;
            _ = TestApiAsync();
        }
    }

    private void OnRemotePresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag)
        {
            var parts = tag.Split('|');
            TxtRemoteUrl.Text = parts[0];
            if (parts.Length > 1) CmbRemoteModel.Text = parts[1];
            ShowToast($"已填入预设：{parts[0]} ({(parts.Length > 1 ? parts[1] : "")})");
        }
    }

    private void ScanLocalGgufModels()
    {
        string prev = CmbGgufPath.Text;
        CmbGgufPath.Items.Clear();
        var dirs = new[] { System.IO.Path.Combine(AppContext.BaseDirectory, "models"), System.IO.Path.Combine(AppContext.BaseDirectory, "data", "models") };
        var found = new List<string>();
        foreach (var d in dirs)
        {
            if (!Directory.Exists(d)) continue;
            try
            {
                foreach (var f in Directory.EnumerateFiles(d, "*.gguf", SearchOption.AllDirectories))
                {
                    var fn = System.IO.Path.GetFileName(f);
                    // Skip non-first shards like -00002-of-00002.gguf and mmproj vision projectors
                    if (Regex.IsMatch(fn, @"-0000[2-9]-of-", RegexOptions.IgnoreCase)) continue;
                    if (fn.Contains("mmproj", StringComparison.OrdinalIgnoreCase)) continue;
                    found.Add(f);
                }
            }
            catch { }
        }
        foreach (var f in found.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x))
            CmbGgufPath.Items.Add(f);
        if (!string.IsNullOrWhiteSpace(prev)) CmbGgufPath.Text = prev;
        else if (found.Count > 0) CmbGgufPath.Text = found[0];
    }

    private void OnScanGgufClick(object sender, RoutedEventArgs e)
    {
        ScanLocalGgufModels();
        ShowToast($"扫描到 {CmbGgufPath.Items.Count} 个本地 GGUF 模型");
    }

    private void OnBrowseGgufClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "GGUF 模型 (*.gguf)|*.gguf|所有文件 (*.*)|*.*", Title = "选择本地 GGUF 模型" };
        if (dlg.ShowDialog() == true) CmbGgufPath.Text = dlg.FileName;
    }

    private void OnBrowseKoboldExeClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "KoboldCpp (*.exe)|*.exe", Title = "选择 koboldcpp.exe" };
        if (dlg.ShowDialog() == true) TxtKoboldExe.Text = dlg.FileName;
    }

    private async void OnStartKoboldClick(object sender, RoutedEventArgs e)
    {
        string exe = EnforceKoboldWrapper(TxtKoboldExe.Text);
        TxtKoboldExe.Text = exe;
        string gguf = CmbGgufPath.Text.Trim();
        if (!File.Exists(exe)) { ShowToast($"找不到 KoboldCpp: {exe}"); return; }
        if (!File.Exists(gguf)) { ShowToast($"找不到 GGUF 模型: {gguf}"); return; }

        int port = int.TryParse(TxtKoboldPort.Text, out int p) && p > 0 ? p : 49491;
        int ctx = int.TryParse(TxtKoboldCtx.Text, out int c) && c >= 512 ? c : 32768;
        int layers = int.TryParse(TxtKoboldLayers.Text, out int l) ? l : 42;
        string cuda = TxtKoboldCuda.Text.Trim();

        _settings.KoboldExe = exe;
        _settings.KoboldGguf = gguf;
        _settings.KoboldPort = port;
        _settings.KoboldCtx = ctx;
        _settings.KoboldGpuLayers = layers;
        _settings.KoboldCuda = cuda;
        _settings.LocalUrl = $"http://127.0.0.1:{port}/v1";
        _settings.ConnectionMode = "local";
        _settings.ApiUrl = _settings.LocalUrl;
        _settings.ApiKey = "";
        TxtLocalUrl.Text = _settings.LocalUrl;
        SaveSettings();

        // Check if already running on this port
        TxtKoboldLog.Text = $"[{DateTime.Now:HH:mm:ss}] 正在检查端口 {port} ...";
        var (alreadyOk, alreadyModels, _) = await _client.FetchModelsAsync(_settings.LocalUrl, "");
        if (alreadyOk)
        {
            string mName = alreadyModels.FirstOrDefault() ?? "local";
            TxtKoboldLog.Text = $"[{DateTime.Now:HH:mm:ss}] ✅ 端口 {port} 已在线：{mName}（无需重复启动）";
            ShowToast($"端口 {port} 已有本地模型在线");
            await TestApiAsync();
            return;
        }

        string cudaArgs = string.IsNullOrWhiteSpace(cuda) ? "" : $"--usecuda {cuda} --gpulayers {layers} ";
        if (cuda.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 2)
            cudaArgs += "--tensor_split 1.4 1 ";
        string args = $"--model \"{gguf}\" {cudaArgs}--port {port} --contextsize {ctx} --jinjathink false --reasoningeffort none";

        try
        {
            string tempDir = System.IO.Path.Combine(AppContext.BaseDirectory, "data", "tmp");
            Directory.CreateDirectory(tempDir);
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = exe,
                Arguments = args,
                WorkingDirectory = System.IO.Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.Environment["TEMP"] = tempDir;
            psi.Environment["TMP"] = tempDir;

            BtnStartKobold.IsEnabled = false;
            BtnStartKobold.Content = "⏳ 启动中 (0s)...";
            TxtKoboldLog.Text = $"[{DateTime.Now:HH:mm:ss}] 正在拉起 koboldcpp.exe，加载 {System.IO.Path.GetFileName(gguf)} ...\n";

            var proc = new System.Diagnostics.Process { StartInfo = psi, EnableRaisingEvents = true };
            void AppendLog(string? line)
            {
                if (string.IsNullOrWhiteSpace(line)) return;
                Dispatcher.Invoke(() =>
                {
                    TxtKoboldLog.AppendText(line + "\n");
                    if (TxtKoboldLog.Text.Length > 4000) TxtKoboldLog.Text = TxtKoboldLog.Text[^3000..];
                    TxtKoboldLog.ScrollToEnd();
                });
            }
            proc.OutputDataReceived += (_, ev) => AppendLog(ev.Data);
            proc.ErrorDataReceived += (_, ev) => AppendLog(ev.Data);
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            LblApiMsg.Text = $"正在后台加载 {System.IO.Path.GetFileName(gguf)} 到端口 {port} (PID={proc.Id})...";
            ShowToast($"已开始加载本地模型 (PID={proc.Id})");

            for (int i = 1; i <= 45; i++)
            {
                await Task.Delay(2000);
                int sec = i * 2;
                BtnStartKobold.Content = $"⏳ 加载中 ({sec}s)...";
                if (proc.HasExited)
                {
                    LblApiMsg.Text = $"koboldcpp 进程已退出 (code={proc.ExitCode})，请看上方日志";
                    TxtKoboldLog.AppendText($"[{DateTime.Now:HH:mm:ss}] ❌ 进程提前退出，退出码 {proc.ExitCode}\n");
                    return;
                }
                var (ok, models, _) = await _client.FetchModelsAsync(_settings.LocalUrl, "");
                if (ok && models.Count > 0)
                {
                    await TestApiAsync();
                    TxtKoboldLog.AppendText($"[{DateTime.Now:HH:mm:ss}] ✅ 加载完成（耗时 {sec}s）：{models[0]}\n");
                    TxtKoboldLog.ScrollToEnd();
                    ShowToast($"本地模型已就绪: {models[0]}");
                    return;
                }
            }
            LblApiMsg.Text = "仍在加载中，可稍后点「检测连接」查看状态。";
        }
        catch (Exception ex)
        {
            LblApiMsg.Text = $"启动失败: {ex.Message}";
            TxtKoboldLog.AppendText($"[{DateTime.Now:HH:mm:ss}] ❌ 启动失败: {ex.Message}\n");
            ShowToast($"启动失败: {ex.Message}");
        }
        finally
        {
            BtnStartKobold.IsEnabled = true;
            BtnStartKobold.Content = "▶ 启动本地模型";
        }
    }

    private async void OnStopKoboldClick(object sender, RoutedEventArgs e)
    {
        int killed = 0;
        foreach (var proc in System.Diagnostics.Process.GetProcessesByName("koboldcpp"))
        {
            try { proc.Kill(true); killed++; } catch { }
        }
        await Task.Delay(500);
        await TestApiAsync();
        TxtKoboldLog.Text = killed > 0
            ? $"[{DateTime.Now:HH:mm:ss}] ■ 已停止 {killed} 个 KoboldCpp 进程并释放显存。"
            : $"[{DateTime.Now:HH:mm:ss}] 当前没有运行中的 KoboldCpp 进程。";
        ShowToast(killed > 0 ? $"已停止 {killed} 个 KoboldCpp 进程并释放显存" : "当前没有运行中的 KoboldCpp 进程");
    }

    private async void OnTestApiClick(object sender, RoutedEventArgs e) => await TestApiAsync();

    private async Task TestApiAsync()
    {
        bool isApi = PanelConnApi.Visibility == Visibility.Visible;
        string url = (isApi ? TxtRemoteUrl.Text : TxtLocalUrl.Text).Trim();
        string key = isApi ? TxtRemoteKey.Password.Trim() : "";
        var cmb = isApi ? CmbRemoteModel : CmbLocalModel;
        // Explicit engine selection overrides the legacy connection widgets.
        if (_settings.UsesVllm)
        {
            url = _settings.EffectiveTextUrl;
            key = _settings.EffectiveTextApiKey;
            cmb = CmbLocalModel;
        }

        LblApiMsg.Text = $"正在检测 {url} ...";
        var (ok, models, err) = await _client.FetchModelsAsync(url, key);
        string prev = cmb.Text.Trim();
        cmb.Items.Clear();
        if (ok && models.Count > 0)
        {
            ApiStatusDot.Fill = new SolidColorBrush(Color.FromRgb(0x6E, 0xC2, 0x7C));
            ApiStatusDot.ToolTip = $"已连接: {models[0]}";
            foreach (var m in models) cmb.Items.Add(m);
            cmb.Text = !string.IsNullOrWhiteSpace(prev) && models.Contains(prev) ? prev : models[0];
            LblApiMsg.Text = $"在线 · 检测到 {models.Count} 个模型 ({models[0]})";
        }
        else
        {
            ApiStatusDot.Fill = new SolidColorBrush(Color.FromRgb(0xD4, 0x5D, 0x5D));
            ApiStatusDot.ToolTip = $"离线: {err}";
            cmb.Text = prev;
            LblApiMsg.Text = $"未连接: {err}";
        }
    }

    private async void OnSaveConnectClick(object sender, RoutedEventArgs e)
    {
        bool isApi = PanelConnApi.Visibility == Visibility.Visible;
        _settings.ConnectionMode = isApi ? "api" : "local";
        _settings.LocalUrl = TxtLocalUrl.Text.Trim();
        _settings.LocalModel = CmbLocalModel.Text.Trim();
        _settings.RemoteApiUrl = TxtRemoteUrl.Text.Trim();
        _settings.RemoteApiKey = TxtRemoteKey.Password.Trim();
        _settings.RemoteModel = CmbRemoteModel.Text.Trim();

        _settings.ApiUrl = isApi ? _settings.RemoteApiUrl : _settings.LocalUrl;
        _settings.ApiKey = isApi ? _settings.RemoteApiKey : "";
        _settings.Model = isApi ? _settings.RemoteModel : _settings.LocalModel;
        if (_settings.UsesVllm && !isApi)
            _settings.VllmModel = CmbLocalModel.Text.Trim();
        SaveSettings();
        ShowToast(_settings.UsesVllm ? $"文本引擎 vLLM: {_settings.EffectiveTextUrl}"
                  : (isApi ? $"已切换至在线 API: {_settings.ApiUrl}" : $"已切换至本地模型: {_settings.ApiUrl}"));
        await TestApiAsync();
    }

    private void OnSaveTempClick(object sender, RoutedEventArgs e)
    {
        _settings.Temperature = Math.Round(SldTemp.Value, 2);
        _settings.TopP = Math.Round(SldTopP.Value, 2);
        _settings.RepPen = Math.Round(SldRepPen.Value, 2);
        _settings.MaxTokens = (int)SldMaxTokens.Value;
        SaveSettings();
        ShowToast($"已保存温度 {_settings.Temperature:0.00} 与采样参数");
    }

    private void OnResetTempClick(object sender, RoutedEventArgs e)
    {
        SldTemp.Value = 0.85;
        SldTopP.Value = 0.95;
        SldRepPen.Value = 1.12;
        SldMaxTokens.Value = 512;
        ShowToast("已恢复默认采样参数");
    }

    /* ---------------- Settings (设定) ---------------- */
    private void OnSaveSettingsClick(object sender, RoutedEventArgs e)
    {
        _settings.UserName = string.IsNullOrWhiteSpace(TxtUserName.Text) ? "User" : TxtUserName.Text.Trim();
        _settings.UserPersona = TxtUserPersona.Text;
        _settings.SystemPrompt = TxtSysPrompt.Text;
        _settings.PostHistoryInstructions = TxtPostHist.Text;
        SaveSettings();
        RenderChat();
        ShowToast("已保存设定");
    }

    /* ---------------- Cards (读卡) ---------------- */
    private BitmapImage? LoadThumb(string path, int decodeWidth = 100)
    {
        string key = $"{path}|{decodeWidth}";
        if (_thumbCache.TryGetValue(key, out var cached)) return cached;
        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = decodeWidth;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            _thumbCache[key] = bmp;
            return bmp;
        }
        catch { return null; }
    }

    private void LoadAllCards()
    {
        _cards.Clear();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sources = new[] { ("local", _localCharsDir), ("tavern", _tavernCharsDir) };
        foreach (var (src, dir) in sources)
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.GetFiles(dir).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                var ext = System.IO.Path.GetExtension(file).ToLowerInvariant();
                if (ext is not (".png" or ".json")) continue;
                var fname = System.IO.Path.GetFileName(file);
                if (!seenNames.Add(fname)) continue;
                var id = $"{src}:{fname}";
                var card = CardParser.ParseFile(file, id, src);
                if (card != null) _cards.Add(card);
            }
        }
        BtnCardSubList.Content = $"角色库 ({_cards.Count})";
        RenderCardList();
    }

    private void OnCardSearchChanged(object sender, TextChangedEventArgs e) => RenderCardList();
    private void OnRefreshCardsClick(object sender, RoutedEventArgs e) { _thumbCache.Clear(); LoadAllCards(); ShowToast($"已刷新 {_cards.Count} 张角色卡"); }

    private void OnCardSubTabClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag) return;
        CardTabList.Visibility = tag == "list" ? Visibility.Visible : Visibility.Collapsed;
        CardTabDetail.Visibility = tag == "detail" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RenderCardList()
    {
        CardListPanel.Children.Clear();
        string kw = (TxtCardSearch.Text ?? "").Trim();
        foreach (var c in _cards)
        {
            if (!string.IsNullOrEmpty(kw) &&
                c.Name.IndexOf(kw, StringComparison.OrdinalIgnoreCase) < 0 &&
                !c.Tags.Any(t => t.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0))
                continue;

            bool isActive = _currentCard?.Id == c.Id;
            var border = new Border
            {
                Background = isActive ? (Brush)FindResource("AccentGoldBg") : new SolidColorBrush(Color.FromArgb(0x90, 0x0C, 0x0E, 0x12)),
                BorderBrush = isActive ? (Brush)FindResource("AccentGold") : (Brush)FindResource("BorderSoft"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(7),
                Margin = new Thickness(0, 0, 0, 6),
                Cursor = Cursors.Hand,
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(50) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            if (c.HasAvatar && LoadThumb(c.FilePath, 96) is { } bmp)
            {
                var imgBorder = new Border { Width = 44, Height = 56, CornerRadius = new CornerRadius(5), ClipToBounds = true };
                imgBorder.Child = new Image { Source = bmp, Stretch = Stretch.UniformToFill };
                Grid.SetColumn(imgBorder, 0);
                grid.Children.Add(imgBorder);
            }
            else
            {
                var ph = new Border { Width = 44, Height = 56, CornerRadius = new CornerRadius(5), Background = new SolidColorBrush(Color.FromRgb(0x23, 0x28, 0x32)) };
                ph.Child = new TextBlock { Text = c.Name.Length > 0 ? c.Name[..1] : "?", HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.Bold };
                Grid.SetColumn(ph, 0);
                grid.Children.Add(ph);
            }

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
            info.Children.Add(new TextBlock { Text = c.Name, FontWeight = FontWeights.SemiBold, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis });
            var metaParts = new List<string> { c.Source == "local" ? "本地" : "酒馆库" };
            if (c.EmbeddedWorld != null && c.EmbeddedWorld.Entries.Count > 0) metaParts.Add($"卡内书 {c.EmbeddedWorld.Entries.Count}");
            if (c.AlternateGreetings.Count > 0) metaParts.Add($"开场白 {c.AlternateGreetings.Count + 1}");
            info.Children.Add(new TextBlock { Text = string.Join(" · ", metaParts), FontSize = 11, Foreground = (Brush)FindResource("MutedText"), Margin = new Thickness(0, 3, 0, 0) });
            Grid.SetColumn(info, 1);
            grid.Children.Add(info);

            border.Child = grid;
            var cardRef = c;
            border.MouseLeftButtonUp += (_, _) => SelectCard(cardRef, closeDrawers: true);
            CardListPanel.Children.Add(border);
        }
    }

    private void OnImportCardClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "角色卡 (*.png;*.json)|*.png;*.json", Title = "导入角色卡" };
        if (dlg.ShowDialog() != true) return;
        EnsureDirs();
        string dest = System.IO.Path.Combine(_localCharsDir, System.IO.Path.GetFileName(dlg.FileName));
        File.Copy(dlg.FileName, dest, overwrite: true);
        var parsed = CardParser.ParseFile(dest, $"local:{System.IO.Path.GetFileName(dest)}", "local");
        if (parsed == null)
        {
            File.Delete(dest);
            ShowToast("无法解析角色卡（缺少 chara/ccv3 数据）");
            return;
        }
        LoadAllCards();
        SelectCard(_cards.First(c => c.Id == parsed.Id), closeDrawers: true);
        ShowToast($"已导入角色卡: {parsed.Name}");
    }

    private void SelectCard(CharacterCard card, bool closeDrawers)
    {
        _currentCard = card;
        _settings.ActiveCardId = card.Id;
        SaveSettings();

        BgAvatarImage.Source = card.HasAvatar ? LoadThumb(card.FilePath, 420) : null;
        LoadChatForCard(card);
        RenderCardList();
        RenderCardDetail();
        RenderChat();
        UpdateStatusBar();
        if (closeDrawers) CloseAllDrawers();
    }

    private void RenderCardDetail()
    {
        CardDetailPanel.Children.Clear();
        if (_currentCard == null) return;
        var c = _currentCard;

        if (c.HasAvatar && LoadThumb(c.FilePath, 220) is { } bmp)
        {
            var img = new Border { Width = 120, Height = 154, CornerRadius = new CornerRadius(8), ClipToBounds = true, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 8) };
            img.Child = new Image { Source = bmp, Stretch = Stretch.UniformToFill };
            CardDetailPanel.Children.Add(img);
        }
        CardDetailPanel.Children.Add(new TextBlock { Text = c.Name, FontSize = 16, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 2) });
        CardDetailPanel.Children.Add(new TextBlock
        {
            Text = $"格式: {c.Spec} · 开场白: {c.GetAllGreetings().Count} · 卡内世界书: {(c.EmbeddedWorld?.Entries.Count ?? 0)} 条",
            FontSize = 11,
            Foreground = (Brush)FindResource("MutedText"),
            Margin = new Thickness(0, 0, 0, 10)
        });

        void AddSec(string title, string val)
        {
            CardDetailPanel.Children.Add(new TextBlock { Text = title, FontSize = 12, Foreground = (Brush)FindResource("AccentGold"), Margin = new Thickness(0, 6, 0, 4) });
            CardDetailPanel.Children.Add(new TextBox { Text = string.IsNullOrEmpty(val) ? "(空)" : val, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 150, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontSize = 12 });
        }
        AddSec("角色描述 (Description)", c.Description);
        AddSec("性格 (Personality)", c.Personality);
        AddSec("场景 (Scenario)", c.Scenario);
        AddSec("作者注释 (Creator Notes)", c.CreatorNotes);

        TxtCardSettingsPreview.Text = $"[{c.Name}]\n描述: {c.Description[..Math.Min(c.Description.Length, 300)]}\n卡内系统提示词: {(string.IsNullOrEmpty(c.SystemPrompt) ? "(无)" : c.SystemPrompt)}\n卡内后置指令: {(string.IsNullOrEmpty(c.PostHistoryInstructions) ? "(无)" : c.PostHistoryInstructions)}";
    }

    /* ---------------- World Info (世界书) ---------------- */
    private void LoadAllWorlds()
    {
        _worlds.Clear();
        var sources = new[] { ("local", _localWorldsDir, false), ("tavern", _tavernWorldsDir, true) };
        foreach (var (src, dir, ro) in sources)
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.GetFiles(dir, "*.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                var id = $"{src}:{System.IO.Path.GetFileName(file)}";
                var wb = WorldInfoEngine.LoadFile(file, id, ro);
                if (wb != null) _worlds.Add(wb);
            }
        }
        RenderWorldList();
    }

    private void OnWorldSearchChanged(object sender, TextChangedEventArgs e) => RenderWorldList();

    private void OnWorldOptChanged(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;
        _settings.UseEmbeddedWorld = ChkEmbeddedWorld.IsChecked == true;
        SaveSettings();
    }

    private void OnScanDepthChanged(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;
        if (int.TryParse(TxtScanDepth.Text, out int d) && d >= 1 && d <= 20)
        {
            _settings.ScanDepth = d;
            SaveSettings();
        }
    }

    private void RenderWorldList()
    {
        WorldListPanel.Children.Clear();
        string kw = (TxtWorldSearch.Text ?? "").Trim();
        var activeSet = new HashSet<string>(_settings.ActiveWorlds ?? new());
        foreach (var wb in _worlds)
        {
            if (!string.IsNullOrEmpty(kw) && wb.Name.IndexOf(kw, StringComparison.OrdinalIgnoreCase) < 0) continue;
            bool sel = _editingWorld?.Id == wb.Id;
            var row = new Border
            {
                Background = sel ? (Brush)FindResource("AccentGoldBg") : Brushes.Transparent,
                BorderBrush = sel ? (Brush)FindResource("AccentGold") : Brushes.Transparent,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 5, 6, 5),
                Margin = new Thickness(0, 0, 0, 3),
                Cursor = Cursors.Hand
            };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var cb = new CheckBox { IsChecked = activeSet.Contains(wb.Id), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
            var wbRef = wb;
            cb.Checked += (_, _) => { _settings.ActiveWorlds ??= new(); if (!_settings.ActiveWorlds.Contains(wbRef.Id)) _settings.ActiveWorlds.Add(wbRef.Id); SaveSettings(); ShowToast($"已启用世界书: {wbRef.Name}"); };
            cb.Unchecked += (_, _) => { _settings.ActiveWorlds?.Remove(wbRef.Id); SaveSettings(); ShowToast($"已关闭世界书: {wbRef.Name}"); };
            Grid.SetColumn(cb, 0);

            var nameTb = new TextBlock { Text = wb.Name, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            Grid.SetColumn(nameTb, 1);

            var cntTb = new TextBlock { Text = $"{wb.Entries.Count}条", FontSize = 11, Foreground = (Brush)FindResource("MutedText"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
            Grid.SetColumn(cntTb, 2);

            grid.Children.Add(cb);
            grid.Children.Add(nameTb);
            grid.Children.Add(cntTb);
            row.Child = grid;
            row.MouseLeftButtonUp += (_, _) => OpenWorldEditor(wbRef);
            WorldListPanel.Children.Add(row);
        }
    }

    private void OpenWorldEditor(WorldBook wb)
    {
        _editingWorld = wb;
        TxtEditWorldName.Text = wb.Name;
        LblWorldReadonly.Visibility = wb.ReadOnly ? Visibility.Visible : Visibility.Collapsed;
        RenderWorldList();
        RenderWorldEntries();
    }

    private void RenderWorldEntries()
    {
        WorldEntriesPanel.Children.Clear();
        if (_editingWorld == null) return;
        var list = _editingWorld.Entries;
        if (list.Count > 100)
        {
            WorldEntriesPanel.Children.Add(new TextBlock
            {
                Text = $"共 {list.Count} 条，界面仅显示前 100 条（触发引擎会扫描全部条目）。",
                FontSize = 11,
                Foreground = (Brush)FindResource("MutedText"),
                Margin = new Thickness(0, 0, 0, 6)
            });
        }
        foreach (var entry in list.Take(100))
        {
            var eRef = entry;
            var card = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0xB8, 0x0C, 0x0E, 0x12)),
                BorderBrush = (Brush)FindResource("BorderSoft"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(9),
                Margin = new Thickness(0, 0, 0, 8)
            };
            var sp = new StackPanel();

            // Row 1: Light dot + comment + delete
            var r1 = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            r1.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            r1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            r1.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var dot = new Ellipse
            {
                Width = 12,
                Height = 12,
                Margin = new Thickness(0, 0, 8, 0),
                Cursor = Cursors.Hand,
                Fill = eRef.Disable ? Brushes.Gray : (eRef.Constant ? new SolidColorBrush(Color.FromRgb(0x5D, 0xA9, 0xE9)) : new SolidColorBrush(Color.FromRgb(0x6E, 0xC2, 0x7C))),
                ToolTip = eRef.Disable ? "已禁用（点击切换）" : (eRef.Constant ? "蓝灯·常驻（点击切换）" : "绿灯·关键词触发（点击切换）")
            };
            dot.MouseLeftButtonUp += (_, _) =>
            {
                if (eRef.Disable) { eRef.Disable = false; eRef.Constant = false; }
                else if (!eRef.Constant) { eRef.Constant = true; }
                else { eRef.Disable = true; eRef.Constant = false; }
                RenderWorldEntries();
            };
            Grid.SetColumn(dot, 0);

            var tbComment = new TextBox { Text = eRef.Comment, Padding = new Thickness(6, 4, 6, 4), FontSize = 12 };
            tbComment.TextChanged += (_, _) => eRef.Comment = tbComment.Text;
            Grid.SetColumn(tbComment, 1);

            var btnDel = new Button { Style = (Style)FindResource("DarkBtn"), Content = "✕", Padding = new Thickness(7, 2, 7, 2), Margin = new Thickness(6, 0, 0, 0), Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x80, 0x80)) };
            btnDel.Click += (_, _) => { _editingWorld?.Entries.Remove(eRef); RenderWorldEntries(); };
            Grid.SetColumn(btnDel, 2);

            r1.Children.Add(dot); r1.Children.Add(tbComment); r1.Children.Add(btnDel);
            sp.Children.Add(r1);

            // Row 2: Keywords + Position + Order
            var r2 = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            r2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            r2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });
            r2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });

            var tbKeys = new TextBox { Text = string.Join(", ", eRef.Keys), Padding = new Thickness(6, 4, 6, 4), FontSize = 12, Margin = new Thickness(0, 0, 6, 0), ToolTip = "关键词（逗号分隔）" };
            tbKeys.TextChanged += (_, _) => eRef.Keys = tbKeys.Text.Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
            Grid.SetColumn(tbKeys, 0);

            var cmbPos = new ComboBox { Margin = new Thickness(0, 0, 6, 0), FontSize = 12 };
            cmbPos.Items.Add("角色前"); cmbPos.Items.Add("角色后"); cmbPos.Items.Add("深度@D");
            cmbPos.SelectedIndex = eRef.Position == 1 ? 1 : (eRef.Position == 4 ? 2 : 0);
            cmbPos.SelectionChanged += (_, _) => eRef.Position = cmbPos.SelectedIndex switch { 1 => 1, 2 => 4, _ => 0 };
            Grid.SetColumn(cmbPos, 1);

            var tbOrder = new TextBox { Text = eRef.Order.ToString(), Padding = new Thickness(6, 4, 6, 4), FontSize = 12, ToolTip = "顺序(Order)" };
            tbOrder.TextChanged += (_, _) => { if (int.TryParse(tbOrder.Text, out int o)) eRef.Order = o; };
            Grid.SetColumn(tbOrder, 2);

            r2.Children.Add(tbKeys); r2.Children.Add(cmbPos); r2.Children.Add(tbOrder);
            sp.Children.Add(r2);

            var tbContent = new TextBox { Text = eRef.Content, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 64, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontSize = 12 };
            tbContent.TextChanged += (_, _) => eRef.Content = tbContent.Text;
            sp.Children.Add(tbContent);

            card.Child = sp;
            WorldEntriesPanel.Children.Add(card);
        }
    }

    private void OnNewWorldClick(object sender, RoutedEventArgs e)
    {
        OpenWorldEditor(new WorldBook { Id = "", Name = "新世界书", ReadOnly = false, Entries = new() });
    }

    private void OnAddWorldEntryClick(object sender, RoutedEventArgs e)
    {
        if (_editingWorld == null) OpenWorldEditor(new WorldBook { Name = "新世界书" });
        _editingWorld!.Entries.Insert(0, new WorldEntry { Comment = "新条目", Order = 100 });
        RenderWorldEntries();
    }

    private void OnSaveWorldClick(object sender, RoutedEventArgs e)
    {
        if (_editingWorld == null) return;
        string rawName = string.IsNullOrWhiteSpace(TxtEditWorldName.Text) ? "新世界书" : TxtEditWorldName.Text.Trim();
        string safeName = Regex.Replace(rawName, @"[\\/:*?""<>|]+", "_");
        string dest = System.IO.Path.Combine(_localWorldsDir, $"{safeName}.json");
        WorldInfoEngine.SaveFile(dest, _editingWorld);
        LoadAllWorlds();
        var saved = _worlds.FirstOrDefault(w => w.Id == $"local:{safeName}.json");
        if (saved != null) OpenWorldEditor(saved);
        ShowToast($"已保存世界书: {safeName}");
    }

    private void OnImportWorldClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "世界书 JSON (*.json)|*.json", Title = "导入世界书" };
        if (dlg.ShowDialog() != true) return;
        EnsureDirs();
        string dest = System.IO.Path.Combine(_localWorldsDir, System.IO.Path.GetFileName(dlg.FileName));
        File.Copy(dlg.FileName, dest, overwrite: true);
        LoadAllWorlds();
        var wb = _worlds.FirstOrDefault(w => w.Id == $"local:{System.IO.Path.GetFileName(dest)}");
        if (wb != null) OpenWorldEditor(wb);
        ShowToast($"已导入世界书: {System.IO.Path.GetFileNameWithoutExtension(dest)}");
    }

    private void RenderTriggeredWorld(List<TriggeredWorldItem> items)
    {
        LblTriggeredTitle.Text = $"本轮已触发条目 ({items.Count})";
        TriggeredWorldPanel.Children.Clear();
        if (items.Count == 0)
        {
            TriggeredWorldPanel.Children.Add(new TextBlock { Text = "暂无触发条目", FontSize = 11, Foreground = (Brush)FindResource("MutedText") });
            return;
        }
        foreach (var t in items)
        {
            var pill = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0x28, 0x5D, 0xA9, 0xE9)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x66, 0x5D, 0xA9, 0xE9)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 2, 6, 2),
                Margin = new Thickness(0, 0, 0, 3)
            };
            pill.Child = new TextBlock { Text = $"[{t.Book}] {t.Comment} ({t.Reason})", FontSize = 11, Foreground = (Brush)FindResource("MainText"), TextWrapping = TextWrapping.Wrap };
            TriggeredWorldPanel.Children.Add(pill);
        }
    }

    /* ---------------- Chat Persistence & Rendering ---------------- */
    private string ChatPathForCard(string cardId)
    {
        string safe = Regex.Replace(cardId.Replace(":", "__"), @"[\\/:*?""<>|]+", "_");
        return System.IO.Path.Combine(_chatsDir, $"{safe}.json");
    }

    private void LoadChatForCard(CharacterCard card)
    {
        string path = ChatPathForCard(card.Id);
        ChatSession? loaded = null;
        if (File.Exists(path))
        {
            try { loaded = JsonSerializer.Deserialize<ChatSession>(File.ReadAllText(path)); } catch { }
        }
        _chat = loaded ?? new ChatSession { CardId = card.Id, GreetingIndex = 0, Messages = new(), StoryState = new StoryState() };
        _chat.StoryState ??= new StoryState();
        var greetings = card.GetAllGreetings();
        if (_chat.Messages.Count == 0 && greetings.Count > 0)
        {
            _chat.GreetingIndex = 0;
            _chat.Messages.Add(new ChatMessage { Role = "assistant", Content = greetings[0] });
            SaveChat();
        }
        LoadStatePanelFromChat();
    }

    private bool _isLoadingStateUi = false;

    private void LoadStatePanelFromChat()
    {
        _isLoadingStateUi = true;
        var st = _chat.StoryState ??= new StoryState();
        ChkInjectState.IsChecked = st.InjectEnabled;
        TxtStateChars.Text = st.Characters;
        TxtStateProgress.Text = st.Progress;
        TxtStateBody.Text = st.Body;
        TxtStateClothing.Text = st.Clothing;
        TxtStateRelations.Text = st.Relations;
        TxtStateSpecial.Text = st.Special;
        _isLoadingStateUi = false;
        UpdateStateToggleVisual();
    }

    private void UpdateStateToggleVisual()
    {
        bool open = StateTrackerPanel.Visibility == Visibility.Visible;
        bool active = _chat.StoryState != null && _chat.StoryState.InjectEnabled && _chat.StoryState.HasAnyContent();
        BtnStateToggle.Background = open ? (Brush)FindResource("AccentGoldBg") : (active ? new SolidColorBrush(Color.FromArgb(0x28, 0x6E, 0xC2, 0x7C)) : new SolidColorBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF)));
        BtnStateToggle.BorderBrush = open ? (Brush)FindResource("AccentGold") : (active ? new SolidColorBrush(Color.FromRgb(0x6E, 0xC2, 0x7C)) : (Brush)FindResource("BorderSoft"));
    }

    private void OnToggleStatePanelClick(object sender, RoutedEventArgs e)
    {
        StateTrackerPanel.Visibility = StateTrackerPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        UpdateStateToggleVisual();
    }

    private void OnStateFieldChanged(object sender, RoutedEventArgs e)
    {
        if (_isLoadingStateUi || _currentCard == null) return;
        var st = _chat.StoryState ??= new StoryState();
        st.InjectEnabled = ChkInjectState.IsChecked == true;
        st.Characters = TxtStateChars.Text;
        st.Progress = TxtStateProgress.Text;
        st.Body = TxtStateBody.Text;
        st.Clothing = TxtStateClothing.Text;
        st.Relations = TxtStateRelations.Text;
        st.Special = TxtStateSpecial.Text;
        SaveChat();
        UpdateStateToggleVisual();
    }

    private void OnClearStateClick(object sender, RoutedEventArgs e)
    {
        _chat.StoryState = new StoryState { InjectEnabled = ChkInjectState.IsChecked == true };
        LoadStatePanelFromChat();
        SaveChat();
        ShowToast("已清空当前角色状态栏");
    }

    private async void OnAdvancePlotClick(object sender, RoutedEventArgs e)
    {
        if (_currentCard == null || _streaming) return;
        StateTrackerPanel.Visibility = Visibility.Collapsed;
        UpdateStateToggleVisual();
        _chat.Messages.Add(new ChatMessage
        {
            Role = "user",
            Content = "[剧情推进] 请承接当前状态、衣着、身体条件与人物关系，自然推进剧情进入下一幕，细致描写角色动作、神态、心理与互动。"
        });
        SaveChat();
        RenderChat();
        await GenerateReplyAsync();
    }

    private async void OnAutoExtractStateClick(object sender, RoutedEventArgs e)
    {
        if (_currentCard == null) { ShowToast("请先选择角色卡"); return; }
        if (_chat.Messages.Count == 0) { ShowToast("当前还没有对话记录"); return; }

        BtnAutoState.IsEnabled = false;
        BtnAutoState.Content = "⏳ 提炼中...";
        try
        {
            var recent = _chat.Messages.Skip(Math.Max(0, _chat.Messages.Count - 10))
                .Select(m => $"{(m.Role == "user" ? _settings.UserName : _currentCard.Name)}: {m.Content}");
            string prevState = _chat.StoryState?.HasAnyContent() == true ? _chat.StoryState.FormatForPrompt() : "(暂无旧状态)";

            var reqMsgs = new List<ChatMessage>
            {
                new()
                {
                    Role = "system",
                    Content = "你是剧情状态记录员。请根据提供的旧状态和最近对话，客观准确地总结当前最新状态，且只输出纯 JSON（不要 markdown 代码块或多余解释），字段固定为：characters(角色情况与时间地点)、progress(剧情进度与事件)、body(身体条件与生理/体力状态)、clothing(当前衣着与穿脱/随身物品)、relations(人物关系与好感变化)、special(特殊部分/标记/约定/道具)。所有值用简洁中文字符串。"
                },
                new()
                {
                    Role = "user",
                    Content = $"【旧状态】\n{prevState}\n\n【最近对话】\n{string.Join("\n\n", recent)}"
                }
            };

            string raw = await _client.CompleteOnceAsync(_settings, reqMsgs, maxTokens: 700, temperature: 0.2);
            int s = raw.IndexOf('{');
            int end = raw.LastIndexOf('}');
            if (s < 0 || end <= s) throw new Exception("模型未返回有效 JSON");
            string jsonPart = raw[s..(end + 1)];
            using var doc = JsonDocument.Parse(jsonPart);
            var root = doc.RootElement;
            string Get(string k) => root.TryGetProperty(k, out var v) ? (v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString()) : "";

            var st = _chat.StoryState ??= new StoryState();
            if (!string.IsNullOrWhiteSpace(Get("characters"))) st.Characters = Get("characters");
            if (!string.IsNullOrWhiteSpace(Get("progress"))) st.Progress = Get("progress");
            if (!string.IsNullOrWhiteSpace(Get("body"))) st.Body = Get("body");
            if (!string.IsNullOrWhiteSpace(Get("clothing"))) st.Clothing = Get("clothing");
            if (!string.IsNullOrWhiteSpace(Get("relations"))) st.Relations = Get("relations");
            if (!string.IsNullOrWhiteSpace(Get("special"))) st.Special = Get("special");

            LoadStatePanelFromChat();
            SaveChat();
            ShowToast("已根据对话自动更新状态栏");
        }
        catch (Exception ex)
        {
            ShowToast($"提炼失败: {ex.Message}");
        }
        finally
        {
            BtnAutoState.IsEnabled = true;
            BtnAutoState.Content = "✨ AI提炼更新";
        }
    }

    private void SaveChat()
    {
        if (_currentCard == null) return;
        EnsureDirs();
        _chat.CardId = _currentCard.Id;
        var json = JsonSerializer.Serialize(_chat, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(ChatPathForCard(_currentCard.Id), json);
    }

    private TextBlock CreateFormattedTextBlock(string raw)
    {
        var tb = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 14.5,
            LineHeight = 24,
            Foreground = (Brush)FindResource("MainText"),
        };
        PopulateFormattedInlines(tb, raw);
        return tb;
    }

    private void PopulateFormattedInlines(TextBlock tb, string raw)
    {
        tb.Inlines.Clear();
        string cleaned = AiAssistEngine.StripThinkBlocks(raw, _settings.ShowThink, _streaming);
        string text = CardParser.ReplaceMacros(cleaned, _currentCard?.Name ?? "Assistant", _settings.UserName);
        var quoteBrush = (Brush)FindResource("QuoteText");
        var italicBrush = (Brush)FindResource("MutedText");

        // Highlight “...” / 「...」 / "..." in warm gold and *...* in italic grey
        var pattern = new Regex(@"([“「][^”」\r\n]+[”」]|""[^""\r\n]+""|\*[^*\r\n]+\*)");
        int last = 0;
        foreach (Match m in pattern.Matches(text))
        {
            if (m.Index > last) tb.Inlines.Add(new Run(text[last..m.Index]));
            string seg = m.Value;
            if (seg.StartsWith('*') && seg.EndsWith('*'))
                tb.Inlines.Add(new Run(seg) { Foreground = italicBrush, FontStyle = FontStyles.Italic });
            else
                tb.Inlines.Add(new Run(seg) { Foreground = quoteBrush });
            last = m.Index + m.Length;
        }
        if (last < text.Length) tb.Inlines.Add(new Run(text[last..]));
    }

    private void RenderChat()
    {
        ChatMessagesPanel.Children.Clear();
        if (_currentCard == null)
        {
            ChatMessagesPanel.Children.Add(new TextBlock
            {
                Text = "小酒馆 · Mini-Tavern\n点击顶部「读卡」选择或导入角色卡开始对话",
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(0, 180, 0, 0),
                FontSize = 16,
                Foreground = (Brush)FindResource("QuoteText")
            });
            return;
        }

        var greetings = _currentCard.GetAllGreetings();
        var charBmp = _currentCard.HasAvatar ? LoadThumb(_currentCard.FilePath, 100) : null;

        for (int i = 0; i < _chat.Messages.Count; i++)
        {
            int idx = i;
            var msg = _chat.Messages[i];
            bool isUser = msg.Role == "user";

            var row = new Border
            {
                Padding = new Thickness(10, 12, 10, 12),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x12, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(0, 0, 0, 1),
            };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(60) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            // Circular Avatar
            if (!isUser && charBmp != null)
            {
                var av = new Ellipse
                {
                    Width = 48,
                    Height = 48,
                    VerticalAlignment = VerticalAlignment.Top,
                    Stroke = (Brush)FindResource("BorderDark"),
                    StrokeThickness = 1,
                    Fill = new ImageBrush(charBmp) { Stretch = Stretch.UniformToFill }
                };
                Grid.SetColumn(av, 0);
                grid.Children.Add(av);
            }
            else
            {
                string initial = (isUser ? _settings.UserName : _currentCard.Name);
                initial = string.IsNullOrEmpty(initial) ? "?" : initial[..1].ToUpperInvariant();
                var av = new Border
                {
                    Width = 48,
                    Height = 48,
                    CornerRadius = new CornerRadius(24),
                    VerticalAlignment = VerticalAlignment.Top,
                    Background = new SolidColorBrush(Color.FromRgb(0x2B, 0x31, 0x3C)),
                    BorderBrush = (Brush)FindResource("BorderDark"),
                    BorderThickness = new Thickness(1),
                    Child = new TextBlock { Text = initial, FontWeight = FontWeights.Bold, FontSize = 17, Foreground = (Brush)FindResource("QuoteText"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
                };
                Grid.SetColumn(av, 0);
                grid.Children.Add(av);
            }

            var contentStack = new StackPanel();
            var header = new Grid { Margin = new Thickness(0, 0, 0, 4) };
            var nameSp = new StackPanel { Orientation = Orientation.Horizontal };
            nameSp.Children.Add(new TextBlock
            {
                Text = isUser ? _settings.UserName : _currentCard.Name,
                FontWeight = FontWeights.Bold,
                FontSize = 14,
                Foreground = isUser ? new SolidColorBrush(Color.FromRgb(0x9F, 0xC5, 0xE8)) : new SolidColorBrush(Color.FromRgb(0xE8, 0xE6, 0xDC))
            });
            nameSp.Children.Add(new TextBlock { Text = $"  #{idx}", FontSize = 11, Foreground = (Brush)FindResource("MutedText"), VerticalAlignment = VerticalAlignment.Center });
            header.Children.Add(nameSp);

            var actSp = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var btnImg = new Button { Style = (Style)FindResource("DarkBtn"), Content = "🖼", Padding = new Thickness(6, 1, 6, 1), Margin = new Thickness(0, 0, 4, 0), ToolTip = "按本段剧情+状态出图" };
            var btnEdit = new Button { Style = (Style)FindResource("DarkBtn"), Content = "✎", Padding = new Thickness(6, 1, 6, 1), Margin = new Thickness(0, 0, 4, 0), ToolTip = "编辑" };
            var btnDel = new Button { Style = (Style)FindResource("DarkBtn"), Content = "🗑", Padding = new Thickness(6, 1, 6, 1), Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x80, 0x80)), ToolTip = "删除" };
            btnImg.Click += (_, _) => _ = GenerateImageForMessageAsync(idx);
            btnDel.Click += (_, _) => { _chat.Messages.RemoveAt(idx); SaveChat(); RenderChat(); };
            actSp.Children.Add(btnImg);
            actSp.Children.Add(btnEdit);
            actSp.Children.Add(btnDel);
            header.Children.Add(actSp);
            contentStack.Children.Add(header);

            var tb = CreateFormattedTextBlock(msg.Content);
            tb.Tag = idx;
            contentStack.Children.Add(tb);

            // Render inline generated images directly in chat!
            if (msg.Images != null && msg.Images.Count > 0)
            {
                var imgWrap = new WrapPanel { Margin = new Thickness(0, 8, 0, 2) };
                foreach (var imgPath in msg.Images)
                {
                    if (!File.Exists(imgPath)) continue;
                    var thumbBmp = LoadThumb(imgPath, 680);
                    if (thumbBmp == null) continue;
                    var imgBorder = new Border
                    {
                        CornerRadius = new CornerRadius(8),
                        BorderBrush = (Brush)FindResource("BorderSoft"),
                        BorderThickness = new Thickness(1),
                        ClipToBounds = true,
                        Margin = new Thickness(0, 0, 8, 8),
                        MaxWidth = 540,
                        Cursor = Cursors.Hand,
                        ToolTip = "点击查看大图 · " + System.IO.Path.GetFileName(imgPath)
                    };
                    var imgCtrl = new Image { Source = thumbBmp, Stretch = Stretch.Uniform, MaxHeight = 420 };
                    imgBorder.Child = imgCtrl;
                    string pathCapture = imgPath;
                    imgBorder.MouseLeftButtonUp += (_, _) => OpenImageLightbox(pathCapture);
                    imgWrap.Children.Add(imgBorder);
                }
                if (imgWrap.Children.Count > 0) contentStack.Children.Add(imgWrap);
            }

            btnEdit.Click += (_, _) =>
            {
                contentStack.Children.Remove(tb);
                var editTa = new TextBox { Text = msg.Content, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 80, Margin = new Thickness(0, 4, 0, 6) };
                var editBtns = new StackPanel { Orientation = Orientation.Horizontal };
                var okBtn = new Button { Style = (Style)FindResource("GoldBtn"), Content = "保存", Margin = new Thickness(0, 0, 6, 0) };
                var cancelBtn = new Button { Style = (Style)FindResource("DarkBtn"), Content = "取消" };
                okBtn.Click += (_, _) => { _chat.Messages[idx].Content = editTa.Text; SaveChat(); RenderChat(); };
                cancelBtn.Click += (_, _) => RenderChat();
                editBtns.Children.Add(okBtn); editBtns.Children.Add(cancelBtn);
                contentStack.Children.Add(editTa);
                contentStack.Children.Add(editBtns);
            };

            // Alternate greeting switcher on message #0
            if (idx == 0 && !isUser && greetings.Count > 1 && _chat.Messages.Count == 1)
            {
                var swipeBar = new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(0x55, 0x00, 0x00, 0x00)),
                    BorderBrush = (Brush)FindResource("BorderSoft"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(12),
                    Padding = new Thickness(8, 2, 8, 2),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Margin = new Thickness(0, 8, 0, 0)
                };
                var swSp = new StackPanel { Orientation = Orientation.Horizontal };
                var prevBtn = new Button { Style = (Style)FindResource("TopTabBtn"), Content = "◀", Padding = new Thickness(5, 0, 5, 0), Margin = new Thickness(0) };
                var lblSw = new TextBlock { Text = $" 开场白 {_chat.GreetingIndex + 1} / {greetings.Count} ", VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Foreground = (Brush)FindResource("MutedText") };
                var nextBtn = new Button { Style = (Style)FindResource("TopTabBtn"), Content = "▶", Padding = new Thickness(5, 0, 5, 0), Margin = new Thickness(0) };
                prevBtn.Click += (_, _) => { _chat.GreetingIndex = (_chat.GreetingIndex - 1 + greetings.Count) % greetings.Count; _chat.Messages[0].Content = greetings[_chat.GreetingIndex]; SaveChat(); RenderChat(); };
                nextBtn.Click += (_, _) => { _chat.GreetingIndex = (_chat.GreetingIndex + 1) % greetings.Count; _chat.Messages[0].Content = greetings[_chat.GreetingIndex]; SaveChat(); RenderChat(); };
                swSp.Children.Add(prevBtn); swSp.Children.Add(lblSw); swSp.Children.Add(nextBtn);
                swipeBar.Child = swSp;
                contentStack.Children.Add(swipeBar);
            }

            Grid.SetColumn(contentStack, 1);
            grid.Children.Add(contentStack);
            row.Child = grid;
            ChatMessagesPanel.Children.Add(row);
        }

        ChatScroll.ScrollToEnd();
    }

    /* ---------------- Sending & Streaming ---------------- */
    private void OnInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers != ModifierKeys.Shift)
        {
            e.Handled = true;
            _ = SendUserMessageAsync();
        }
    }

    private void OnSendOrStopClick(object sender, RoutedEventArgs e)
    {
        if (_streaming)
        {
            _streamCts?.Cancel();
            return;
        }
        _ = SendUserMessageAsync();
    }

    private async void OnRegenClick(object sender, RoutedEventArgs e)
    {
        if (_currentCard == null || _streaming) return;
        if (_chat.Messages.Count > 0 && _chat.Messages[^1].Role == "assistant")
            _chat.Messages.RemoveAt(_chat.Messages.Count - 1);
        await GenerateReplyAsync();
    }

    private async Task SendUserMessageAsync()
    {
        if (_currentCard == null) { ShowToast("请先在「读卡」选择一张角色卡"); OnTabClick(BtnTabCards, new RoutedEventArgs()); return; }
        if (_streaming) return;
        string txt = InputBox.Text.Trim();
        if (!string.IsNullOrEmpty(txt))
        {
            _chat.Messages.Add(new ChatMessage { Role = "user", Content = txt });
            InputBox.Clear();
            SaveChat();
            RenderChat();
        }
        await GenerateReplyAsync();
    }

    private async Task GenerateReplyAsync()
    {
        if (_currentCard == null || _streaming) return;
        _streaming = true;
        _streamCts = new CancellationTokenSource();
        BtnSend.Content = "■";

        var historySnapshot = _chat.Messages.ToList();
        var (promptMessages, wi, trimReport) = ChatClient.BuildPrompt(_settings, _currentCard, _worlds, historySnapshot, _chat.StoryState);
        RenderTriggeredWorld(wi.Triggered);
        LblContextGuard.Text = trimReport.WasTrimmed
            ? $"上下文护盾：已自动摘要防爆（{trimReport.OriginalTokens} → {trimReport.FinalTokens} / {trimReport.ContextLimit}）"
            : $"上下文护盾：正常（约 {trimReport.FinalTokens} / {trimReport.ContextLimit} tok）";

        var botMsg = new ChatMessage { Role = "assistant", Content = "" };
        _chat.Messages.Add(botMsg);
        RenderChat();

        // Find last TextBlock to update incrementally without rebuilding whole tree
        TextBlock? liveTb = null;
        if (ChatMessagesPanel.Children.Count > 0 &&
            ChatMessagesPanel.Children[^1] is Border b &&
            b.Child is Grid g &&
            g.Children.Count > 1 &&
            g.Children[1] is StackPanel sp &&
            sp.Children.Count > 1 &&
            sp.Children[1] is TextBlock tb)
        {
            liveTb = tb;
        }

        try
        {
            try
            {
                await _client.StreamChatAsync(_settings, promptMessages, tok =>
                {
                    botMsg.Content += tok;
                    Dispatcher.Invoke(() =>
                    {
                        if (liveTb != null) PopulateFormattedInlines(liveTb, botMsg.Content);
                        ChatScroll.ScrollToEnd();
                    });
                }, _streamCts.Token);
            }
            catch (Exception ex) when (ex.Message.Contains("8192") || ex.Message.Contains("context", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("maximum", StringComparison.OrdinalIgnoreCase))
            {
                // Seamless fallback: shrink context limit & auto-compact so user never sees 8192 overflow error
                int shrunk = Math.Max(4096, Math.Min(_settings.ContextLimit / 2, 6144));
                _settings.ContextLimit = shrunk;
                SaveSettings();
                var (retryPrompt, _, retryTrim) = ChatClient.BuildPrompt(_settings, _currentCard, _worlds, historySnapshot, _chat.StoryState);
                botMsg.Content = "";
                LblContextGuard.Text = $"上下文护盾：触发自动扩容裁剪防爆（已压缩至 {retryTrim.FinalTokens} / {shrunk} tok）";
                await _client.StreamChatAsync(_settings, retryPrompt, tok =>
                {
                    botMsg.Content += tok;
                    Dispatcher.Invoke(() =>
                    {
                        if (liveTb != null) PopulateFormattedInlines(liveTb, botMsg.Content);
                        ChatScroll.ScrollToEnd();
                    });
                }, _streamCts.Token);
            }

            if (_settings.AssistAutoGuard && !string.IsNullOrWhiteSpace(botMsg.Content))
            {
                var diag = AiAssistEngine.DiagnoseAndRepair(_settings, _chat.Messages);
                if (diag.HasIssue)
                {
                    SaveSettings();
                    LblTuneResult.Text = $"自动护航已预修下一轮：{string.Join("、", diag.Issues)}（也可点 ↻ 立即重写本条）";
                }
            }
        }
        catch (OperationCanceledException)
        {
            ShowToast("已停止生成");
        }
        catch (Exception ex)
        {
            botMsg.Content += $"\n[错误] {ex.Message}";
            if (liveTb != null) PopulateFormattedInlines(liveTb, botMsg.Content);
            ShowToast(ex.Message);
        }
        finally
        {
            _streaming = false;
            _streamCts?.Dispose();
            _streamCts = null;
            BtnSend.Content = "➤";
            SaveChat();
        }
    }

    /* ---------------- Chat Menu Actions ---------------- */
    private void OnChatMenuClick(object sender, RoutedEventArgs e)
    {
        if (BtnChatMenu.ContextMenu != null)
        {
            BtnChatMenu.ContextMenu.PlacementTarget = BtnChatMenu;
            BtnChatMenu.ContextMenu.IsOpen = true;
        }
    }

    private void OnNewChatClick(object sender, RoutedEventArgs e)
    {
        if (_currentCard == null) return;
        var greetings = _currentCard.GetAllGreetings();
        _chat = new ChatSession
        {
            CardId = _currentCard.Id,
            GreetingIndex = 0,
            Messages = greetings.Count > 0 ? new List<ChatMessage> { new() { Role = "assistant", Content = greetings[0] } } : new()
        };
        SaveChat();
        RenderChat();
        ShowToast("已开始新对话");
    }

    private void OnClearChatClick(object sender, RoutedEventArgs e)
    {
        if (_currentCard == null) return;
        _chat.Messages.Clear();
        SaveChat();
        RenderChat();
        ShowToast("已清空消息");
    }

    private void OnPreviewPromptClick(object sender, RoutedEventArgs e)
    {
        var (promptMessages, wi, trimReport) = ChatClient.BuildPrompt(_settings, _currentCard, _worlds, _chat.Messages, _chat.StoryState);
        RenderTriggeredWorld(wi.Triggered);
        string text = JsonSerializer.Serialize(new { context_guard = trimReport, triggered_world_info = wi.Triggered, messages = promptMessages }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        var win = new Window
        {
            Title = "完整 Prompt 预览",
            Width = 760,
            Height = 620,
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new SolidColorBrush(Color.FromRgb(0x17, 0x1B, 0x21)),
            Content = new TextBox
            {
                Text = text,
                IsReadOnly = true,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Background = new SolidColorBrush(Color.FromRgb(0x10, 0x12, 0x16)),
                Foreground = new SolidColorBrush(Color.FromRgb(0xCF, 0xCF, 0xC5)),
                FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"),
                FontSize = 12,
                Padding = new Thickness(12)
            }
        };
        win.ShowDialog();
    }

    /* ---------------- AI辅助 · 智能调参、自动通道 & 生图 ---------------- */
    private void OnAssistModeSelectClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string mode) return;
        _settings.AssistMode = mode;
        SaveSettings();
        ApplyAssistModeUi(mode);
        ShowToast(mode == "rescue_paid" ? "已切换至付费求救模式（1元/次 · 网页直连）" : "已切换至自连免费模式");
    }

    private void OnAssistGuardChanged(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;
        _settings.AssistAutoGuard = ChkAssistAutoGuard.IsChecked == true;
        SaveSettings();
    }

    private void OnShowThinkChanged(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;
        _settings.ShowThink = ChkShowThink.IsChecked == true;
        SaveSettings();
        RenderChat();
        ShowToast(_settings.ShowThink ? "已开启显示 <think> 思考过程" : "已隐藏 <think> 思考过程");
    }

    private async void OnBottomQuickImageClick(object sender, RoutedEventArgs e)
    {
        if (_currentCard == null) { ShowToast("请先在「读卡」选择一张角色卡"); return; }
        int lastBotIdx = _chat.Messages.FindLastIndex(m => m.Role == "assistant");
        if (lastBotIdx >= 0)
        {
            await GenerateImageForMessageAsync(lastBotIdx);
            return;
        }
        // Fallback: open AI辅助 drawer for quick prompt
        if (DrawerAssist.Visibility != Visibility.Visible) OnTabClick(BtnTabAssist, new RoutedEventArgs());
        ShowToast("暂无 AI 回复，请先对话或在高级区输入画面描述生图");
    }

    private async void OnRescueWakeUpClick(object sender, RoutedEventArgs e)
    {
        _settings.AssistMode = "rescue_paid";
        ApplyAssistModeUi("rescue_paid");
        SaveSettings();

        BtnRescueWakeUp.IsEnabled = false;
        BtnRescueWakeUp.Content = "⏳ 正在真唤醒 AI...";
        LblTuneResult.Text = "正在向本机 AI 代理与员工派单通道发起真唤醒求救...";
        try
        {
            string cardName = _currentCard?.Name ?? "未选角色";
            var wake = await AiAssistEngine.WakeUpAgentRescueAsync(_settings, cardName, "用户在 Mini-Tavern 点击了立即求救", _chat.Messages, _chat.StoryState);
            var ch = await AiAssistEngine.CallAutoChannelAsync(_settings, "tune", _chat.Messages, _chat.StoryState, AiAssistEngine.EstimateMessagesTokens(_chat.Messages));
            if (ch.Ok)
            {
                AiAssistEngine.ApplyChannelPatch(_settings, ch.Patch);
                _isLoadingUi = true;
                ApplySettingsToUi();
                _isLoadingUi = false;
                SaveSettings();
            }
            LblTuneResult.Text = wake.Summary + (ch.Ok ? $" · 通道({ch.Responder})已同步下发补丁" : "");
            ShowToast(wake.WokeUp ? "已真唤醒 AI 救场！" : "求救工单已派发");
        }
        catch (Exception ex)
        {
            LblTuneResult.Text = $"求救唤醒异常：{ex.Message}";
            ShowToast($"求救失败: {ex.Message}");
        }
        finally
        {
            BtnRescueWakeUp.IsEnabled = true;
            BtnRescueWakeUp.Content = "🆘 立即求救（真唤醒 AI 介入）";
        }
    }

    private async void OnSmartAutoTuneClick(object sender, RoutedEventArgs e)
    {
        BtnSmartTune.IsEnabled = false;
        BtnSmartTune.Content = "⏳ 智能适配中...";
        try
        {
            _settings.AssistChannelUrl = TxtAssistChannelUrl.Text.Trim();
            _settings.AssistChannelToken = TxtAssistChannelToken.Password.Trim();

            if (_settings.AssistMode == "rescue_paid")
            {
                var ch = await AiAssistEngine.CallAutoChannelAsync(_settings, "tune", _chat.Messages, _chat.StoryState, AiAssistEngine.EstimateMessagesTokens(_chat.Messages));
                if (!ch.Ok && ch.Error == "insufficient_points")
                {
                    LblTuneResult.Text = $"⚠ {ch.Advice}";
                    ShowToast("积分不足：请去论坛发帖/评论赚分或买分，或切换「自连免费模式」");
                    return;
                }
                if (ch.Ok)
                {
                    var profilePaid = await AiAssistEngine.DetectModelProfileAsync(_settings);
                    AiAssistEngine.ApplyProfileToSettings(_settings, profilePaid);
                    AiAssistEngine.ApplyChannelPatch(_settings, ch.Patch);
                    _isLoadingUi = true; ApplySettingsToUi(); _isLoadingUi = false; SaveSettings();
                    LblTuneResult.Text = $"✅ {ch.Advice}";
                    ShowToast($"付费求救已完成（已扣 {ch.Spent ?? 100} 分）");
                    return;
                }
                LblTuneResult.Text = $"⚠ {ch.Advice}";
                ShowToast(ch.Advice);
                return;
            }

            var profile = await AiAssistEngine.DetectModelProfileAsync(_settings);
            AiAssistEngine.ApplyProfileToSettings(_settings, profile);
            _isLoadingUi = true;
            ApplySettingsToUi();
            _isLoadingUi = false;
            SaveSettings();
            LblTuneResult.Text = $"✅ 已完成智能适配：{profile.DisplayName}（上下文护盾 {profile.ContextLimit}）";
            ShowToast("一键智能调参完成");
        }
        catch (Exception ex)
        {
            LblTuneResult.Text = $"智能调参异常：{ex.Message}";
        }
        finally
        {
            BtnSmartTune.IsEnabled = true;
            BtnSmartTune.Content = "⚡ 一键智能调参";
        }
    }

    private async void OnAutoDiagnoseTuneClick(object sender, RoutedEventArgs e)
    {
        var diag = AiAssistEngine.DiagnoseAndRepair(_settings, _chat.Messages);
        string extra = "";
        if (_settings.AssistMode == "rescue_paid")
        {
            var ch = await AiAssistEngine.CallAutoChannelAsync(_settings, "repair", _chat.Messages, _chat.StoryState, AiAssistEngine.EstimateMessagesTokens(_chat.Messages));
            if (ch.Ok)
            {
                AiAssistEngine.ApplyChannelPatch(_settings, ch.Patch);
                extra = $" · {ch.Responder}已介入修复";
            }
        }
        _isLoadingUi = true;
        ApplySettingsToUi();
        _isLoadingUi = false;
        SaveSettings();
        LblTuneResult.Text = $"🛠 {diag.ActionTaken}{extra}，点 ↻ 重生成即可生效。";
        ShowToast("诊断修复完成");
    }

    private async void OnPingAssistChannelClick(object sender, RoutedEventArgs e)
    {
        _settings.AssistChannelUrl = TxtAssistChannelUrl.Text.Trim();
        _settings.AssistChannelToken = TxtAssistChannelToken.Password.Trim();
        SaveSettings();
        LblTuneResult.Text = "正在检测自动通道连通性...";
        var res = await AiAssistEngine.CallAutoChannelAsync(_settings, "ping");
        LblTuneResult.Text = res.Ok
            ? $"✅ 自动通道已连通（响应方：{res.Responder}）· {res.Advice}"
            : $"❌ {res.Advice}";
        ShowToast(res.Ok ? "自动通道已连通" : "自动通道未连通");
    }

    private void OnRunEnvCheckClick(object sender, RoutedEventArgs e)
    {
        var rep = AiAssistEngine.RunEnvironmentCheck(_settings);
        _settings.EnvCheckDone = true;
        SaveSettings();
        _isLoadingUi = true;
        ApplySettingsToUi();
        _isLoadingUi = false;
        LblTuneResult.Text = rep.HumanSummary;
        if (rep.IsLowSpecOrMobile)
        {
            ShowLowSpecGuideDialog(rep);
        }
        else if (rep.MissingItems.Count > 0)
        {
            ShowMissingEnvGuideDialog(rep);
        }
        else
        {
            ShowToast("环境体检通过：显卡、模型与 ComfyUI 均已就绪");
        }
    }

    private void ShowLowSpecGuideDialog(AiAssistEngine.EnvCheckReport rep)
    {
        var pr = _settings.Pricing ?? new PricingConfig();
        var win = new Window
        {
            Title = "设备适配引导",
            Width = 460,
            Height = 250,
            Owner = IsLoaded ? this : null,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new SolidColorBrush(Color.FromRgb(0x17, 0x1B, 0x21)),
            Foreground = new SolidColorBrush(Color.FromRgb(0xCF, 0xCF, 0xC5)),
            ResizeMode = ResizeMode.NoResize
        };
        var sp = new StackPanel { Margin = new Thickness(18) };
        sp.Children.Add(new TextBlock { Text = "这台设备不太适合本机直接跑生图", FontSize = 15, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(0xF6, 0xDF, 0xA8)), Margin = new Thickness(0, 0, 0, 8) });
        sp.Children.Add(new TextBlock { Text = rep.HumanSummary, FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 16) });

        var row = new System.Windows.Controls.Primitives.UniformGrid { Columns = 3 };
        var b1 = new Button { Style = (Style)FindResource("GoldBtn"), Content = $"☁ 云端出图\n(预览{pr.CloudPreviewYuan:0.#}元/高清{pr.CloudHdYuan:0.#}元)", Margin = new Thickness(0, 0, 6, 0), Padding = new Thickness(6, 8, 6, 8) };
        var b2 = new Button { Style = (Style)FindResource("DarkBtn"), Content = "🖥 连台式\n(局域网出图)", Margin = new Thickness(3, 0, 3, 0), Padding = new Thickness(6, 8, 6, 8) };
        var b3 = new Button { Style = (Style)FindResource("DarkBtn"), Content = "💬 纯文字\n(免费畅聊)", Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(6, 8, 6, 8) };

        void Pick(string ch)
        {
            string msg = AiAssistEngine.ApplyLowSpecChoice(_settings, ch);
            SaveSettings();
            ApplySettingsToUi();
            LblTuneResult.Text = msg;
            ShowToast(msg);
            win.Close();
        }
        b1.Click += (_, _) => Pick("cloud_img");
        b2.Click += (_, _) => Pick("connect_desktop");
        b3.Click += (_, _) => Pick("text_only");
        row.Children.Add(b1); row.Children.Add(b2); row.Children.Add(b3);
        sp.Children.Add(row);
        win.Content = sp;
        win.ShowDialog();
    }

    private void ShowMissingEnvGuideDialog(AiAssistEngine.EnvCheckReport rep)
    {
        var pr = _settings.Pricing ?? new PricingConfig();
        var win = new Window
        {
            Title = "环境体检提示",
            Width = 480,
            Height = 250,
            Owner = IsLoaded ? this : null,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new SolidColorBrush(Color.FromRgb(0x17, 0x1B, 0x21)),
            Foreground = new SolidColorBrush(Color.FromRgb(0xCF, 0xCF, 0xC5)),
            ResizeMode = ResizeMode.NoResize
        };
        var sp = new StackPanel { Margin = new Thickness(18) };
        sp.Children.Add(new TextBlock { Text = "检测到本机还缺一点组件", FontSize = 15, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(0xF6, 0xDF, 0xA8)), Margin = new Thickness(0, 0, 0, 8) });
        sp.Children.Add(new TextBlock { Text = rep.HumanSummary, FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 16) });

        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var bFix = new Button { Style = (Style)FindResource("GoldBtn"), Content = $"网页库一键补齐 ({pr.EnvAutofixYuan:0.#}元/次)", Margin = new Thickness(0, 0, 8, 0) };
        var bCloud = new Button { Style = (Style)FindResource("DarkBtn"), Content = "改用云端出图", Margin = new Thickness(0, 0, 8, 0) };
        var bSkip = new Button { Style = (Style)FindResource("DarkBtn"), Content = "先这样" };
        bFix.Click += (_, _) => { _settings.AssistMode = "rescue_paid"; SaveSettings(); ApplyAssistModeUi("rescue_paid"); ShowToast("已接入网页库一键补齐通道"); win.Close(); };
        bCloud.Click += (_, _) => { string msg = AiAssistEngine.ApplyLowSpecChoice(_settings, "cloud_img"); SaveSettings(); ApplySettingsToUi(); ShowToast(msg); win.Close(); };
        bSkip.Click += (_, _) => win.Close();
        row.Children.Add(bFix); row.Children.Add(bCloud); row.Children.Add(bSkip);
        sp.Children.Add(row);
        win.Content = sp;
        win.ShowDialog();
    }

    private void OnImgProviderSwitch(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string p) ApplyImgProviderUi(p);
    }

    private void OnComfyPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string url) { TxtComfyUrl.Text = url; _ = TestComfyAsync(); }
    }

    private async void OnTestComfyClick(object sender, RoutedEventArgs e) => await TestComfyAsync();

    private async Task TestComfyAsync()
    {
        string url = TxtComfyUrl.Text.Trim();
        LblImgStatus.Text = $"正在检测 {url} ...";
        var (ok, info) = await _imgClient.TestComfyAsync(url);
        LblImgStatus.Text = ok ? $"✅ ComfyUI 已连接：{info}" : $"❌ 未检测到 ComfyUI：{info}";
        ShowToast(ok ? $"ComfyUI 在线 ({info})" : "ComfyUI 未连接");
    }

    private async void OnStartComfyClick(object sender, RoutedEventArgs e)
    {
        string url = (TxtComfyUrl.Text ?? "http://127.0.0.1:8188").Trim();
        var (alreadyOk, info) = await _imgClient.TestComfyAsync(url);
        if (alreadyOk) { LblImgStatus.Text = $"✅ ComfyUI 已在线：{info}"; ShowToast("ComfyUI 已在线"); return; }

        string py = System.IO.Path.Combine(AppContext.BaseDirectory, "ComfyUI", ".venv", "Scripts", "python.exe");
        string mainPy = System.IO.Path.Combine(AppContext.BaseDirectory, "ComfyUI", "main.py");
        if (!File.Exists(py) || !File.Exists(mainPy)) { ShowToast("未找到本机 ComfyUI 程序"); return; }

        BtnStartComfy.IsEnabled = false;
        BtnStartComfy.Content = "⏳ 启动中 (0s)...";
        LblImgStatus.Text = "正在 GPU1 启动 ComfyUI (127.0.0.1:8188)...";
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = py,
                Arguments = $"\"{mainPy}\" --cuda-device 1 --listen 127.0.0.1 --port 8188",
                WorkingDirectory = System.IO.Path.GetDirectoryName(mainPy)!,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            System.Diagnostics.Process.Start(psi);

            for (int i = 1; i <= 30; i++)
            {
                await Task.Delay(2000);
                BtnStartComfy.Content = $"⏳ 启动中 ({i * 2}s)...";
                var (ok, dev) = await _imgClient.TestComfyAsync(url);
                if (ok)
                {
                    LblImgStatus.Text = $"✅ ComfyUI 已就绪（耗时 {i * 2}s）：{dev}";
                    ShowToast("ComfyUI (GPU1) 已上线");
                    return;
                }
            }
            LblImgStatus.Text = "ComfyUI 仍在启动中，请稍后点「检测 ComfyUI」";
        }
        catch (Exception ex)
        {
            LblImgStatus.Text = $"❌ 启动失败：{ex.Message}";
            ShowToast($"启动 ComfyUI 失败: {ex.Message}");
        }
        finally
        {
            BtnStartComfy.IsEnabled = true;
            BtnStartComfy.Content = "▶ 启动 ComfyUI (GPU1)";
        }
    }

    private async void OnStopComfyClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -Command \"Get-NetTCPConnection -LocalPort 8188 -State Listen -ErrorAction SilentlyContinue | ForEach-Object { Stop-Process -Id $_.OwningProcess -Force }\"",
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            var p = System.Diagnostics.Process.Start(psi);
            if (p != null) await p.WaitForExitAsync();
            await Task.Delay(500);
            LblImgStatus.Text = "■ 已停止 ComfyUI (8188) 并释放 GPU1 显存。";
            ShowToast("已停止 ComfyUI");
        }
        catch (Exception ex) { ShowToast($"停止失败: {ex.Message}"); }
    }

    private void OnBrowseWorkflowClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "ComfyUI API JSON (*.json)|*.json", Title = "选择 ComfyUI API 格式工作流" };
        if (dlg.ShowDialog() == true) TxtWorkflowPath.Text = dlg.FileName;
    }

    private void OnApplySingleGpuSplitClick(object sender, RoutedEventArgs e)
    {
        TxtKoboldCuda.Text = "0";
        TxtKoboldLayers.Text = "26";
        _settings.KoboldCuda = "0";
        _settings.KoboldGpuLayers = 26;
        SaveSettings();
        ShowToast("已将本地大模型设为 GPU0 / 26层（重启本地模型生效，GPU1 将完全留给 ComfyUI）");
    }

    private void OnSaveAssistClick(object sender, RoutedEventArgs e)
    {
        _settings.AssistChannelUrl = TxtAssistChannelUrl.Text.Trim();
        _settings.AssistChannelToken = TxtAssistChannelToken.Password.Trim();
        _settings.AssistAutoGuard = ChkAssistAutoGuard.IsChecked == true;
        _settings.ImgProvider = PanelImgWeb.Visibility == Visibility.Visible ? "webapi" : "comfy";
        _settings.ComfyUrl = TxtComfyUrl.Text.Trim();
        _settings.ComfyHighRes = ChkComfyHighRes.IsChecked == true;
        _settings.ComfyWorkflowPath = TxtWorkflowPath.Text.Trim();
        _settings.ImgPromptPrefix = TxtImgPrefix.Text.Trim();
        _settings.ImgNegativePrompt = TxtImgNegative.Text.Trim();
        _settings.ImgWebApiUrl = TxtImgWebUrl.Text.Trim();
        _settings.ImgWebApiKey = TxtImgWebKey.Password.Trim();
        _settings.ImgWebApiModel = TxtImgWebModel.Text.Trim();
        SaveSettings();
        ShowToast(_settings.ImgProvider == "comfy" ? $"已保存 ComfyUI 设置 ({_settings.ComfyUrl})" : "已保存网页生图 API 设置");
    }

    private void OpenImageLightbox(string path)
    {
        var bmp = LoadThumb(path, 1600);
        if (bmp == null) return;
        var win = new Window
        {
            Title = System.IO.Path.GetFileName(path),
            Width = 960,
            Height = 720,
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new SolidColorBrush(Color.FromRgb(0x0E, 0x10, 0x14)),
            Content = new Image { Source = bmp, Stretch = Stretch.Uniform, Margin = new Thickness(12) }
        };
        win.ShowDialog();
    }

    private async Task<string> RunImageGenerationAsync(string prompt, bool highRes)
    {
        EnsureDirs();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        if (_settings.ImgProvider == "webapi")
            return await _imgClient.GenerateWebApiAsync(_settings, prompt, highRes, _imagesDir, msg => Dispatcher.Invoke(() => LblImgStatus.Text = msg), cts.Token);
        return await _imgClient.GenerateComfyAsync(_settings, prompt, highRes, _imagesDir, msg => Dispatcher.Invoke(() => LblImgStatus.Text = msg), cts.Token);
    }

    private async void OnQuickGenImageClick(object sender, RoutedEventArgs e)
    {
        string prompt = TxtQuickImgPrompt.Text.Trim();
        if (string.IsNullOrEmpty(prompt)) { ShowToast("请先输入画面描述"); return; }
        OnSaveAssistClick(sender, e);
        BtnQuickGenImg.IsEnabled = false;
        BtnQuickGenImg.Content = "⏳ 出图中...";
        try
        {
            string imgPath = await RunImageGenerationAsync(prompt, _settings.ComfyHighRes);
            if (_currentCard != null)
            {
                _chat.Messages.Add(new ChatMessage
                {
                    Role = "assistant",
                    Content = $"[配图] {prompt}",
                    Images = new List<string> { imgPath }
                });
                SaveChat();
                RenderChat();
            }
            LblImgStatus.Text = $"✅ 成图完成：{System.IO.Path.GetFileName(imgPath)}";
            ShowToast("成图完成，已显示在对话中");
            CloseAllDrawers();
        }
        catch (Exception ex)
        {
            LblImgStatus.Text = $"❌ 出图失败：{ex.Message}";
            ShowToast($"出图失败: {ex.Message}");
        }
        finally
        {
            BtnQuickGenImg.IsEnabled = true;
            BtnQuickGenImg.Content = "🎨 立即生图并显示在对话中";
        }
    }

    private async Task GenerateImageForMessageAsync(int msgIndex)
    {
        if (_currentCard == null || msgIndex < 0 || msgIndex >= _chat.Messages.Count) return;
        var msg = _chat.Messages[msgIndex];
        ShowToast("正在根据剧情与状态提炼英文画面提示词...");

        string suggestedPrompt = msg.Content;
        try
        {
            string stateTxt = _chat.StoryState?.HasAnyContent() == true ? _chat.StoryState.FormatForPrompt() : "";
            var req = new List<ChatMessage>
            {
                new()
                {
                    Role = "system",
                    Content = "Convert the roleplay scene into a single concise English image-generation prompt (comma-separated tags/phrases: subject appearance, expression, pose, clothing, lighting, camera shot, setting). Output ONLY the English prompt text, no explanations."
                },
                new()
                {
                    Role = "user",
                    Content = $"Character: {_currentCard.Name}\nDescription: {_currentCard.Description[..Math.Min(_currentCard.Description.Length, 400)]}\n{stateTxt}\n\nScene:\n{msg.Content}"
                }
            };
            string res = (await _client.CompleteOnceAsync(_settings, req, maxTokens: 220, temperature: 0.4)).Trim();
            if (!string.IsNullOrWhiteSpace(res)) suggestedPrompt = res;
        }
        catch { /* fallback to original text if LLM offline */ }

        // Confirm / Edit prompt dialog before burning GPU
        string? finalPrompt = null;
        bool useHighRes = _settings.ComfyHighRes;
        var dlg = new Window
        {
            Title = "确认出图提示词",
            Width = 560,
            Height = 320,
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new SolidColorBrush(Color.FromRgb(0x17, 0x1B, 0x21)),
            Foreground = new SolidColorBrush(Color.FromRgb(0xCF, 0xCF, 0xC5))
        };
        var sp = new StackPanel { Margin = new Thickness(14) };
        sp.Children.Add(new TextBlock { Text = "画面提示词（可修改，确认后提交生图并在本条消息下方显示）：", FontSize = 12, Margin = new Thickness(0, 0, 0, 6) });
        var ta = new TextBox { Text = suggestedPrompt, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 150, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        sp.Children.Add(ta);
        var chkHd = new CheckBox { Content = "高清档（1216×832 · 8步；不勾为快速 4步）", IsChecked = useHighRes, Foreground = new SolidColorBrush(Color.FromRgb(0xCF, 0xCF, 0xC5)), Margin = new Thickness(0, 8, 0, 10) };
        sp.Children.Add(chkHd);
        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var btnCancel = new Button { Style = (Style)FindResource("DarkBtn"), Content = "取消", Margin = new Thickness(0, 0, 8, 0) };
        var btnGo = new Button { Style = (Style)FindResource("GoldBtn"), Content = "🎨 开始出图" };
        btnCancel.Click += (_, _) => dlg.Close();
        btnGo.Click += (_, _) => { finalPrompt = ta.Text.Trim(); useHighRes = chkHd.IsChecked == true; dlg.Close(); };
        btnRow.Children.Add(btnCancel);
        btnRow.Children.Add(btnGo);
        sp.Children.Add(btnRow);
        dlg.Content = sp;
        dlg.ShowDialog();

        if (string.IsNullOrWhiteSpace(finalPrompt)) return;
        ShowToast("正在提交生图，请稍候...");
        try
        {
            string imgPath = await RunImageGenerationAsync(finalPrompt, useHighRes);
            msg.Images ??= new List<string>();
            msg.Images.Add(imgPath);
            SaveChat();
            RenderChat();
            ShowToast("成图完成，已显示在对话中");
        }
        catch (Exception ex)
        {
            ShowToast($"出图失败: {ex.Message}");
        }
    }
}

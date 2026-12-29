using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Microsoft.Win32;

namespace ScrcpyGui;

public partial class MainWindow : Window
{
    private const string DefaultChoice = "(기본)";
    private readonly Dictionary<string, OptionDefinition> _definitions;
    private readonly Dictionary<string, FrameworkElement> _controls = new(StringComparer.Ordinal);
    private readonly HashSet<string> _onlineDeviceIds = new(StringComparer.Ordinal);
    private readonly string _dataDirectory;
    private JsonObject _config;
    private JsonObject _presets;
    private bool _updating;
    private bool _initialized;
    private bool _refreshing;
    private bool _automaticSelection = true;
    private string? _selectedDeviceId;
    private string? _scrcpyPath;
    private string? _adbPath;
    private readonly RemoteControls _remoteControls;
    private readonly bool _backgroundServices;
    private string _persistenceError = "";
    private string _persistenceErrorPath = "";
    private readonly HashSet<string> _writeProtectedPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _settingsProblems = [];
    private CancellationTokenSource? _connectionCancellation;
    private readonly ExclusiveRun _portScan = new();
    private DateTime _autoScanPausedUntil;
    private bool _pairing;
    private readonly CancellationTokenSource _lifetime = new();
    private Process? _sessionProcess;
    private string? _selectedPresetName;

    public MainWindow() : this(null, true) { }
    internal MainWindow(string? dataDirectory, bool backgroundServices)
    {
        _backgroundServices = backgroundServices;
        InitializeComponent();
        FitToWorkArea();
        _dataDirectory = dataDirectory ?? ResolveDataDirectory();
        _definitions = Definitions().ToDictionary(item => item.Key, StringComparer.Ordinal);
        _config = LoadObject(ConfigPath);
        _presets = LoadObject(PresetPath);
        if (_presets.Count == 0)
        {
            _presets = DefaultPresets();
            SaveObject(PresetPath, _presets);
        }

        BuildOptionTabs();
        _remoteControls = new RemoteControls(this, _dataDirectory, () =>
        {
            NavigationList.SelectedItem = NavigationList.Items.OfType<ListBoxItem>().First(i => Equals(i.Tag, "조작판"));
        });
        OptionTabs.Items.Add(new TabItem { Header = "조작판", Content = _remoteControls.Page });
        RestoreLastValues();
        ReloadPresetList(_selectedPresetName);
        ResolveExecutables();
        InitializeBlinkLinkSetup();
        InitializePhoneNotifications();
        NavigationList.SelectedIndex = 0;
        OptionTabs.SelectedIndex = 0;
        UpdatePreview();
        _initialized = true;
        Loaded += async (_, _) =>
        {
            UpdatePreview();
            if (_backgroundServices) _ = WatchMicSessionsAsync();
            if (_backgroundServices && _settingsProblems.Count > 0)
                MessageBox.Show(this, string.Join("\n\n", _settingsProblems), "설정 파일", MessageBoxButton.OK, MessageBoxImage.Warning);
            await LoadClientAudioSourcesAsync();
            if (!_backgroundServices) return;
            await _remoteControls.Refresh();
            if (_remoteControls.HasSelectedTarget)
            {
                NavigationList.SelectedItem = NavigationList.Items.OfType<ListBoxItem>().First(i => Equals(i.Tag, "조작판"));
                await _remoteControls.StartSelectedAsync();
            }
            await RefreshDevicesAsync();
            if (_adbPath is not null && !HasOnlineDevice()) await WaitForPhoneAfterStartupAsync(10);
            if (_adbPath is not null) _ = WatchPhoneConnectionAsync();
        };
    }

    // 앱이 켜져 있는 동안 폰을 재부팅하면 무선 디버깅 포트가 바뀌어 옛 연결이 끊기고, mDNS도 안 잡히면(2026-12-08 실측) 아무도 다시 붙이지 않았다.
    // 시작 대기(WaitForPhoneAfterStartupAsync)는 시작 때 한 번뿐이라, 붙은 뒤에도 5초마다 기기를 보고 온라인 기기가 10초 넘게 없으면
    // 저장된 폰 IP를 30초마다 포트 스캔한다. 미러링 중이거나 사용자의 연결 작업이 진행 중이면 그 회차는 건너뛴다.
    private async Task WatchPhoneConnectionAsync()
    {
        var nextScanAt = DateTime.UtcNow;
        var failures = 0;
        while (!_lifetime.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(5000, _lifetime.Token);
                if (_refreshing || _pairing || _connectionCancellation is not null || _sessionProcess is { HasExited: false }) continue;
                var devices = await GetAdbDevicesAsync();
                if (_refreshing || _pairing || _connectionCancellation is not null) continue;
                if (devices.Any(device => device.State == "device"))
                {
                    // 폰이 스스로 다시 붙은 경우에도 목록이 «오프라인»으로 남지 않게 한다.
                    if (!_onlineDeviceIds.SetEquals(devices.Where(device => device.State == "device").Select(device => device.Id))) PopulateDevices(devices);
                    failures = 0; nextScanAt = DateTime.UtcNow.AddSeconds(10);
                    continue;
                }
                if (DateTime.UtcNow < nextScanAt) continue;
                failures++;
                var connected = false;
                try { connected = await ScanKnownPhonesInBackgroundAsync(); }
                finally { nextScanAt = DateTime.UtcNow + PortScan.RetryDelay(failures); }
                if (!connected) continue;
                PopulateDevices(await GetAdbDevicesAsync());
                if (_backgroundServices) await SyncPhonePreferencesAsync();
            }
            catch (OperationCanceledException) { return; }
            catch { }
        }
    }

    private string ConfigPath => Path.Combine(_dataDirectory, "scrcpy-gui-config.json");
    private string PresetPath => Path.Combine(_dataDirectory, "scrcpy-gui-presets.json");
    private string LastPath => Path.Combine(_dataDirectory, "scrcpy-gui-last.json");

    private static string ResolveDataDirectory()
    {
        var current = Environment.CurrentDirectory;
        if (File.Exists(Path.Combine(current, "scrcpy-gui.ps1")) ||
            File.Exists(Path.Combine(current, "scrcpy-gui-config.json")))
        {
            return current;
        }

        var parent = Directory.GetParent(AppContext.BaseDirectory)?.FullName;
        if (parent is not null && File.Exists(Path.Combine(parent, "scrcpy-gui.ps1")))
        {
            return parent;
        }

        return AppContext.BaseDirectory;
    }

    private void FitToWorkArea()
    {
        var workArea = SystemParameters.WorkArea;
        MinWidth = Math.Min(MinWidth, Math.Max(1, workArea.Width - 24));
        MinHeight = Math.Min(MinHeight, Math.Max(1, workArea.Height - 24));
        Width = Math.Max(MinWidth, Math.Min(Width, workArea.Width - 24));
        Height = Math.Max(MinHeight, Math.Min(Height, workArea.Height - 24));
    }

    private void BuildOptionTabs()
    {
        foreach (var group in Definitions().GroupBy(item => item.Group))
        {
            var form = new StackPanel { Margin = new Thickness(18) };
            foreach (var definition in group)
            {
                var row = new Grid { Margin = new Thickness(0, 0, 0, 14) };
                row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var label = new TextBlock
                {
                    Text = definition.Label,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = System.Windows.Media.Brushes.Gainsboro,
                    TextWrapping = TextWrapping.Wrap,
                };
                Grid.SetColumn(label, 0);
                row.Children.Add(label);

                var control = CreateControl(definition);
                control.HorizontalAlignment = HorizontalAlignment.Stretch;
                control.MinHeight = 44;
                System.Windows.Automation.AutomationProperties.SetName(control, definition.Label);
                System.Windows.Automation.AutomationProperties.SetLabeledBy(control, label);
                Grid.SetColumn(control, 1);
                row.Children.Add(control);

                var hint = new TextBlock
                {
                    Text = definition.Hint,
                    Margin = new Thickness(0, 5, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = System.Windows.Media.Brushes.LightSteelBlue,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    LineHeight = 18,
                    TextWrapping = TextWrapping.Wrap,
                    Visibility = string.IsNullOrWhiteSpace(definition.Hint) ? Visibility.Collapsed : Visibility.Visible,
                };
                Grid.SetRow(hint, 1);
                Grid.SetColumn(hint, 1);
                row.Children.Add(hint);
                if (control is CheckBox)
                {
                    label.Visibility = Visibility.Collapsed;
                    Grid.SetColumn(control, 0); Grid.SetColumnSpan(control, 2);
                    Grid.SetColumn(hint, 0); Grid.SetColumnSpan(hint, 2);
                }
                else
                {
                    bool? wasNarrow = null;
                    void FitRow()
                    {
                        var narrow = row.ActualWidth > 0 && row.ActualWidth < 500;
                        if (wasNarrow == narrow) return; wasNarrow = narrow;
                        row.ColumnDefinitions[0].Width = narrow ? new GridLength(0) : new GridLength(140);
                        Grid.SetColumn(label, 0); Grid.SetColumnSpan(label, narrow ? 2 : 1);
                        Grid.SetRow(control, narrow ? 1 : 0); Grid.SetColumn(control, narrow ? 0 : 1); Grid.SetColumnSpan(control, narrow ? 2 : 1);
                        Grid.SetRow(hint, narrow ? 2 : 1); Grid.SetColumn(hint, narrow ? 0 : 1); Grid.SetColumnSpan(hint, narrow ? 2 : 1);
                        label.Margin = new Thickness(0, 0, narrow ? 0 : 12, narrow ? 6 : 0);
                    }
                    row.SizeChanged += (_, _) => FitRow(); FitRow();
                }
                form.Children.Add(row);
            }
            if (group.Key == "설정") form.Children.Add(CreateNoticesButton());

            var card = new Border
            {
                Background = (System.Windows.Media.Brush)FindResource("Surface"),
                BorderBrush = (System.Windows.Media.Brush)FindResource("Line"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Child = form,
            };
            var header = new Border
            {
                Background = (System.Windows.Media.Brush)FindResource("SurfaceRaised"),
                BorderBrush = (System.Windows.Media.Brush)FindResource("Line"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(16),
                Margin = new Thickness(0, 0, 0, 16),
            };
            var headerContent = new Grid();
            headerContent.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });
            headerContent.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerContent.Children.Add(new TextBlock
            {
                Text = group.Key,
                FontSize = 20,
                FontWeight = FontWeights.SemiBold,
                Foreground = (System.Windows.Media.Brush)FindResource("Text"),
                VerticalAlignment = VerticalAlignment.Center,
            });
            var description = new TextBlock
            {
                Text = group.Key == "설정" ? "실행 파일 위치를 지정합니다. 직접 고른 경로를 우선합니다." : "변경한 옵션은 다음 실행에 적용됩니다. ‘폰 화면 자판 표시’는 폰에 즉시 적용됩니다.",
                Foreground = (System.Windows.Media.Brush)FindResource("Faint"),
                Margin = new Thickness(16, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
            };
            Grid.SetColumn(description, 1);
            headerContent.Children.Add(description);
            header.Child = headerContent;

            var page = new StackPanel { Margin = new Thickness(4, 0, 4, 20) };
            page.Children.Add(header);
            page.Children.Add(card);
            var scroll = new ScrollViewer
            {
                Content = page,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };
            OptionTabs.Items.Add(new TabItem { Header = group.Key, Content = scroll });
        }
    }

    private void NavigationList_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || NavigationList.SelectedItem is not ListBoxItem item || item.Tag is not string group) return;
        var index = OptionTabs.Items.Cast<TabItem>().ToList().FindIndex(tab => Equals(tab.Header, group));
        if (index >= 0) OptionTabs.SelectedIndex = index;
    }

    private void OptionTabs_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || e.Source != OptionTabs || OptionTabs.SelectedItem is not TabItem tab) return;
        MirrorHeader.Visibility = Visibility.Visible;
        MirrorFooter.Visibility = Visibility.Visible;
        foreach (var item in NavigationList.Items.OfType<ListBoxItem>())
        {
            if (Equals(item.Tag, tab.Header))
            {
                NavigationList.SelectedItem = item;
                break;
            }
        }
    }

    private FrameworkElement CreateControl(OptionDefinition definition)
    {
        FrameworkElement control;
        switch (definition.Kind)
        {
            case OptionKind.Check:
            case OptionKind.PhonePreference:
            {
                var box = new CheckBox
                {
                    IsChecked = definition.DefaultChecked,
                    Content = definition.Label + (definition.Kind == OptionKind.PhonePreference ? " · 폰에 즉시 적용" : ""),
                    MinHeight = 44,
                    Padding = new Thickness(4, 8, 4, 8),
                    Foreground = Brushes.Gainsboro,
                    VerticalAlignment = VerticalAlignment.Center,
                    VerticalContentAlignment = VerticalAlignment.Center,
                    ToolTip = definition.Hint,
                };
                box.Checked += definition.Kind == OptionKind.PhonePreference ? PhonePreferenceChanged : AnyOptionChanged;
                box.Unchecked += definition.Kind == OptionKind.PhonePreference ? PhonePreferenceChanged : AnyOptionChanged;
                control = box;
                break;
            }
            case OptionKind.Combo:
            case OptionKind.EditableCombo:
            {
                var combo = new ComboBox
                {
                    Height = 44,
                    IsEditable = definition.Kind == OptionKind.EditableCombo,
                    ToolTip = definition.Hint,
                };
                foreach (var item in definition.Items ?? []) combo.Items.Add(item);
                combo.Text = definition.DefaultText;
                combo.SelectionChanged += AnyOptionChanged;
                combo.AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler(AnyOptionChanged));
                combo.LostFocus += AnyOptionChanged;
                control = combo;
                break;
            }
            case OptionKind.Path:
            {
                var panel = new Grid();
                panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                panel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var path = new TextBox
                {
                    Height = 44,
                    ToolTip = definition.Hint,
                    Text = ReadString(_config[definition.Key]),
                };
                path.TextChanged += (_, _) =>
                {
                    if (!_updating) SaveConfiguredPaths();
                };
                System.Windows.Automation.AutomationProperties.SetName(path, definition.Label);
                var browse = new Button { Content = "찾아보기", Margin = new Thickness(8, 0, 0, 0) };
                browse.Click += (_, _) => BrowseForExecutable(definition, path);
                panel.Children.Add(path);
                Grid.SetColumn(browse, 1);
                panel.Children.Add(browse);
                if (definition.Key == "scrcpyPath")
                {
                    panel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    var install = new Button { Content = "공식 최신 버전 설치", Margin = new Thickness(8, 0, 0, 0), ToolTip = "공식 scrcpy(adb 포함)를 C:\\app에 설치합니다." };
                    install.Click += (_, _) => InstallOfficialScrcpy();
                    Grid.SetColumn(install, 2);
                    panel.Children.Add(install);
                }
                control = panel;
                _controls[definition.Key] = path;
                return control;
            }
            default:
            {
                var text = new TextBox { Height = 44, Text = definition.DefaultText, ToolTip = definition.Hint };
                text.TextChanged += AnyOptionChanged;
                control = text;
                break;
            }
        }

        _controls[definition.Key] = control;
        return control;
    }

    private void BrowseForExecutable(OptionDefinition definition, TextBox target)
    {
        var dialog = new OpenFileDialog
        {
            Filter = definition.Key == "adbPath" ? "adb.exe|adb.exe" : "scrcpy.exe|scrcpy.exe",
            CheckFileExists = true,
            Multiselect = false,
        };
        if (dialog.ShowDialog(this) != true) return;
        target.Text = dialog.FileName;
        ResolveExecutables();
        UpdatePreview();
    }

    // adb 37의 'protocol fault'는 실제 원인을 숨긴다. 실제 원인은 adb.log의 pairing_client 줄에만 남는다.
    private static string ExplainPairFailure(DateTime since)
    {
        string? logLine = null;
        try
        {
            var log = Path.Combine(Path.GetTempPath(), "adb.log");
            using var stream = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var lines = new List<string>();
            while (reader.ReadLine() is { } text) lines.Add(text);
            logLine = Enumerable.Reverse(lines).Take(40)
                .FirstOrDefault(line => line.Contains("pairing_client.cpp") && line.Contains(" E ")
                    && line.Length >= 18 && DateTime.TryParseExact(line[..18], "MM-dd HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var at) && at >= since);
        }
        catch { }

        var hint = logLine switch
        {
            not null when logLine.Contains("10061") || logLine.Contains("10060") || logLine.Contains("cannot connect") =>
                "폰에 연결하지 못했습니다. ① 폰의 «페어링 코드로 기기 페어링» 창에 뜬 IP:포트를 그대로 입력했는지(창을 닫으면 포트가 바뀝니다) ② 폰과 PC가 같은 Wi-Fi인지 ③ Windows 방화벽이 adb.exe를 막고 있지 않은지 확인하세요.",
            not null => "페어링 코드가 틀렸거나 만료됐을 수 있습니다. 폰의 페어링 창을 다시 열어 새 코드로 시도하세요.",
            _ => "원인을 로그에서 찾지 못했습니다. 폰의 페어링 창 IP:포트·6자리 코드, 같은 Wi-Fi, Windows 방화벽의 adb.exe 허용을 확인하세요.",
        };
        return hint;
    }

    private void SaveConfiguredPaths()
    {
        _config["scrcpyPath"] = ReadText("scrcpyPath");
        _config["adbPath"] = ReadText("adbPath");
        SaveObject(ConfigPath, _config);
        ResolveExecutables();
        UpdatePreview();
    }

    private void ResolveExecutables()
    {
        _scrcpyPath = FirstExisting(ReadText("scrcpyPath")) ?? HighestVersionPath(
            new string?[] { Path.Combine(_dataDirectory, "scrcpy.exe") }.Concat(FindMatchingFiles(@"C:\app", "scrcpy*", "scrcpy.exe")));

        _adbPath = FirstExisting(
            ReadText("adbPath"),
            _scrcpyPath is null ? null : Path.Combine(Path.GetDirectoryName(_scrcpyPath)!, "adb.exe"),
            Path.Combine(_dataDirectory, "adb.exe"),
            @"C:\app\adb\adb.exe",
            @"C:\app\scrcpy-win64-v4.1\adb.exe");

        _updating = true;
        try
        {
            if (_controls.TryGetValue("scrcpyPath", out var scrcpy)) ((TextBox)scrcpy).Text = _scrcpyPath ?? ReadText("scrcpyPath");
            if (_controls.TryGetValue("adbPath", out var adb)) ((TextBox)adb).Text = _adbPath ?? ReadText("adbPath");
        }
        finally { _updating = false; }
    }

    private static IEnumerable<string> FindMatchingFiles(string root, string directoryPattern, string fileName)
    {
        if (!Directory.Exists(root)) return [];
        try
        {
            return Directory.EnumerateDirectories(root, directoryPattern)
                .Select(directory => Path.Combine(directory, fileName))
                .Where(File.Exists)
                .ToArray();
        }
        catch { return []; }
    }

    private static string? FirstExisting(params string?[] candidates) => candidates.FirstOrDefault(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path));

    private static string? HighestVersionPath(IEnumerable<string?> candidates) => candidates
        .Where(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path))
        .OrderByDescending(path => ExtractVersion(path!))
        .FirstOrDefault();

    private static Version ExtractVersion(string path)
    {
        var match = Regex.Match(path, @"(?:v|win64-)(?<version>\d+(?:\.\d+){1,3})", RegexOptions.IgnoreCase);
        return match.Success && Version.TryParse(match.Groups["version"].Value, out var version) ? version : new Version(0, 0);
    }

    private async void RefreshButton_OnClick(object sender, RoutedEventArgs e) => await RefreshDevicesAsync();

    private async Task RefreshDevicesAsync()
    {
        if (_refreshing) return;
        if (!EnsureAdb(showMessage: false))
        {
            SetStatus("adb.exe를 찾지 못했습니다 — 설정 탭에서 위치를 지정하세요.");
            return;
        }

        _refreshing = true;
        var ownsWork = _connectionCancellation is null;
        if (ownsWork) BeginConnectionWork();
        try
        {
            SetStatus("연결된 기기 확인 중…");
            var devices = await GetAdbDevicesAsync();
            PopulateDevices(devices);
            if (_backgroundServices) await SyncPhonePreferencesAsync();
        }
        catch (Exception ex) { SetStatus("기기 확인 실패 · " + ex.Message); }
        finally { if (ownsWork) EndConnectionWork(); _refreshing = false; }
    }

    private async void DiscoverButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (!EnsureAdb()) return;
        if (!BeginConnectionWork()) return;
        try
        {
            SetStatus("기기 찾는 중 — 폰이 스스로 붙기를 기다립니다…");
            if (await WaitForDeviceAsync(5))
            {
                await RefreshDevicesAsync();
                SetStatus("연결됐습니다 — 실행을 누르세요.");
                return;
            }

            SetStatus("같은 Wi-Fi에서 폰을 검색합니다…");
            var mdns = await RunAdbAsync(["mdns", "services"]);
            if (mdns.ExitCode != 0) throw new InvalidOperationException(mdns.Output);
            var endpoints = Regex.Matches(mdns.Output, @"(?<ip>\d{1,3}(?:\.\d{1,3}){3}):(?<port>\d{1,5})")
                .Select(match => match.Value)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            foreach (var endpoint in endpoints)
            {
                _connectionCancellation!.Token.ThrowIfCancellationRequested();
                var parts = endpoint.Split(':');
                if (parts.Length != 2 || !int.TryParse(parts[1], out var port) || !await TcpOpenAsync(parts[0], port)) continue;
                SetStatus($"기기 찾는 중 — {endpoint}에 연결합니다…");
                await RunAdbAsync(["connect", endpoint]);
            }

            await RefreshDevicesAsync();
            if (!HasOnlineDevice() && await ConnectKnownPhonesByScanAsync(true, _connectionCancellation!.Token)) await RefreshDevicesAsync();
            if (!HasOnlineDevice())
            {
                SetStatus("폰을 찾지 못했습니다 — 폰에서 무선 디버깅을 켜고 같은 Wi-Fi인지 확인하세요.");
            }
        }
        catch (OperationCanceledException) { SetStatus("기기 찾기를 취소했습니다."); }
        catch (Exception ex) { SetStatus("기기 찾기 실패 · " + ex.Message); }
        finally { EndConnectionWork(); }
    }

    private async Task<bool> WaitForDeviceAsync(int seconds)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        do
        {
            var devices = await GetAdbDevicesAsync();
            if (devices.Any(device => device.State == "device"))
            {
                PopulateDevices(devices);
                return true;
            }
            await Task.Delay(700, _connectionCancellation?.Token ?? _lifetime.Token);
        } while (DateTime.UtcNow < deadline);

        return false;
    }

    // 첫 실행이면 시작 조회가 adb 서버를 막 띄운 직후라 답이 서버 기동 9ms 만에 온다. 무선 폰은 서버 기동 뒤
    // 0.45~0.7초(adb.log 실측)에야 mDNS로 붙으므로 한 번 묻고 끝내면 "기기 없음"으로 굳고 앱을 껐다 켜야만 보인다.
    // 그런데 PC 재부팅 직후엔 adb의 첫 mDNS 검색에 폰이 답하지 않아 다음 검색(서버 기동 약 120초 뒤, 2026-11-16·17·21
    // adb.log 실측) 또는 그보다 늦게야 붙는 때가 있다. 그래서 처음 몇 초는 초읽기로 보여 주고, 그 뒤에도 폰이 붙을 때까지
    // 3초마다 조용히 확인한다. 사용자의 새로고침·기기 찾기가 진행 중이면 그 회차만 건너뛴다. 연결 작업 게이트는 잡지 않는다.
    // 15초가 지나도 붙은 기기가 하나도 없으면 adb 서버를 딱 한 번 다시 띄워 mDNS 검색을 처음부터 다시 하게 한다.
    // 화면이 꺼진(Dozing) 폰도 새 서버엔 0.6초 만에 답했으므로(2026-11-21 실측) 2분 주기를 기다릴 필요가 없다.
    // 기기가 없으면 미러링·알림 연결도 있을 수 없어 끊을 것이 없다(옛 '기기 찾기' 재시작은 미러링 중에도 돌아 확인 창이 필요했다).
    private async Task WaitForPhoneAfterStartupAsync(int seconds)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        var restartAt = DateTime.UtcNow.AddSeconds(15);
        var restarted = false;
        var nextScanAt = DateTime.UtcNow.AddSeconds(3);
        var failures = 0;
        LogConnect("시작 대기 시작 — 폰이 안 붙으면 3초 뒤 첫 포트 스캔");
        var countdown = true;
        while (!HasOnlineDevice())
        {
            try
            {
                if (countdown && DateTime.UtcNow < deadline)
                {
                    SetStatus($"폰이 스스로 붙기를 기다립니다… {Math.Ceiling((deadline - DateTime.UtcNow).TotalSeconds):0}초");
                }
                else if (countdown)
                {
                    countdown = false;
                    SetStatus("연결된 기기 없음 — 폰이 붙으면 자동으로 표시합니다(기기 찾기를 눌러도 됩니다).");
                }
                await Task.Delay(countdown ? 700 : 3000, _lifetime.Token);
                if (_refreshing || _pairing || _connectionCancellation is not null) { countdown = false; continue; }
                var devices = await GetAdbDevicesAsync();
                if (_refreshing || _pairing || _connectionCancellation is not null) { countdown = false; continue; }
                if (!devices.Any(device => device.State == "device"))
                {
                    if (!restarted && DateTime.UtcNow >= restartAt && devices.Count == 0 && _sessionProcess is not { HasExited: false })
                    {
                        restarted = true;
                        SetStatus("폰 검색을 처음부터 다시 합니다(adb 다시 시작)…");
                        await RunAdbAsync(["kill-server"], _lifetime.Token);
                        await RunAdbAsync(["start-server"], _lifetime.Token, TimeSpan.FromSeconds(20));
                        SetStatus("연결된 기기 없음 — 폰이 붙으면 자동으로 표시합니다(기기 찾기를 눌러도 됩니다).");
                    }
                    else if (DateTime.UtcNow >= nextScanAt && _sessionProcess is not { HasExited: false })
                    {
                        // 폰이 아직 부팅 중이면 한 번으로 놓치므로 다시 스캔하되, 못 찾을 때마다 간격을 늘린다.
                        failures++;
                        try { await ScanKnownPhonesInBackgroundAsync(); }
                        finally { nextScanAt = DateTime.UtcNow + PortScan.RetryDelay(failures); }
                        if (!HasOnlineDevice() && DateTime.UtcNow >= _autoScanPausedUntil) SetStatus("연결된 기기 없음 — 폰이 붙으면 자동으로 표시합니다(기기 찾기를 눌러도 됩니다).");
                    }
                    continue;
                }
                PopulateDevices(devices);
                if (_backgroundServices) await SyncPhonePreferencesAsync();
                return;
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { countdown = false; SetStatus("기기 확인 실패 · " + ex.Message); }
        }
    }

    // 실행 직전의 기기 목록은 옛것일 수 있다(첫 실행 직후 폰이 막 붙는 중, 깨어난 폰이 다시 붙은 뒤 등).
    // 거절하기 전에 최대 3초 다시 확인하고, 다른 조회가 진행 중이면 그 결과를 기다린다.
    private async Task<bool> ConfirmDeviceOnlineAsync(string deviceId)
    {
        if (_adbPath is null) return false;
        RunButton.IsEnabled = false;
        SetStatus("폰 연결을 다시 확인합니다…");
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (true)
            {
                if (_refreshing || _connectionCancellation is not null)
                {
                    if (_onlineDeviceIds.Contains(deviceId)) return true;
                }
                else
                {
                    var devices = await GetAdbDevicesAsync();
                    if (devices.Any(device => device.State == "device" && device.Id == deviceId)) { PopulateDevices(devices); return true; }
                }
                if (DateTime.UtcNow >= deadline) return false;
                await Task.Delay(400, _lifetime.Token);
            }
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception ex) { SetStatus("기기 확인 실패 · " + ex.Message); return false; }
        finally { RunButton.IsEnabled = true; }
    }

    private async Task<List<DeviceInfo>> GetAdbDevicesAsync()
    {
        var result = await RunAdbAsync(["devices", "-l"]);
        if (result.ExitCode != 0) throw new InvalidOperationException(result.Output);
        var devices = new List<DeviceInfo>();
        foreach (var line in result.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var match = Regex.Match(line, @"^(?<id>\S+)\s+(?<state>device|offline|unauthorized|authorizing|connecting|recovery|sideload|bootloader)\b");
            if (!match.Success) continue;
            var model = Regex.Match(line, @"\smodel:(?<model>\S+)");
            devices.Add(new DeviceInfo(match.Groups["id"].Value, match.Groups["state"].Value, model.Success ? model.Groups["model"].Value : ""));
        }
        return devices;
    }

    private void PopulateDevices(IReadOnlyCollection<DeviceInfo> devices)
    {
        var selectedId = _automaticSelection ? null : _selectedDeviceId;
        var online = devices.Where(device => device.State == "device").ToArray();
        var known = _config["devices"] as JsonObject ?? new JsonObject();
        foreach (var device in online)
        {
            var record = known[device.Id] as JsonObject ?? new JsonObject();
            record["model"] = device.Model;
            record["lastSeen"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
            if (HostOf(device.Id) is string host && CurrentNetworkFor(host) is string network) record["network"] = network;
            known[device.Id] = record;
            // 폰을 재부팅하면 무선 디버깅 포트가 바뀌어 같은 폰이 IP:포트 기록으로 계속 쌓인다(2026-12-08 사용자 화면).
            // 같은 IP의 오프라인 옛 포트 기록은 별명·설정을 새 기록으로 옮기고 지운다. 모델이 다르면 다른 폰이므로 건드리지 않는다.
            var hostMatch = Regex.Match(device.Id, @"^(?<ip>\d{1,3}(?:\.\d{1,3}){3}):\d{1,5}$");
            if (!hostMatch.Success) continue;
            var stalePattern = "^" + Regex.Escape(hostMatch.Groups["ip"].Value) + @":\d{1,5}$";
            foreach (var stale in known.Where(item => item.Key != device.Id && Regex.IsMatch(item.Key, stalePattern) && !online.Any(o => o.Id == item.Key)).ToList())
            {
                var oldRecord = stale.Value as JsonObject;
                var oldModel = ReadString(oldRecord?["model"]);
                if (!string.IsNullOrWhiteSpace(oldModel) && !string.IsNullOrWhiteSpace(device.Model) && oldModel != device.Model) continue;
                foreach (var property in oldRecord?.ToList() ?? [])
                {
                    if (property.Key is "model" or "lastSeen") continue;
                    if (property.Key == "lastUsed") { if (string.CompareOrdinal(ReadString(property.Value), ReadString(record["lastUsed"])) > 0) record["lastUsed"] = ReadString(property.Value); continue; }
                    if (record[property.Key] is null) record[property.Key] = property.Value?.DeepClone();
                }
                known.Remove(stale.Key);
                if (ReadString(_config["defaultDeviceId"]) == stale.Key) _config["defaultDeviceId"] = device.Id;
                if (selectedId == stale.Key) selectedId = device.Id;
            }
        }
        _config["devices"] = known;
        SaveObject(ConfigPath, _config);

        _updating = true;
        try
        {
            _onlineDeviceIds.Clear();
            foreach (var device in online) _onlineDeviceIds.Add(device.Id);
            DeviceBox.Items.Clear();
            foreach (var property in known.OrderBy(item => item.Key, StringComparer.Ordinal))
            {
                var offline = !_onlineDeviceIds.Contains(property.Key);
                var label = DeviceDisplayName(property.Key, property.Value as JsonObject);
                DeviceBox.Items.Add(new DeviceChoice(property.Key, offline ? "(오프라인) " + label : label, offline));
            }
            DeviceBox.Items.Add(new DeviceChoice(null, "(자동 선택)", false));
            SelectDeviceById(selectedId, _automaticSelection);
        }
        finally { _updating = false; }

        if (_scrcpyPath is null) SetStatus("scrcpy.exe를 찾지 못했습니다 — 설정 탭에서 위치를 지정하세요.");
        else if (online.Length > 0) SetStatus($"기기 {online.Length}대 연결됨");
        else if (devices.Any(device => device.State == "unauthorized")) SetStatus("무선 디버깅 허용 대기 — 폰에서 허용한 뒤 새로고침하세요.");
        else SetStatus("연결된 기기 없음 — 기기 찾기를 눌러보세요.");
        UpdatePreview();
    }

    private bool HasOnlineDevice() => _onlineDeviceIds.Count > 0;

    private string? SelectedDeviceId() => (DeviceBox.SelectedItem as DeviceChoice)?.Id;

    private void SelectDeviceById(string? id, bool automatic = false)
    {
        var choice = !automatic && id is not null ? DeviceBox.Items.OfType<DeviceChoice>().FirstOrDefault(item => item.Id == id) : null;
        DeviceBox.SelectedItem = choice ?? DeviceBox.Items.OfType<DeviceChoice>().First(item => item.Id is null);
        _automaticSelection = (DeviceBox.SelectedItem as DeviceChoice)?.Id is null;
        _selectedDeviceId = SelectedDeviceId();
        UpdateSelectedDeviceText();
    }

    private string DeviceDisplayName(string id, JsonObject? record)
    {
        var alias = ReadString(record?["alias"]);
        var model = ReadString(record?["model"]);
        var name = string.IsNullOrWhiteSpace(alias) ? model : alias;
        if (string.IsNullOrWhiteSpace(name)) name = id;
        return string.IsNullOrWhiteSpace(model) || alias == model ? name : $"{name} · {model}";
    }

    private string? EffectiveDeviceId()
    {
        if (!_automaticSelection) return SelectedDeviceId();
        var defaultId = ReadString(_config["defaultDeviceId"]);
        return _onlineDeviceIds.Contains(defaultId) ? defaultId : _onlineDeviceIds.Count == 1 ? _onlineDeviceIds.First() : null;
    }

    private Window CreateDarkDialog(string title, double width, double height)
    {
        var dialog = new Window
        {
            Owner = this, Title = title, Width = width, Height = height, Background = new SolidColorBrush(Color.FromRgb(22, 22, 24)),
            Foreground = new SolidColorBrush(Color.FromRgb(252, 252, 252)), WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        foreach (var key in new object[] { typeof(Button), typeof(TextBox) })
        {
            if (TryFindResource(key) is Style style) dialog.Resources[key] = style;
        }
        return dialog;
    }

    private static DataTemplate DeviceListTemplate()
    {
        var panel = new FrameworkElementFactory(typeof(StackPanel));
        panel.SetValue(StackPanel.MarginProperty, new Thickness(10, 7, 10, 7));
        var name = new FrameworkElementFactory(typeof(TextBlock));
        name.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        name.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        name.SetBinding(TextBlock.TextProperty, new Binding(nameof(DeviceListItem.Name)));
        panel.AppendChild(name);
        var detail = new FrameworkElementFactory(typeof(TextBlock));
        detail.SetValue(TextBlock.MarginProperty, new Thickness(0, 3, 0, 0));
        detail.SetValue(TextBlock.ForegroundProperty, new SolidColorBrush(Color.FromRgb(179, 179, 183)));
        detail.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        detail.SetBinding(TextBlock.TextProperty, new Binding(nameof(DeviceListItem.Detail)));
        panel.AppendChild(detail);
        return new DataTemplate { VisualTree = panel };
    }

    private void UpdateSelectedDeviceText()
    {
        var id = SelectedDeviceId();
        if (_automaticSelection)
        {
            var defaultId = ReadString(_config["defaultDeviceId"]);
            var devices = _config["devices"] as JsonObject;
            SelectedDeviceText.Text = string.IsNullOrWhiteSpace(defaultId) ? "자동 선택" : $"자동 선택 · {DeviceDisplayName(defaultId, devices?[defaultId] as JsonObject)}";
            return;
        }

        var selectedId = id!;
        var known = _config["devices"] as JsonObject;
        var state = _onlineDeviceIds.Contains(selectedId) ? "연결됨" : "오프라인";
        SelectedDeviceText.Text = $"{DeviceDisplayName(selectedId, known?[selectedId] as JsonObject)} · {state}";
    }

    private void ManageDevicesButton_OnClick(object sender, RoutedEventArgs e)
    {
        var dialog = CreateDarkDialog("휴대폰 관리", 760, 460);
        dialog.MinWidth = 620;
        dialog.MinHeight = 360;
        var root = new Grid { Margin = new Thickness(18) };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var list = new ListBox
        {
            Background = new SolidColorBrush(Color.FromRgb(26, 26, 29)), Foreground = new SolidColorBrush(Color.FromRgb(252, 252, 252)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(43, 43, 46)), BorderThickness = new Thickness(1), ItemTemplate = DeviceListTemplate(),
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(list, ScrollBarVisibility.Auto);
        root.Children.Add(list);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        Grid.SetRow(actions, 1);
        root.Children.Add(actions);
        dialog.Content = root;

        void Reload(string? selectId = null)
        {
            list.Items.Clear();
            var known = _config["devices"] as JsonObject ?? new JsonObject();
            foreach (var item in known.OrderBy(entry => DeviceDisplayName(entry.Key, entry.Value as JsonObject), StringComparer.CurrentCulture))
            {
                var record = item.Value as JsonObject;
                var status = _onlineDeviceIds.Contains(item.Key) ? "연결됨" : "오프라인";
                var lastUsed = ReadString(record?["lastUsed"]);
                var model = ReadString(record?["model"]);
                var detail = $"{status} · 모델: {(string.IsNullOrWhiteSpace(model) ? "미지정" : model)} · 최근 사용: {(string.IsNullOrWhiteSpace(lastUsed) ? "없음" : lastUsed)}";
                list.Items.Add(new DeviceListItem(item.Key, DeviceDisplayName(item.Key, record), detail));
            }
            if (selectId is not null) list.SelectedItem = list.Items.OfType<DeviceListItem>().FirstOrDefault(item => item.Id == selectId);
        }

        void SaveDevices() => SaveObject(ConfigPath, _config);
        Button Action(string text, Action action)
        {
            var button = new Button { Content = text, Margin = new Thickness(5, 0, 0, 0), Padding = new Thickness(10, 5, 10, 5) };
            button.Click += (_, _) => action(); actions.Children.Add(button); return button;
        }
        Action("추가", () => { var id = EditDevice(dialog, null, null); if (id is not null) { SaveDevices(); Reload(id); _ = RefreshDevicesAsync(); } });
        Action("수정", () => { if (list.SelectedItem is DeviceListItem item) { var id = EditDevice(dialog, item.Id, (_config["devices"] as JsonObject)?[item.Id] as JsonObject); if (id is not null) { SaveDevices(); Reload(id); _ = RefreshDevicesAsync(); } } });
        Action("제거", () => { if (list.SelectedItem is not DeviceListItem item) return; if (MessageBox.Show(dialog, $"‘{item.Name}’을(를) 목록에서 제거할까요?", "휴대폰 제거", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return; var devices = _config["devices"] as JsonObject; devices?.Remove(item.Id); if (ReadString(_config["defaultDeviceId"]) == item.Id) _config.Remove("defaultDeviceId"); if (_selectedDeviceId == item.Id) { _selectedDeviceId = null; _automaticSelection = true; } SaveDevices(); Reload(); _ = RefreshDevicesAsync(); });
        Action("기본으로", () => { if (list.SelectedItem is DeviceListItem item) { _config["defaultDeviceId"] = item.Id; SaveDevices(); SelectDeviceById(item.Id); Reload(item.Id); } });
        Action("닫기", dialog.Close);
        Reload(_selectedDeviceId);
        dialog.ShowDialog();
    }

    private string? EditDevice(Window owner, string? currentId, JsonObject? current)
    {
        var dialog = CreateDarkDialog(currentId is null ? "휴대폰 추가" : "휴대폰 수정", 480, 380);
        var panel = new StackPanel { Margin = new Thickness(18) };
        TextBox Field(string label, string value) { panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 4) }); var box = new TextBox { Text = value, Margin = new Thickness(0, 0, 0, 10) }; panel.Children.Add(box); return box; }
        var id = Field("ADB 기기 ID", currentId ?? "");
        var alias = Field("표시 이름", ReadString(current?["alias"]));
        var model = Field("휴대폰 모델명", ReadString(current?["model"]));
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var save = new Button { Content = "저장", IsDefault = true, Margin = new Thickness(5) };
        var cancel = new Button { Content = "취소", IsCancel = true, Margin = new Thickness(5) };
        string? result = null;
        save.Click += (_, _) => { var value = id.Text.Trim(); if (string.IsNullOrWhiteSpace(value)) { MessageBox.Show(dialog, "ADB 기기 ID를 입력하세요.", "휴대폰", MessageBoxButton.OK, MessageBoxImage.Warning); return; } var devices = _config["devices"] as JsonObject ?? new JsonObject(); if (currentId != value && devices.ContainsKey(value) && MessageBox.Show(dialog, "같은 ADB 기기 ID가 이미 있습니다. 기존 정보를 덮어쓸까요?", "휴대폰", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return; var record = current?.DeepClone() as JsonObject ?? new JsonObject(); record["alias"] = alias.Text.Trim(); record["model"] = model.Text.Trim(); devices[value] = record; if (currentId is not null && currentId != value) devices.Remove(currentId); _config["devices"] = devices; if (ReadString(_config["defaultDeviceId"]) == currentId) _config["defaultDeviceId"] = value; if (_selectedDeviceId == currentId) _selectedDeviceId = value; result = value; dialog.DialogResult = true; };
        buttons.Children.Add(save); buttons.Children.Add(cancel); panel.Children.Add(buttons); dialog.Content = panel; dialog.ShowDialog(); return result;
    }

    private async void PairButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (!EnsureAdb()) return;
        var endpoint = new TextBox { Height = 34, ToolTip = "예: 192.168.0.5:41234" };
        var code = new PasswordBox { Height = 34 };
        var pair = new Button { Content = "페어링", IsDefault = true, Padding = new Thickness(14, 7, 14, 7) };
        var dialog = new Window
        {
            Owner = this,
            Title = "무선 페어링",
            Width = 470,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = System.Windows.Media.Brushes.WhiteSmoke,
        };
        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock { Text = "폰에서 ‘페어링 코드로 기기 페어링’을 연 뒤 값을 입력하세요.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 18) });
        panel.Children.Add(new TextBlock { Text = "IP:포트", Margin = new Thickness(0, 0, 0, 5) });
        panel.Children.Add(endpoint);
        panel.Children.Add(new TextBlock { Text = "6자리 페어링 코드", Margin = new Thickness(0, 14, 0, 5) });
        panel.Children.Add(code);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 22, 0, 0) };
        var cancel = new Button { Content = "취소", IsCancel = true, Padding = new Thickness(14, 7, 14, 7) };
        var finishing = false;
        using var pairCancellation = new CancellationTokenSource();
        cancel.Click += (_, _) => { pairCancellation.Cancel(); dialog.Close(); };
        dialog.Closed += (_, _) => pairCancellation.Cancel();
        pair.Click += async (_, _) =>
        {
            if (!Regex.IsMatch(endpoint.Text.Trim(), @"^(?:\d{1,3}\.){3}\d{1,3}:\d{1,5}$"))
            {
                MessageBox.Show(dialog, "폰에 표시된 IPv4 주소와 포트를 입력하세요.", "무선 페어링", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (!Regex.IsMatch(code.Password.Trim(), @"^\d{6}$"))
            {
                MessageBox.Show(dialog, "폰에 표시된 6자리 페어링 코드를 입력하세요.", "무선 페어링", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            pair.IsEnabled = false;
            var pairStarted = DateTime.Now.AddSeconds(-2);
            var result = await RunAdbAsync(["pair", endpoint.Text.Trim(), code.Password.Trim()], pairCancellation.Token, TimeSpan.FromSeconds(30));
            if (!dialog.IsVisible) return;
            pair.IsEnabled = true;
            if (result.ExitCode == 0 && !Regex.IsMatch(result.Output, "cannot|failed|refused", RegexOptions.IgnoreCase))
            {
                var pairedEndpoint = endpoint.Text.Trim();
                finishing = true;
                dialog.Close();
                SetStatus("페어링했습니다 — 폰이 붙기를 기다립니다…");
                var viaScan = false;
                try
                {
                    if (!await WaitForDeviceAsync(8)) viaScan = await ConnectByPortScanAsync(pairedEndpoint);
                    await RefreshDevicesAsync();
                }
                catch (OperationCanceledException)
                {
                    SetStatus("페어링은 됐고, 연결 포트 검색은 취소했습니다 — 기기 찾기를 누르면 다시 찾습니다.");
                    return;
                }
                catch (Exception ex)
                {
                    SetStatus("페어링은 됐지만 기기 확인에 실패했습니다 · " + ex.Message);
                    return;
                }
                finally { _pairing = false; }
                MessageBox.Show(this, viaScan
                    ? "페어링했습니다. 폰이 자동 검색(mDNS)에 나타나지 않아 열린 포트를 찾아 직접 연결했습니다."
                    : "페어링했습니다. 목록에 기기가 보이면 실행을 누르세요.", "무선 페어링", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                var detail = string.IsNullOrWhiteSpace(result.Output) ? "adb pair 명령이 실패했습니다." : result.Output;
                if (result.Output.Contains("protocol fault", StringComparison.OrdinalIgnoreCase)) detail += "\n\n" + ExplainPairFailure(pairStarted);
                MessageBox.Show(dialog, $"페어링에 실패했습니다.\n\n{detail}", "무선 페어링", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        };
        actions.Children.Add(cancel);
        actions.Children.Add(pair);
        panel.Children.Add(actions);
        dialog.Content = panel;
        // 페어링하는 동안 자동 재연결이 adb 서버를 다시 띄우거나 포트 검색을 시작하지 않게 한다.
        _pairing = true;
        _portScan.Cancel();
        try { dialog.ShowDialog(); }
        finally { if (!finishing) _pairing = false; }
    }

    private async Task SyncPhonePreferencesAsync()
    {
        var serial = EffectiveDeviceId();
        var generation = ++_phonePreferenceGeneration;
        var available = EnsureAdb(showMessage: false) && serial is not null && _onlineDeviceIds.Contains(serial);
        foreach (var definition in _definitions.Values.Where(item => item.Kind == OptionKind.PhonePreference))
        {
            if (_controls[definition.Key] is not CheckBox box) continue;
            box.IsEnabled = available; box.IsThreeState = false;
            var result = available ? await RunAdbAsync(["-s", serial!, "shell", "settings", "get", definition.SettingNamespace!, definition.SettingKey!]) : new CommandResult(-1, "휴대폰을 연결하고 기기를 선택하세요.");
            if (generation != _phonePreferenceGeneration || serial != EffectiveDeviceId()) return;
            _updating = true;
            try
            {
                var known = result.ExitCode == 0 && result.Output.Trim() is "0" or "1";
                box.IsChecked = known ? result.Output.Trim() == "1" : null;
                box.ToolTip = known ? "선택한 휴대폰에 즉시 적용됩니다." : "상태 미확인 · " + result.Output;
            }
            finally { _updating = false; }
        }
    }

    private async void PhonePreferenceChanged(object sender, RoutedEventArgs e)
    {
        if (_updating || sender is not CheckBox box) return;
        var definition = _definitions.Values.FirstOrDefault(item => ReferenceEquals(_controls[item.Key], box));
        if (definition is null || !EnsureAdb(showMessage: false))
        {
            await SyncPhonePreferencesAsync();
            return;
        }

        var serial = EffectiveDeviceId();
        if (serial is null || !_onlineDeviceIds.Contains(serial)) { SetStatus("폰 설정을 바꿀 휴대폰을 먼저 선택하세요."); await SyncPhonePreferencesAsync(); return; }
        var desired = box.IsChecked == true ? "1" : "0";
        var result = MessageBox.Show(
            $"‘{definition.Label}’ 설정을 폰에 즉시 {(desired == "1" ? "켭니다" : "끕니다")}.\n되돌리려면 이 토글을 반대로 바꾸면 됩니다.\n\n계속할까요?",
            "폰 설정 변경", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (result != MessageBoxResult.Yes)
        {
            await SyncPhonePreferencesAsync();
            return;
        }

        var command = await RunAdbAsync(["-s", serial, "shell", "settings", "put", definition.SettingNamespace!, definition.SettingKey!, desired]);
        if (command.ExitCode != 0)
        {
            MessageBox.Show(this, "폰 설정을 바꾸지 못했습니다. 기기 연결 상태를 확인하세요.", "폰 설정 변경", MessageBoxButton.OK, MessageBoxImage.Error);
            await SyncPhonePreferencesAsync();
        }
        else await SyncPhonePreferencesAsync();
    }

    private void AnyOptionChanged(object? sender, EventArgs e)
    {
        if (_updating || !_initialized || ReferenceEquals(sender, CommandPreviewBox)) return;
        SaveCurrentValues();
        UpdatePreview();
    }

    private void SaveCurrentValues()
    {
        if (!_initialized || _updating) return;
        if (SaveObject(LastPath, CaptureValues()))
            PresetHint.Text = "자동 저장됨 · 다음 실행과 앱 재시작에 적용";
    }

    private void DeviceBox_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // PopulateDevices() clears the list before adding the replacement choices.
        // Ignore that transient null selection; SelectDeviceById() updates the UI
        // once a valid choice has been restored.
        if (_updating) return;

        _automaticSelection = SelectedDeviceId() is null;
        _selectedDeviceId = SelectedDeviceId();
        UpdateSelectedDeviceText();
        SaveCurrentValues();
        UpdatePreview();
        if (_backgroundServices) _ = SyncPhonePreferencesAsync();
    }

    private void UpdatePreview()
    {
        if (!IsLoaded || _updating) return;
        try { CommandPreviewBox.Text = "scrcpy " + string.Join(' ', BuildArguments().Select(Quote)); }
        catch (FormatException ex) { CommandPreviewBox.Text = ex.Message; }
        UpdateMicToggle();
    }

    private List<string> BuildArguments()
    {
        var arguments = new List<string>();
        var screenOff = ReadChecked("turn-screen-off");
        foreach (var definition in _definitions.Values)
        {
            if (string.IsNullOrEmpty(definition.Argument)) continue;
            if (screenOff && (definition.Key == "stay-awake" || definition.Key == "screen-off-timeout")) continue;
            if (definition.Kind == OptionKind.Check)
            {
                if (ReadChecked(definition.Key)) arguments.Add(definition.Argument);
                continue;
            }
            var value = ReadText(definition.Key).Trim();
            if (string.IsNullOrWhiteSpace(value) || value == DefaultChoice) continue;
            arguments.Add(definition.Argument.Replace("{0}", value, StringComparison.Ordinal));
        }
        if (screenOff) arguments.Add("--keep-active");
        var deviceId = EffectiveDeviceId();
        if (deviceId is not null) arguments.Add("--serial=" + deviceId);
        arguments.AddRange(SplitArguments(ExtraArgumentsBox.Text));
        return arguments;
    }

    private async void RunButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (_scrcpyPath is null)
        {
            MessageBox.Show(this, "scrcpy.exe를 찾지 못했습니다. 설정 탭에서 위치를 지정하세요.", "실행", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        if (EffectiveDeviceId() is string selected && !_onlineDeviceIds.Contains(selected) && !await ConfirmDeviceOnlineAsync(selected))
        {
            MessageBox.Show(this, "고른 기기가 현재 연결돼 있지 않습니다. 기기 찾기로 연결한 뒤 실행하세요.", "실행", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        List<string> arguments;
        try { arguments = BuildArguments(); }
        catch (FormatException ex) { SetStatus(ex.Message); return; }
        if (EffectiveDeviceId() is null && _onlineDeviceIds.Count > 1)
        { SetStatus("연결된 휴대폰이 여러 대입니다. 위에서 실행할 기기를 골라 주세요."); return; }
        var parsed = RemoteNative.ParseOptions("scrcpy.exe " + string.Join(' ', arguments.Select(Quote)));
        if (arguments.Contains("--turn-screen-off") && parsed.Error.Contains("보기 전용"))
        {
            MessageBox.Show(this, "화면 끄고 PC로 사용과 보기 전용은 함께 쓸 수 없습니다.", "실행", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (ScrcpyCommandLine.CapturesPointer(arguments))
        {
            SetStatus("캡처 모드는 화면에서 사용할 탈출 수단이 없어 실행하지 않았습니다. 입력 → 마우스 방식을 sdk로 바꾸고 직접 인자의 -M / --mouse=uhid·aoa / --otg / --relative-mouse를 제거하세요.");
            return;
        }

        var useMicBuild = MicTransmission.UsesClientAudio(arguments);
        if (useMicBuild && _micScrcpyPath is null)
        {
            SetStatus("PC 마이크 → 폰은 수정판 scrcpy가 필요합니다. C:\\app\\scrcpy-mic 폴더를 확인하세요.");
            return;
        }
        var executable = useMicBuild ? _micScrcpyPath! : _scrcpyPath;

        SaveCurrentValues();
        var started = false;
        RunButton.IsEnabled = false;
        try
        {
            var start = new ProcessStartInfo
            {
                FileName = executable,
                WorkingDirectory = Path.GetDirectoryName(executable)!,
                UseShellExecute = false,
                CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
            };
            // 수정판 폴더의 adb는 버전이 달라 공용 adb 서버를 재시작시키므로, 앱이 쓰는 adb를 그대로 쓰게 한다.
            if (useMicBuild && _adbPath is not null) start.Environment["ADB"] = _adbPath;
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            var process = Process.Start(start) ?? throw new InvalidOperationException("프로세스를 시작하지 못했습니다.");
            _sessionProcess = process;
            TrackOwnMicSession(process, useMicBuild);
            started = true;
            SessionStatusText.Text = "시작 중 · 미러링 창을 확인하고 있습니다…";
            SessionStatusText.Foreground = Brushes.LightSteelBlue;
            _ = MonitorSessionAsync(process, arguments.Contains("--no-video-playback"));
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, $"scrcpy 실행에 실패했습니다.\n\n{exception.Message}", "실행", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { if (!started || _sessionProcess is null || _sessionProcess.HasExited) RunButton.IsEnabled = true; }
        await Task.CompletedTask;
    }

    private void CopyButton_OnClick(object sender, RoutedEventArgs e)
    {
        Clipboard.SetText(CommandPreviewBox.Text);
        SetStatus("명령어를 클립보드에 복사했습니다.");
    }

    private void ExtraArgumentsButton_OnClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Window
        {
            Owner = this,
            Title = "직접 인자 추가",
            Width = 640,
            Height = 320,
            MinWidth = 480,
            MinHeight = 280,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.CanResize,
            Background = (System.Windows.Media.Brush)FindResource("Bg"),
            Foreground = (System.Windows.Media.Brush)FindResource("Text"),
            FontFamily = FontFamily,
            FontSize = FontSize,
        };

        foreach (var key in new object[] { "Bg", "Surface", "SurfaceRaised", "Line", "Text", "Muted", "Faint", "Accent" })
        {
            dialog.Resources[key] = FindResource(key);
        }
        dialog.Resources[typeof(Button)] = FindResource(typeof(Button));
        dialog.Resources[typeof(TextBox)] = FindResource(typeof(TextBox));

        var editor = new TextBox
        {
            Text = ExtraArgumentsBox.Text,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalContentAlignment = VerticalAlignment.Top,
            MinHeight = 132,
        };

        var content = new Grid { Margin = new Thickness(20) };
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.Children.Add(new TextBlock
        {
            Text = "scrcpy에 추가할 인자를 입력하세요. 여러 인자는 공백 또는 줄바꿈으로 구분합니다.",
            Foreground = (System.Windows.Media.Brush)FindResource("Muted"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12),
        });
        Grid.SetRow(editor, 1);
        content.Children.Add(editor);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0),
        };
        var cancel = new Button { Content = "취소" };
        cancel.Click += (_, _) => dialog.DialogResult = false;
        var apply = new Button
        {
            Content = "적용",
            Background = (System.Windows.Media.Brush)FindResource("Accent"),
            Foreground = (System.Windows.Media.Brush)FindResource("Bg"),
            Padding = new Thickness(16, 6, 16, 6),
            Margin = new Thickness(8, 0, 0, 0),
        };
        apply.Click += (_, _) =>
        {
            try { _ = SplitArguments(editor.Text).ToArray(); }
            catch (FormatException ex) { MessageBox.Show(dialog, ex.Message, "직접 인자", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            ExtraArgumentsBox.Text = editor.Text.Trim();
            SetStatus(string.IsNullOrWhiteSpace(ExtraArgumentsBox.Text) ? "직접 인자를 비웠습니다." : "직접 인자를 적용했습니다.");
            dialog.DialogResult = true;
        };
        actions.Children.Add(cancel);
        actions.Children.Add(apply);
        Grid.SetRow(actions, 2);
        content.Children.Add(actions);

        dialog.Content = content;
        dialog.Loaded += (_, _) => editor.Focus();
        dialog.ShowDialog();
    }

    private void PresetBox_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || PresetBox.SelectedItem is not string name) return;
        if (name == "(선택 안 함)")
        {
            _selectedPresetName = null;
            SaveObject(LastPath, CaptureValues());
            return;
        }
        if (_presets[name] is JsonObject values)
        {
            ApplyValues(values);
            _selectedPresetName = name;
            SaveObject(LastPath, CaptureValues());
            SetStatus($"프리셋 ‘{name}’을 불러왔습니다.");
        }
    }

    private void SavePresetButton_OnClick(object sender, RoutedEventArgs e)
    {
        var name = PresetBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name) || name == "(선택 안 함)")
        {
            SetStatus("저장할 프리셋 이름을 입력하거나 고르세요.");
            return;
        }
        var updated = (JsonObject)_presets.DeepClone();
        updated[name] = CaptureValues(includeDevice: false);
        if (!SaveObject(PresetPath, updated)) return;
        _presets = updated;
        ReloadPresetList(name);
        SaveObject(LastPath, CaptureValues());
        SetStatus($"프리셋 ‘{name}’을 저장했습니다.");
        PresetHint.Text = "저장됨 · 프리셋은 실행 옵션만 포함합니다.";
    }

    private void DeletePresetButton_OnClick(object sender, RoutedEventArgs e)
    {
        var name = PresetBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name) || name == "(선택 안 함)" || !_presets.ContainsKey(name)) return;
        if (MessageBox.Show(this, $"프리셋 ‘{name}’을 삭제할까요?", "프리셋 삭제", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        var updated = (JsonObject)_presets.DeepClone(); updated.Remove(name);
        if (!SaveObject(PresetPath, updated)) return;
        _presets = updated;
        ReloadPresetList();
        SaveObject(LastPath, CaptureValues());
        SetStatus($"프리셋 ‘{name}’을 삭제했습니다.");
    }

    private void ReloadPresetList(string? selected = null)
    {
        _updating = true;
        try
        {
            _selectedPresetName = selected is not null && _presets.ContainsKey(selected) ? selected : null;
            PresetBox.Items.Clear();
            PresetBox.Items.Add("(선택 안 함)");
            foreach (var name in _presets.Select(item => item.Key).OrderBy(name => name, StringComparer.Ordinal)) PresetBox.Items.Add(name);
            PresetBox.SelectedItem = _selectedPresetName ?? "(선택 안 함)";
        }
        finally { _updating = false; }
    }

    private JsonObject CaptureValues(bool includeDevice = true)
    {
        var values = new JsonObject();
        foreach (var definition in _definitions.Values.Where(item => item.Kind is not OptionKind.Path and not OptionKind.PhonePreference))
        {
            values[definition.Key] = definition.Kind == OptionKind.Check ? ReadChecked(definition.Key) : ReadText(definition.Key);
        }
        values["__extra"] = ExtraArgumentsBox.Text;
        if (includeDevice)
        {
            values["__deviceId"] = _selectedDeviceId ?? "";
            values["__deviceMode"] = _automaticSelection ? "auto" : "device";
            values["__presetName"] = _selectedPresetName ?? "";
        }
        return values;
    }

    private void RestoreLastValues()
    {
        var values = LoadObject(LastPath);
        _selectedDeviceId = ReadString(values["__deviceId"]);
        _automaticSelection = ReadString(values["__deviceMode"]) != "device";
        var presetName = ReadString(values["__presetName"]);
        _selectedPresetName = _presets.ContainsKey(presetName) ? presetName : null;
        if (values.Count > 0) ApplyValues(values);
        if (_selectedPresetName is not null) PresetHint.Text = $"마지막 사용 설정 복원 · 프리셋 ‘{_selectedPresetName}’ · 저장 전 조정값도 유지합니다.";
    }

    private void MarkDeviceUsed()
    {
        var id = EffectiveDeviceId();
        if (id is null) return;
        var devices = _config["devices"] as JsonObject ?? new JsonObject();
        var record = devices[id] as JsonObject ?? new JsonObject();
        record["lastUsed"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
        devices[id] = record;
        _config["devices"] = devices;
        SaveObject(ConfigPath, _config);
    }

    private void ApplyValues(JsonObject values)
    {
        _updating = true;
        try
        {
            foreach (var definition in _definitions.Values)
            {
                if (definition.Kind is OptionKind.Path or OptionKind.PhonePreference || !_controls.TryGetValue(definition.Key, out var control)) continue;
                values.TryGetPropertyValue(definition.Key, out var value);
                if (control is CheckBox box) box.IsChecked = value is null ? definition.DefaultChecked : ReadBool(value);
                else if (control is ComboBox combo) combo.Text = value is null ? definition.DefaultText : ReadString(value);
                else if (control is TextBox text) text.Text = value is null ? definition.DefaultText : ReadString(value);
            }
            ExtraArgumentsBox.Text = ReadString(values["__extra"]);
        }
        finally { _updating = false; }
        UpdatePreview();
        PresetHint.Text = "프리셋 적용됨 · 실행 옵션만 변경했습니다. 연결 기기는 유지합니다.";
    }

    private bool ReadChecked(string key) => _controls.TryGetValue(key, out var control) && control is CheckBox box && box.IsChecked == true;
    private string ReadText(string key) => _controls.TryGetValue(key, out var control) switch
    {
        true when control is TextBox box => box.Text,
        true when control is ComboBox combo => combo.Text,
        _ => "",
    };

    private bool EnsureAdb(bool showMessage = true)
    {
        ResolveExecutables();
        if (_adbPath is not null) return true;
        if (showMessage) MessageBox.Show(this, "adb.exe를 찾지 못했습니다. 설정 탭에서 위치를 지정하세요.", "adb 필요", MessageBoxButton.OK, MessageBoxImage.Error);
        return false;
    }

    private long _phonePreferenceGeneration;
    private Task<CommandResult> RunAdbAsync(IEnumerable<string> arguments, CancellationToken? cancellation = null, TimeSpan? timeout = null) => _adbPath is null
        ? Task.FromResult(new CommandResult(-1, "adb.exe를 찾지 못했습니다."))
        : RunProcessAsync(_adbPath, arguments, cancellation ?? _connectionCancellation?.Token ?? _lifetime.Token, timeout);

    private static async Task<CommandResult> RunProcessAsync(string executable, IEnumerable<string> arguments, CancellationToken cancellation = default, TimeSpan? timeout = null)
    {
        try
        {
            var start = new ProcessStartInfo
            {
                FileName = executable,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            using var process = Process.Start(start);
            if (process is null) return new CommandResult(-1, "프로세스를 시작하지 못했습니다.");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(12));
            try { await Task.WhenAll(process.WaitForExitAsync(deadline.Token), stdout, stderr).WaitAsync(deadline.Token); }
            catch (OperationCanceledException)
            {
                // Only this client command is stopped, never the shared ADB server.
                try { if (!process.HasExited) process.Kill(); } catch { }
                return new CommandResult(-2, cancellation.IsCancellationRequested ? "작업을 취소했습니다." : "응답 제한 시간을 초과했습니다. 연결을 확인한 뒤 다시 시도하세요.");
            }
            return new CommandResult(process.ExitCode, (await stdout) + (await stderr));
        }
        catch (Exception exception) { return new CommandResult(-1, exception.Message); }
    }

    // 페어링은 됐는데 PC가 폰의 mDNS 광고를 못 받는 경우(2026-12-06 실측: adb mdns services가 계속 비어 있고 연결 포트 35185는 열려 있음)의 대비책.
    // 무선 디버깅 포트는 30000~50000 중 하나이므로 폰 IP만 스캔해, 페어링 포트를 뺀 열린 포트에 adb connect를 시도한다.
    private async Task<bool> ConnectByPortScanAsync(string pairedEndpoint)
    {
        var parts = pairedEndpoint.Split(':');
        if (parts.Length != 2 || !int.TryParse(parts[1], out var pairingPort)) return false;
        return await RunPortScanAsync(true, token => ConnectByPortScanAsync(parts[0], pairingPort, token), _lifetime.Token) == ScanResult.Connected;
    }

    // 검색은 한 번에 하나만 돈다. 도는 동안에는 자동 검색이라도 «검색 취소»를 보여 준다.
    private async Task<ScanResult> RunPortScanAsync(bool userRequested, Func<CancellationToken, Task<ScanResult>> scan, CancellationToken cancellation)
    {
        try
        {
            return await _portScan.RunAsync(userRequested, ScanResult.NotFound, token => { UpdateCancelButton(); return scan(token); }, cancellation);
        }
        finally { UpdateCancelButton(); }
    }

    private async Task<bool> ScanKnownPhonesInBackgroundAsync()
    {
        if (DateTime.UtcNow < _autoScanPausedUntil) return false;
        try { return await ConnectKnownPhonesByScanAsync(false, _lifetime.Token); }
        catch (OperationCanceledException) when (!_lifetime.IsCancellationRequested) { return false; }
    }

    private static string? HostOf(string deviceId)
    {
        var match = Regex.Match(deviceId, @"^(?<ip>\d{1,3}(?:\.\d{1,3}){3}):\d{1,5}$");
        return match.Success ? match.Groups["ip"].Value : null;
    }

    // host와 직접 이어진 네트워크(Wi-Fi·유선)의 Windows 프로필 이름. 이어져 있지 않거나 확인하지 못하면 null.
    private static string? CurrentNetworkFor(string host)
    {
        try
        {
            if (!IPAddress.TryParse(host, out var address)) return null;
            var adapter = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .Where(item => item.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up)
                .FirstOrDefault(item => item.GetIPProperties().UnicastAddresses.Any(unicast =>
                    unicast.Address.AddressFamily == AddressFamily.InterNetwork && PortScan.SameSubnet(unicast.Address, unicast.IPv4Mask, address)));
            if (adapter is null || !Guid.TryParse(adapter.Id, out var adapterId)) return null;
            return Windows.Networking.Connectivity.NetworkInformation.GetConnectionProfiles()
                .FirstOrDefault(profile => profile.NetworkAdapter?.NetworkAdapterId == adapterId
                    && profile.GetNetworkConnectivityLevel() != Windows.Networking.Connectivity.NetworkConnectivityLevel.None)?.ProfileName;
        }
        catch { return null; }
    }

    // 폰을 재부팅하면 무선 디버깅 포트가 바뀌는데 mDNS가 안 잡히면(2026-12-08 실측) 저장된 옛 포트도 거부된다.
    // 예전에 붙었던 폰 IP(config의 ip:port 기록)를 최근 순으로 살려 보고, 응답하는 IP만 포트 스캔한다.
    private async Task<bool> ConnectKnownPhonesByScanAsync(bool userRequested, CancellationToken cancellation) =>
        await RunPortScanAsync(userRequested, token => ScanKnownPhonesAsync(userRequested, token), cancellation) != ScanResult.NotFound;

    private async Task<ScanResult> ScanKnownPhonesAsync(bool userRequested, CancellationToken cancellation)
    {
        var known = _config["devices"] as JsonObject ?? new JsonObject();
        var hosts = known
            .Select(pair => (Host: HostOf(pair.Key), Record: pair.Value as JsonObject))
            .Where(item => item.Host is not null)
            .OrderByDescending(item => ReadString(item.Record?["lastSeen"]), StringComparer.Ordinal)
            .Where(item => PortScan.MayScan(userRequested, ReadString(item.Record?["network"]), userRequested ? null : CurrentNetworkFor(item.Host!)))
            .Select(item => item.Host!)
            .Distinct(StringComparer.Ordinal)
            .Take(3)
            .ToArray();
        if (hosts.Length == 0) return ScanResult.NotFound;
        foreach (var host in hosts)
        {
            cancellation.ThrowIfCancellationRequested();
            // 절전 중인 폰은 ping 한 번을 놓치기 쉬워(2026-12-08 실측: 20회 중 4회 무응답) 세 번까지 묻고, 한 번이라도 답하면 스캔한다.
            var alive = false;
            for (var attempt = 0; attempt < 3 && !alive; attempt++)
            {
                cancellation.ThrowIfCancellationRequested();
                try
                {
                    using var ping = new System.Net.NetworkInformation.Ping();
                    alive = (await ping.SendPingAsync(host, 1000)).Status == System.Net.NetworkInformation.IPStatus.Success;
                }
                catch { }
            }
            LogConnect($"폰 {host} ping {(alive ? "응답" : "무응답")}");
            if (!alive) continue;
            var result = await ConnectByPortScanAsync(host, 0, cancellation);
            if (result != ScanResult.NotFound) return result;
        }
        LogConnect("저장된 폰 IP 스캔으로 연결하지 못함");
        return ScanResult.NotFound;
    }

    // 재부팅·외출 뒤 연결이 늦는 원인(첫 스캔 시각, ping, 스캔 시간, 열린 포트)을 다음에 읽을 수 있게 시각과 함께 남긴다.
    private void LogConnect(string message)
    {
        try { File.AppendAllText(Path.Combine(_dataDirectory, "scrcpy-gui-connect.log"), $"{DateTime.Now:MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}", Encoding.UTF8); }
        catch { }
    }

    private async Task<ScanResult> ConnectByPortScanAsync(string host, int pairingPort, CancellationToken cancellation)
    {
        SetStatus($"폰이 자동 검색에 안 잡혀 {host}의 연결 포트를 찾습니다… (최대 40초, 검색 취소 가능)");
        var before = (await GetAdbDevicesAsync()).Where(device => device.State == "device").Select(device => device.Id).ToHashSet(StringComparer.Ordinal);
        async Task<bool> PhoneAppearedAsync()
        {
            try { return (await GetAdbDevicesAsync()).Any(device => device.State == "device" && !before.Contains(device.Id)); }
            catch (InvalidOperationException) { cancellation.ThrowIfCancellationRequested(); return false; }
        }

        var scanStarted = DateTime.UtcNow;
        var open = new List<int>();
        var appeared = false;
        using var search = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        // 검색하는 동안 폰이 mDNS로 스스로 붙으면 멈춘다. 그대로 adb connect까지 하면 같은 폰이 두 대로 잡힌다.
        async Task WatchAsync()
        {
            try
            {
                while (true)
                {
                    await Task.Delay(2000, search.Token);
                    if (!await PhoneAppearedAsync()) continue;
                    appeared = true; search.Cancel();
                    return;
                }
            }
            catch (OperationCanceledException) { }
        }
        var watch = WatchAsync();
        try
        {
            var port = await PortScan.FindAsync(Enumerable.Range(30000, 20001).Where(port => port != pairingPort), 200,
                (port, token) => TcpOpenAsync(host, port, TimeSpan.FromMilliseconds(400), token),
                async (port, token) =>
                {
                    open.Add(port);
                    if (await PhoneAppearedAsync()) { appeared = true; return true; }
                    var result = await RunAdbAsync(["connect", $"{host}:{port}"], token);
                    var connected = result.Output.Contains("connected to", StringComparison.OrdinalIgnoreCase);
                    LogConnect($"adb connect {host}:{port} → {(connected ? "성공" : "실패")}");
                    return connected;
                }, search.Token);
            return appeared ? ScanResult.AppearedByItself : port is null ? ScanResult.NotFound : ScanResult.Connected;
        }
        catch (OperationCanceledException) when (appeared && !cancellation.IsCancellationRequested) { return ScanResult.AppearedByItself; }
        finally
        {
            search.Cancel();
            await watch;
            LogConnect($"{host} 포트 스캔 {(DateTime.UtcNow - scanStarted).TotalSeconds:0.0}초{(cancellation.IsCancellationRequested ? "(취소)" : appeared ? "(폰이 스스로 붙음)" : "")}, 열린 포트: {(open.Count == 0 ? "없음" : string.Join(",", open))}");
        }
    }

    private static async Task<bool> TcpOpenAsync(string host, int port, TimeSpan? timeout = null, CancellationToken cancellation = default)
    {
        try
        {
            using var client = new TcpClient();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(1));
            await client.ConnectAsync(host, port, deadline.Token);
            return client.Connected;
        }
        catch { return false; }
    }

    private static IEnumerable<string> SplitArguments(string text) => ScrcpyCommandLine.Parse(text ?? "");

    private static string Quote(string argument) => ScrcpyCommandLine.Quote(argument);
    private void SetStatus(string message) => StatusText.Text = _persistenceError.Length == 0 ? message : _persistenceError + "\n" + message;

    protected override void OnClosing(CancelEventArgs e)
    {
        SaveObject(LastPath, CaptureValues());
        if (_remoteControls.KeepRunningWhenSettingsClosed)
        {
            e.Cancel = true;
            WindowState = WindowState.Minimized;
        }
        base.OnClosing(e);
        if (!e.Cancel) { _lifetime.Cancel(); _connectionCancellation?.Cancel(); _remoteControls.Dispose(); }
    }

    private JsonObject LoadObject(string path)
    {
        var loaded = SettingsFile.Load(path, DateTime.Now);
        if (!loaded.MayWrite) _writeProtectedPaths.Add(path);
        if (loaded.Problem is not null) _settingsProblems.Add(loaded.Problem);
        return loaded.Value;
    }

    private bool SaveObject(string path, JsonObject value)
    {
        if (_writeProtectedPaths.Contains(path))
        {
            _persistenceErrorPath = path;
            _persistenceError = $"저장하지 않음 · 시작할 때 {Path.GetFileName(path)}을(를) 읽지 못해 기존 파일을 지키고 있습니다. 앱을 다시 켜 보세요.";
            SetStatus("");
            return false;
        }
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, value.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            File.Move(temporary, path, true);
            if (_persistenceErrorPath == path) { _persistenceError = ""; _persistenceErrorPath = ""; }
            return true;
        }
        catch (Exception ex) { _persistenceErrorPath = path; _persistenceError = "저장 실패 · 변경 사항이 파일에 기록되지 않았습니다: " + ex.Message; SetStatus(""); return false; }
        finally { try { if (File.Exists(temporary)) File.Delete(temporary); } catch { } }
    }

    private static string ReadString(JsonNode? value)
    {
        if (value is JsonValue json && json.TryGetValue<string>(out var text)) return text;
        return value?.ToString() ?? "";
    }

    private static bool ReadBool(JsonNode? value)
    {
        if (value is JsonValue json && json.TryGetValue<bool>(out var flag)) return flag;
        return bool.TryParse(ReadString(value), out var parsed) && parsed;
    }

    private static JsonObject DefaultPresets() => new()
    {
        ["평소용"] = new JsonObject { ["max-size"] = "1440", ["max-fps"] = "60", ["video-bit-rate"] = "8M", ["keyboard"] = "uhid", ["__extra"] = "" },
        ["고화질"] = new JsonObject { ["max-size"] = "1920", ["max-fps"] = "120", ["video-bit-rate"] = "16M", ["video-codec"] = "h265", ["keyboard"] = "uhid", ["__extra"] = "" },
        ["가볍게"] = new JsonObject { ["max-size"] = "1080", ["max-fps"] = "60", ["video-bit-rate"] = "4M", ["video-codec"] = "h265", ["keyboard"] = "uhid", ["turn-screen-off"] = true, ["__extra"] = "" },
        ["가로화면"] = new JsonObject { ["max-size"] = "", ["max-fps"] = "120", ["video-bit-rate"] = "8M", ["keyboard"] = "uhid", ["new-display"] = "1920x1080", ["__extra"] = "" },
    };

    private static IReadOnlyList<OptionDefinition> Definitions() =>
    [
        new("화면", "max-size", "해상도 상한", OptionKind.EditableCombo, "--max-size={0}", "1440", Items: [DefaultChoice, "3088", "2560", "1920", "1850", "1600", "1440", "1280", "1080", "720"], Hint: "긴 변 픽셀 하나만 넣습니다. 1920=FHD, 1440=HD+"),
        new("화면", "max-fps", "최대 프레임", OptionKind.EditableCombo, "--max-fps={0}", "60", Items: [DefaultChoice, "144", "120", "90", "60", "30"], Hint: "높을수록 부드럽지만 데이터·발열이 증가합니다."),
        new("화면", "video-bit-rate", "화질", OptionKind.EditableCombo, "--video-bit-rate={0}", "8M", Items: [DefaultChoice, "32M", "16M", "12M", "8M", "4M", "2M"], Hint: "높을수록 선명하지만 지연·데이터가 증가합니다."),
        new("화면", "video-codec", "영상 코덱", OptionKind.Combo, "--video-codec={0}", DefaultChoice, Items: [DefaultChoice, "h264", "h265", "av1"], Hint: "h265는 같은 화질에서 데이터가 적습니다."),
        new("화면", "orientation", "화면 방향", OptionKind.Combo, "--orientation={0}", DefaultChoice, Items: [DefaultChoice, "0", "90", "180", "270", "flip0", "flip90", "flip180", "flip270"], Hint: "창에 보이는 방향만 회전합니다."),
        new("화면", "crop", "잘라내기", OptionKind.Text, "--crop={0}", Hint: "폭:높이:x:y   예) 1080:1080:0:420"),
        new("화면", "new-display", "가로 화면 (16:9)", OptionKind.EditableCombo, "--new-display={0}", DefaultChoice, Items: [DefaultChoice, "1920x1080", "1600x900", "2560x1440", "1280x720"], Hint: "폰과 별개인 가로 화면을 새로 만듭니다."),
        new("창", "fullscreen", "전체화면으로 시작", OptionKind.Check, "--fullscreen", Hint: "실행 뒤 Ctrl+F로도 전환합니다."),
        new("창", "always-on-top", "항상 위에", OptionKind.Check, "--always-on-top", Hint: "다른 창에 가려지지 않습니다."),
        new("창", "borderless", "테두리 없애기", OptionKind.Check, "--window-borderless", Hint: "제목표시줄·테두리를 제거합니다."),
        new("창", "window-title", "창 제목", OptionKind.Text, "--window-title={0}", Hint: "비우면 폰 모델명입니다."),
        new("창", "window-width", "창 너비", OptionKind.Text, "--window-width={0}", Hint: "픽셀. 비우면 자동입니다."),
        new("창", "window-height", "창 높이", OptionKind.Text, "--window-height={0}", Hint: "픽셀. 비우면 자동입니다."),
        new("전원", "turn-screen-off", "화면 끄고 PC로 사용", OptionKind.Check, "--turn-screen-off", Hint: "화면을 끄고 활성 상태를 유지합니다."),
        new("전원", "stay-awake", "충전 중 활성 유지", OptionKind.Check, "--stay-awake", Hint: "충전 중일 때만 작동합니다."),
        new("전원", "screen-off-timeout", "화면 자동 꺼짐 시간", OptionKind.Text, "--screen-off-timeout={0}", Hint: "초 단위입니다."),
        new("전원", "no-power-on", "시작할 때 안 켜기", OptionKind.Check, "--no-power-on"),
        new("전원", "power-off-on-close", "닫을 때 폰 화면 끄기", OptionKind.Check, "--power-off-on-close"),
        new("전원", "disable-screensaver", "PC 화면보호기 끄기", OptionKind.Check, "--disable-screensaver"),
        new("입력", "keyboard", "키보드 방식", OptionKind.Combo, "--keyboard={0}", "uhid", Items: [DefaultChoice, "uhid", "aoa", "sdk", "disabled"], Hint: "uhid는 한글 입력을 지원합니다. 한/영은 Shift+Space."),
        new("입력", "mouse", "마우스 방식", OptionKind.Combo, "--mouse={0}", DefaultChoice, Items: [DefaultChoice, "sdk", "disabled", "uhid", "aoa"], Hint: "안구마우스는 sdk를 사용하세요. 화면에서 탈출할 수 없는 캡처 모드는 이 앱에서 실행을 제한합니다."),
        new("입력", "show-touches", "터치 지점 표시", OptionKind.Check, "--show-touches"),
        new("입력", "prefer-text", "텍스트 입력 우선", OptionKind.Check, "--prefer-text"),
        new("입력", "no-key-repeat", "키 반복 끄기", OptionKind.Check, "--no-key-repeat"),
        new("입력", "no-control", "보기 전용", OptionKind.Check, "--no-control"),
        new("입력", "ime-with-hw", "폰 화면 자판 표시", OptionKind.PhonePreference, Hint: "즉시 폰 설정을 바꿉니다.", SettingNamespace: "secure", SettingKey: "show_ime_with_hard_keyboard"),
        new("소리", "no-audio", "소리 끄기", OptionKind.Check, "--no-audio"),
        new("소리", "audio-codec", "오디오 코덱", OptionKind.Combo, "--audio-codec={0}", DefaultChoice, Items: [DefaultChoice, "opus", "aac", "flac", "raw"]),
        new("소리", "audio-bit-rate", "소리 비트레이트", OptionKind.Text, "--audio-bit-rate={0}", Hint: "예: 128K"),
        new("소리", "audio-source", "소리 원본", OptionKind.Combo, "--audio-source={0}", DefaultChoice, Items: [DefaultChoice, "output", "playback", "mic", "voice-call-downlink"], Hint: "voice-call-downlink = 일반 전화 상대 목소리를 PC로 듣기(통화 중이 아니면 조용함, 폰 미디어 소리는 안 옴)"),
        new("소리", "audio-dup", "폰에서도 같이 재생", OptionKind.Check, "--audio-dup"),
        new("소리", "client-audio-source", "PC 마이크 → 폰", OptionKind.EditableCombo, "--client-audio-source={0}", DefaultChoice, Items: [DefaultChoice], Hint: "고른 PC 녹음 장치 소리를 폰 마이크 대신 넣습니다. 전화 앱의 음소거로는 꺼지지 않습니다. Android 13 이상, 수정판 scrcpy(C:\\app\\scrcpy-mic*)로 실행합니다."),
        new("녹화", "record", "녹화 파일", OptionKind.Text, "--record={0}", Hint: "예: C:\\rec\\phone.mp4"),
        new("녹화", "record-format", "녹화 형식", OptionKind.Combo, "--record-format={0}", DefaultChoice, Items: [DefaultChoice, "mp4", "mkv", "m4a", "mka", "opus", "aac", "flac", "wav"]),
        new("녹화", "time-limit", "자동 종료", OptionKind.Text, "--time-limit={0}", Hint: "초 단위. 예: 600"),
        new("녹화", "no-video-playback", "영상 표시 안 함", OptionKind.Check, "--no-video-playback"),
        new("기타", "start-app", "시작할 앱", OptionKind.Text, "--start-app={0}", Hint: "패키지명 또는 ?이름"),
        new("기타", "display-id", "화면 번호", OptionKind.Text, "--display-id={0}"),
        new("기타", "render-driver", "렌더러", OptionKind.Combo, "--render-driver={0}", DefaultChoice, Items: [DefaultChoice, "direct3d11", "direct3d", "opengl", "opengles2", "software"]),
        new("설정", "scrcpyPath", "scrcpy.exe 위치", OptionKind.Path, Hint: "직접 지정한 파일을 우선합니다. 비어 있거나 파일이 없을 때 자동으로 찾습니다."),
        new("설정", "adbPath", "adb.exe 위치", OptionKind.Path, Hint: "scrcpy 폴더 안에 같이 있는 경우가 많습니다."),
    ];

    private enum ScanResult { NotFound, Connected, AppearedByItself }
    private sealed record DeviceInfo(string Id, string State, string Model);
    private sealed record DeviceChoice(string? Id, string Label, bool IsOffline)
    {
        public override string ToString() => Label;
    }
    private sealed record DeviceListItem(string Id, string Name, string Detail);
    private sealed record CommandResult(int ExitCode, string Output);
}

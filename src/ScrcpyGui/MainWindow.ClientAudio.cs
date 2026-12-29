using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ScrcpyGui;

// PC 마이크 → 폰 주입(scrcpy PR #7004의 --client-audio-source).
// 공식 scrcpy에는 없는 옵션이라, 이 옵션을 쓸 때만 C:\app\scrcpy-mic* 의 수정판 scrcpy로 실행한다.
public partial class MainWindow
{
    private string? _micScrcpyPath;

    private void ResolveMicScrcpy() => _micScrcpyPath =
        FirstExisting(Path.Combine(_dataDirectory, "scrcpy-mic", "scrcpy.exe"))
        ?? FindMatchingFiles(@"C:\app", "scrcpy-mic*", "scrcpy.exe").FirstOrDefault();

    // 이 앱이 띄운 세션의 마이크 상태(실행 인자로 바로 안다)와, 주기적으로 찾은 모든 scrcpy 프로세스의 상태.
    // 창을 여러 개 띄우거나 앱을 껐다 켜도 앞서 뜬 세션이 계속 보낼 수 있어 마지막 세션 하나만 보면 안 된다.
    // _foundMicSessions == null 은 아직(또는 끝내) 확인하지 못했다는 뜻이다.
    private readonly Dictionary<int, MicSession> _ownMicSessions = [];
    private IReadOnlyList<MicSession>? _foundMicSessions;
    private long _micProbeGeneration;
    private string? _rememberedMic;

    private string MicDeviceMemoryPath => Path.Combine(_dataDirectory, "last-mic-device.txt");

    private string CurrentMicDevice()
    {
        var value = ReadText("client-audio-source").Trim();
        return value == DefaultChoice ? "" : value;
    }

    // 하단 「마이크 켜짐/꺼짐」 버튼: 켜면 마지막에 쓴 장치를 다시 고르고, 끄면 (기본)으로 돌린다.
    private void MicToggleButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (!_controls.TryGetValue("client-audio-source", out var control) || control is not ComboBox combo) return;
        var device = CurrentMicDevice();
        if (device.Length > 0)
        {
            RememberMicDevice(device);
            combo.Text = DefaultChoice;
        }
        else
        {
            string? remembered = null;
            try { if (File.Exists(MicDeviceMemoryPath)) remembered = File.ReadAllText(MicDeviceMemoryPath).Trim(); } catch (IOException) { }
            var next = !string.IsNullOrEmpty(remembered)
                ? remembered
                : combo.Items.OfType<string>().FirstOrDefault(item => item != DefaultChoice);
            if (next is null)
            {
                SetStatus("소리 탭의 「PC 마이크 → 폰」에서 보낼 PC 마이크 장치를 먼저 고르세요.");
                return;
            }
            combo.Text = next;
        }
        SaveCurrentValues();
        UpdatePreview();
    }

    private void RememberMicDevice(string device)
    {
        try { File.WriteAllText(MicDeviceMemoryPath, device); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private void UpdateMicToggle()
    {
        var device = CurrentMicDevice();
        var on = device.Length > 0;
        if (on && device != _rememberedMic) { _rememberedMic = device; RememberMicDevice(device); }
        var name = device.StartsWith("audio=", StringComparison.Ordinal) ? device["audio=".Length..] : device;
        var sessions = MicTransmission.Merge(_foundMicSessions, _ownMicSessions.Values);
        var view = MicTransmission.Describe(on, sessions);
        var action = on
            ? $"누르면 다음 실행부터 PC 마이크({name})를 보내지 않습니다."
            : "누르면 다음 실행부터 마지막에 쓴 PC 마이크를 폰으로 보냅니다.";
        MicToggleButton.Visibility = MicTransmission.ShowButton(_micScrcpyPath is not null, on, sessions) ? Visibility.Visible : Visibility.Collapsed;
        MicToggleText.Text = view.Text;
        MicToggleDot.Fill = view.Tone switch { MicTone.Sending => Brushes.LimeGreen, MicTone.Warning => Brushes.Orange, _ => Brushes.DimGray };
        MicToggleButton.Background = view.Tone switch
        {
            MicTone.Sending => new SolidColorBrush(Color.FromRgb(0x1F, 0x4D, 0x33)),
            MicTone.Warning => new SolidColorBrush(Color.FromRgb(0x4D, 0x36, 0x12)),
            _ => (Brush)FindResource("Surface"),
        };
        MicToggleButton.BorderBrush = view.Tone switch { MicTone.Sending => Brushes.LimeGreen, MicTone.Warning => Brushes.Orange, _ => (Brush)FindResource("Line") };
        MicToggleText.Foreground = view.Tone == MicTone.Off ? (Brush)FindResource("Muted") : Brushes.White;
        MicToggleButton.IsEnabled = _micScrcpyPath is not null || on;
        MicToggleButton.ToolTip = view.Detail + "\n" + action;
        System.Windows.Automation.AutomationProperties.SetName(MicToggleButton, view.Text + ". " + action);
        MicStopPanel.Visibility = view.ShowStop ? Visibility.Visible : Visibility.Collapsed;
        MicStopText.Text = view.Detail;
        MicStopButton.Content = view.StopText;
    }

    private void TrackOwnMicSession(Process process, bool usesMic)
    {
        _ownMicSessions[process.Id] = new(process.Id, StartedTicks(process), usesMic ? MicState.Sending : MicState.NotSending);
        UpdateMicToggle();
    }

    private void MarkMicSessionUnknown(int pid)
    {
        if (!_ownMicSessions.TryGetValue(pid, out var session) || session.State != MicState.Sending) return;
        _ownMicSessions[pid] = session with { State = MicState.Unknown };
        UpdateMicToggle();
    }

    private void ForgetMicSession(int pid)
    {
        _ownMicSessions.Remove(pid);
        _foundMicSessions = _foundMicSessions?.Where(session => session.Pid != pid).ToArray();
        UpdateMicToggle();
    }

    private async Task WatchMicSessionsAsync()
    {
        while (!_lifetime.IsCancellationRequested)
        {
            await ProbeMicSessionsAsync();
            try { await Task.Delay(2000, _lifetime.Token); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task ProbeMicSessionsAsync()
    {
        var generation = ++_micProbeGeneration;
        string?[] paths = [_scrcpyPath, _micScrcpyPath];
        var names = paths.Where(path => path is not null).Select(path => Path.GetFileNameWithoutExtension(path)!)
            .Append("scrcpy").Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var found = await Task.Run(() => FindMicSessions(names));
        if (generation != _micProbeGeneration || _lifetime.IsCancellationRequested) return;
        _foundMicSessions = found;
        UpdateMicToggle();
    }

    private static IReadOnlyList<MicSession>? FindMicSessions(string[] processNames)
    {
        try
        {
            var result = new List<MicSession>();
            foreach (var process in processNames.SelectMany(Process.GetProcessesByName))
            {
                using (process)
                {
                    var state = MicTransmission.FromCommandLine(RemoteNative.ReadCommandLine(process.Id));
                    if (state == MicState.Unknown && HasExited(process)) continue;
                    result.Add(new(process.Id, StartedTicks(process), state));
                }
            }
            return result;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return null; }
    }

    private static bool HasExited(Process process)
    {
        try { return process.HasExited; }
        catch (System.ComponentModel.Win32Exception) { return false; }
        catch (InvalidOperationException) { return true; }
    }

    private static long StartedTicks(Process process)
    {
        try { return process.StartTime.ToUniversalTime().Ticks; }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return 0; }
    }

    // 이미 떠 있는 scrcpy는 실행 중에 마이크만 끌 수 없으므로 그 미러링 창을 닫는다.
    private async void MicStopButton_OnClick(object sender, RoutedEventArgs e)
    {
        var targets = MicTransmission.StopTargets(MicTransmission.Merge(_foundMicSessions, _ownMicSessions.Values));
        if (targets.Count == 0) return;
        MicStopButton.IsEnabled = false;
        try
        {
            SetStatus("미러링 창을 닫고 있습니다…");
            var closed = await Task.WhenAll(targets.Select(target => Task.Run(() => CloseSession(target))));
            if (targets[0].State == MicState.Sending && CurrentMicDevice() is { Length: > 0 } device && _controls["client-audio-source"] is ComboBox combo)
            {
                RememberMicDevice(device);
                combo.Text = DefaultChoice;
                SaveCurrentValues();
            }
            await ProbeMicSessionsAsync();
            SetStatus(closed.All(done => done)
                ? "미러링 창을 닫아 마이크 전송을 끊었습니다. 마이크 없이 보려면 새 창 실행을 누르세요."
                : "닫지 못한 미러링 창이 있습니다. 그 창을 직접 닫아야 마이크가 꺼집니다.");
        }
        finally { MicStopButton.IsEnabled = true; }
    }

    private static bool CloseSession(MicSession session)
    {
        try
        {
            using var process = Process.GetProcessById(session.Pid);
            // PID가 다른 프로그램에 다시 쓰였으면 원래 세션은 이미 끝난 것이다.
            if (session.Started == 0) return false;
            if (StartedTicks(process) != session.Started) return true;
            process.CloseMainWindow();
            if (process.WaitForExit(3000)) return true;
            process.Kill();
            return process.WaitForExit(2000);
        }
        catch (ArgumentException) { return true; }
        catch (InvalidOperationException) { return true; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    // 수정판 scrcpy에 PC 녹음 장치 목록을 물어 "audio=장치 이름" 항목으로 채운다.
    private async Task LoadClientAudioSourcesAsync()
    {
        ResolveMicScrcpy();
        if (!_controls.TryGetValue("client-audio-source", out var control) || control is not ComboBox combo) return;
        if (_micScrcpyPath is null)
        {
            combo.ToolTip = "마이크 전달 기능이 든 수정판 scrcpy(C:\\app\\scrcpy-mic*)를 찾지 못했습니다.";
            UpdateMicToggle();
            return;
        }
        var result = await RunProcessAsync(_micScrcpyPath, ["--list-client-audio-sources"], _lifetime.Token, TimeSpan.FromSeconds(10));
        var names = Regex.Matches(result.Output, @"^\s*@device\S+\s+\((?<name>.+)\)\s*$", RegexOptions.Multiline)
            .Select(match => "audio=" + match.Groups["name"].Value.Trim())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.CurrentCulture);
        var current = combo.Text;
        _updating = true;
        try
        {
            foreach (var name in names)
                if (!combo.Items.Contains(name)) combo.Items.Add(name);
            combo.Text = current;
        }
        finally { _updating = false; }
        UpdateMicToggle();
    }
}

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

    private static bool UsesClientAudio(IEnumerable<string> arguments) =>
        arguments.Any(argument => argument.StartsWith("--client-audio-source", StringComparison.Ordinal));

    // 실행 중인 세션이 마이크를 보내고 있는지(실행할 때 정해진다). null = 세션 없음.
    private bool? _sessionUsesMic;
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
        var pending = _sessionUsesMic is bool running && running != on;
        MicToggleText.Text = (on ? "마이크 켜짐" : "마이크 꺼짐") + (pending ? " · 다시 실행해야 적용" : "");
        MicToggleDot.Fill = on ? Brushes.LimeGreen : Brushes.DimGray;
        MicToggleButton.Background = on ? new SolidColorBrush(Color.FromRgb(0x1F, 0x4D, 0x33)) : (Brush)FindResource("Surface");
        MicToggleButton.BorderBrush = on ? Brushes.LimeGreen : (Brush)FindResource("Line");
        MicToggleText.Foreground = on ? Brushes.White : (Brush)FindResource("Muted");
        MicToggleButton.IsEnabled = _micScrcpyPath is not null || on;
        MicToggleButton.ToolTip = _micScrcpyPath is null && !on
            ? "마이크 전달 기능이 든 수정판 scrcpy(C:\\app\\scrcpy-mic*)를 찾지 못했습니다."
            : on
                ? $"PC 마이크({name}) 소리를 폰 마이크로 보냅니다. 누르면 끕니다."
                : "누르면 마지막에 쓴 PC 마이크를 폰 마이크로 보냅니다.";
        if (pending) MicToggleButton.ToolTip += "\n지금 실행 중인 미러링에는 아직 적용되지 않았습니다. 새로 실행하면 적용됩니다.";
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

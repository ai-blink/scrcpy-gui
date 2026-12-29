using ScrcpyGui;

internal static partial class Program
{
    private static int _assertions;
    private static void Check(bool condition, string name)
    {
        _assertions++;
        if (!condition) throw new Exception(name);
    }

    private static async Task<int> Main()
    {
        try
        {
            Microphone();
            SettingsSurvive();
            await PortSearch();
            await OneSearchAtATime();
            Console.WriteLine($"PASS: {_assertions} assertions");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    private static void SettingsSurvive()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "settings-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "scrcpy-gui-presets.json"); var now = new DateTime(2026, 12, 29, 1, 2, 3);
        try
        {
            Check(SettingsFile.Load(path, now) is { MayWrite: true, Problem: null, Value.Count: 0 }, "missing file is a first run");
            File.WriteAllText(path, "{\"내 프리셋\":{\"max-size\":\"1600\"}}");
            Check(SettingsFile.Load(path, now) is { MayWrite: true, Problem: null } good && (string?)good.Value["내 프리셋"]!["max-size"] == "1600", "existing file is read unchanged");
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Check(SettingsFile.Load(path, now) is { MayWrite: false, Problem: not null, Value.Count: 0 }, "locked file must not be overwritten with defaults");
            Check(Directory.GetFiles(folder).Length == 1 && File.ReadAllText(path).Contains("내 프리셋"), "locked file keeps its content");
            using (var opened = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
                Check(SettingsFile.Load(path, now) is { MayWrite: true, Problem: null }, "file shared with another program is still readable");
            foreach (var broken in new[] { "{\"내 프리셋\":{\"max-size\":", "", "[1]", "null", "{\"a\":1,\"a\":2}" })
            {
                File.WriteAllText(path, broken);
                Check(SettingsFile.Load(path, now) is { MayWrite: true, Problem: not null, Value.Count: 0 }, "damaged file starts from defaults and says so");
                Check(File.ReadAllText(path + ".damaged-20261229-010203") == broken, "damaged original is kept beside it");
                Check(SettingsFile.Load(path, now) is { MayWrite: false }, "original that cannot be kept is never overwritten");
                File.Delete(path + ".damaged-20261229-010203");
            }
        }
        finally { Directory.Delete(folder, true); }
    }

    private static async Task PortSearch()
    {
        var probed = 0; var connecting = 0; var attempts = new List<int>();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var port = await PortScan.FindAsync(Enumerable.Range(1, 20000), 50,
            async (candidate, token) => { Interlocked.Increment(ref probed); if (candidate is 3 or 5) return true; await Task.Delay(20, token); return false; },
            async (candidate, _) =>
            {
                Check(Interlocked.Increment(ref connecting) == 1, "only one connection attempt at a time");
                attempts.Add(candidate); await Task.Delay(10); Interlocked.Decrement(ref connecting);
                return attempts.Count == 2;
            }, CancellationToken.None);
        Check(port is 3 or 5 && attempts.Count == 2, "a refused open port does not end the search");
        Check(probed < 20000 && clock.Elapsed < TimeSpan.FromSeconds(4), "open port is tried at once and the rest of the range is dropped");

        Check(await PortScan.FindAsync(Enumerable.Range(1, 100), 10, (_, _) => Task.FromResult(false), (_, _) => Task.FromResult(true), CancellationToken.None) is null, "nothing open finds nothing");

        probed = 0; clock.Restart();
        using var cancel = new CancellationTokenSource(100);
        var cancelled = false;
        try { await PortScan.FindAsync(Enumerable.Range(1, 20000), 50, async (_, token) => { Interlocked.Increment(ref probed); await Task.Delay(200, token); return false; }, (_, _) => Task.FromResult(true), cancel.Token); }
        catch (OperationCanceledException) { cancelled = true; }
        var atCancel = probed; await Task.Delay(300);
        Check(cancelled && clock.Elapsed < TimeSpan.FromSeconds(3) && atCancel < 1000 && probed == atCancel, "cancelling stops the search and leaves nothing running");

        Check(PortScan.RetryDelay(0).TotalSeconds == 30 && PortScan.RetryDelay(1).TotalSeconds == 30 && PortScan.RetryDelay(3).TotalSeconds == 120 && PortScan.RetryDelay(500).TotalSeconds == 600, "automatic search backs off up to ten minutes");
        System.Net.IPAddress Ip(string text) => System.Net.IPAddress.Parse(text);
        Check(PortScan.SameSubnet(Ip("192.168.0.10"), Ip("255.255.255.0"), Ip("192.168.0.77")) && !PortScan.SameSubnet(Ip("192.168.0.10"), Ip("255.255.255.0"), Ip("192.168.1.77")) && !PortScan.SameSubnet(Ip("10.0.0.1"), Ip("0.0.0.0"), Ip("192.168.0.77")), "subnet match");
        Check(PortScan.MayScan(false, "Home", "Home") && !PortScan.MayScan(false, "Home", "Cafe") && !PortScan.MayScan(false, "Home", null), "automatic search stays on the phone's own network");
        Check(!PortScan.MayScan(false, "", "Home") && !PortScan.MayScan(false, "", null) && PortScan.MayScan(true, "", null), "old records are searched only on request");
    }

    private static async Task OneSearchAtATime()
    {
        var gate = new ExclusiveRun(); var running = 0; var peak = 0;
        async Task<string> Work(string name, CancellationToken token)
        {
            peak = Math.Max(peak, Interlocked.Increment(ref running));
            try { await Task.Delay(name == "long" ? 10000 : 20, token); return name; }
            finally { await Task.Delay(30); Interlocked.Decrement(ref running); }
        }
        var first = gate.RunAsync(false, "skipped", token => Work("long", token), CancellationToken.None);
        Check(gate.IsRunning && await gate.RunAsync(false, "skipped", token => Work("auto", token), CancellationToken.None) == "skipped", "automatic search is skipped while another one runs");
        var user = await gate.RunAsync(true, "skipped", token => Work("user", token), CancellationToken.None);
        var stopped = false; try { await first; } catch (OperationCanceledException) { stopped = true; }
        Check(user == "user" && stopped && peak == 1 && !gate.IsRunning, "user search stops the running one and never overlaps it");
        var last = gate.RunAsync(false, "skipped", token => Work("long", token), CancellationToken.None); gate.Cancel();
        stopped = false; try { await last; } catch (OperationCanceledException) { stopped = true; }
        Check(stopped && await gate.RunAsync(false, "skipped", token => Work("next", token), CancellationToken.None) == "next", "cancelled gate can be used again");
    }

    private static void Microphone()
    {
        Check(MicTransmission.FromCommandLine("scrcpy.exe \"--client-audio-source=audio=Mic\"") == MicState.Sending, "client audio option means the microphone is being sent");
        Check(MicTransmission.FromCommandLine("scrcpy.exe --max-size=1440") == MicState.NotSending, "session without the option does not send");
        Check(MicTransmission.FromCommandLine("scrcpy.exe --list-client-audio-sources") == MicState.NotSending, "listing devices is not sending");
        Check(MicTransmission.FromCommandLine("") == MicState.Unknown && MicTransmission.FromCommandLine(null) == MicState.Unknown, "unreadable command line is unknown, never off");
        Check(MicTransmission.UsesClientAudio(["--client-audio-source", "x"]) && !MicTransmission.UsesClientAudio(["--audio-source=mic"]), "launch arguments decide the scrcpy build");

        MicSession sending = new(10, 1, MicState.Sending), quiet = new(20, 2, MicState.NotSending), unknown = new(30, 3, MicState.Unknown);
        var stillOn = MicTransmission.Describe(false, [sending]);
        Check(stillOn.Tone == MicTone.Warning && stillOn.Text.Contains("보내는 중") && stillOn.ShowStop, "turning the setting off while a session sends must not look off");
        var second = MicTransmission.Describe(false, MicTransmission.Merge([sending, quiet], [quiet]));
        Check(second.ShowStop && second.Text.Contains("보내는 중"), "a newer session without the microphone does not hide the older sending one");
        Check(MicTransmission.Describe(true, [sending, sending with { Pid = 11 }]).Text.Contains("2개"), "number of sending windows is shown");
        Check(stillOn.Detail.Contains("음소거"), "phone mute limitation is explained");

        foreach (var setting in new[] { true, false })
        {
            Check(MicTransmission.Describe(setting, null).Text == "마이크 상태 모름", "failed probe is reported as unknown");
            Check(MicTransmission.Describe(setting, [unknown, quiet]).Text == "마이크 상태 모름", "unreadable session is reported as unknown");
            Check(!MicTransmission.Describe(setting, null).Text.Contains("꺼짐"), "unknown never says off");
        }
        Check(MicTransmission.Describe(false, []).Text == "마이크 꺼짐" && MicTransmission.Describe(false, [quiet]).Tone == MicTone.Off, "off only when every session is known not to send");
        Check(MicTransmission.Describe(true, [quiet]).Text.StartsWith("마이크 꺼짐") && !MicTransmission.Describe(true, []).ShowStop, "setting alone does not claim to be sending");

        Check(MicTransmission.Merge(null, []) is null && MicTransmission.Merge(null, [quiet]) is null, "failed probe cannot prove that nothing sends");
        Check(MicTransmission.Merge(null, [sending]) is [{ State: MicState.Sending }], "own sending session is known without a probe");
        Check(MicTransmission.Merge([sending], [sending with { State = MicState.Unknown }]) is [{ State: MicState.Unknown }], "own session failure overrides its command line");
        Check(MicTransmission.StopTargets([sending, quiet, unknown]) is [{ Pid: 10 }], "stop closes only sending windows");
        Check(MicTransmission.StopTargets([quiet, unknown]) is [{ Pid: 30 }] && MicTransmission.StopTargets([quiet]).Count == 0, "unknown windows can be closed, quiet ones never");

        Check(MicTransmission.ReportsMicFailure("ERROR: Could not read client audio: I/O error") && MicTransmission.ReportsMicFailure("ERROR: Could not open audio device 'x'"), "microphone failure is recognised");
        Check(!MicTransmission.ReportsMicFailure("INFO: Renderer: direct3d11") && !MicTransmission.ReportsMicFailure("ERROR: Device disconnected"), "unrelated output is ignored");
        Check(!MicTransmission.ShowButton(false, false, []) && !MicTransmission.ShowButton(false, false, null), "button is hidden without the modified scrcpy");
        Check(MicTransmission.ShowButton(true, false, []) && MicTransmission.ShowButton(false, true, []) && MicTransmission.ShowButton(false, false, [sending]), "button is shown whenever there is something to turn on or off");
    }
}

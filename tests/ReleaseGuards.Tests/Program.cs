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
            await Task.CompletedTask;
            Console.WriteLine($"PASS: {_assertions} assertions");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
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

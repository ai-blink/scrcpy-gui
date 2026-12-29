namespace ScrcpyGui;

internal enum MicState { NotSending, Sending, Unknown }

internal enum MicTone { Off, Sending, Warning }

// 살아 있는 scrcpy 프로세스 하나. Started는 PID가 재사용됐을 때 다른 프로세스를 닫지 않기 위한 확인값이다.
internal sealed record MicSession(int Pid, long Started, MicState State);

internal sealed record MicView(string Text, string Detail, MicTone Tone, bool ShowStop, string StopText);

// PC 마이크가 실제로 나가고 있는지의 판단만 모은다. 확인하지 못한 것은 «꺼짐»이 아니라 Unknown으로 둔다.
internal static class MicTransmission
{
    internal const string MuteNotice = "전화 앱의 음소거로는 PC 마이크 소리가 꺼지지 않습니다.";

    internal static bool UsesClientAudio(IEnumerable<string> arguments) =>
        arguments.Any(argument => argument.StartsWith("--client", StringComparison.Ordinal));

    // 다른 권한으로 실행돼 명령줄을 읽지 못하면 빈 문자열이 온다.
    internal static MicState FromCommandLine(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return MicState.Unknown;
        return commandLine.Contains("--client", StringComparison.Ordinal) ? MicState.Sending : MicState.NotSending;
    }

    // 수정판 scrcpy는 마이크를 열거나 읽지 못해도 미러링을 계속한다. 그때는 보내는지 확신할 수 없다.
    internal static bool ReportsMicFailure(string line) =>
        line.Contains("ERROR", StringComparison.Ordinal)
        && new[] { "audio", "codec", "resampler", "encoder", "stream info", "frame" }.Any(word => line.Contains(word, StringComparison.OrdinalIgnoreCase));

    // 이 앱이 띄운 세션(own)은 직접 아는 상태를 우선하고, 나머지는 찾은 프로세스의 상태를 쓴다.
    // found == null 은 프로세스 확인 자체를 못 했다는 뜻이라 전체 상태도 모르는 것으로 본다.
    internal static IReadOnlyList<MicSession>? Merge(IReadOnlyCollection<MicSession>? found, IReadOnlyCollection<MicSession> own)
    {
        if (found is null) return own.Any(session => session.State == MicState.Sending) ? own.ToArray() : null;
        return own.Concat(found.Where(session => own.All(known => known.Pid != session.Pid))).ToArray();
    }

    internal static MicView Describe(bool settingOn, IReadOnlyList<MicSession>? sessions)
    {
        if (sessions is null)
            return new("마이크 상태 모름", "PC 마이크를 보내고 있는지 확인하지 못했습니다.", MicTone.Warning, false, "");

        var sending = sessions.Count(session => session.State == MicState.Sending);
        var unknown = sessions.Count(session => session.State == MicState.Unknown);
        if (sending > 0)
        {
            var count = sending > 1 ? $" · 창 {sending}개" : "";
            return new((settingOn ? "마이크 보내는 중" : "마이크 아직 보내는 중") + count,
                (settingOn ? "" : "설정은 껐지만 이미 떠 있는 미러링 창이 PC 마이크를 계속 보냅니다. ") + "지금 끄려면 «마이크 전송 끊기»를 누르세요. " + MuteNotice,
                settingOn ? MicTone.Sending : MicTone.Warning, true, "마이크 전송 끊기");
        }
        if (unknown > 0)
            return new("마이크 상태 모름",
                $"미러링 창 {unknown}개가 PC 마이크를 보내는지 확인하지 못했습니다. 확실히 끄려면 그 창을 닫으세요. " + MuteNotice,
                MicTone.Warning, true, "모르는 창 닫기");
        return settingOn
            ? new("마이크 꺼짐 · 다음 실행부터 켜짐", "지금은 보내지 않습니다. 새로 실행하면 PC 마이크를 폰으로 보냅니다. " + MuteNotice, MicTone.Off, false, "")
            : new("마이크 꺼짐", "PC 마이크를 폰으로 보내지 않습니다.", MicTone.Off, false, "");
    }

    // 끊기 대상: 보내는 창이 있으면 그 창들만, 없으면 모르는 창. 보내지 않는 창은 닫지 않는다.
    internal static IReadOnlyList<MicSession> StopTargets(IReadOnlyList<MicSession>? sessions)
    {
        if (sessions is null) return [];
        var wanted = sessions.Any(session => session.State == MicState.Sending) ? MicState.Sending : MicState.Unknown;
        return sessions.Where(session => session.State == wanted).ToArray();
    }

    // 수정판이 없으면 켤 수 없으므로 숨기되, 이미 보내고 있거나 모르는 창이 있거나 설정이 켜져 있으면 끌 수 있게 보인다.
    internal static bool ShowButton(bool micBuildAvailable, bool settingOn, IReadOnlyList<MicSession>? sessions) =>
        micBuildAvailable || settingOn || StopTargets(sessions).Count > 0;
}

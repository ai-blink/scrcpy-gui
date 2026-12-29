using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ScrcpyGui;

// 설정 파일 읽기 결과. MayWrite가 false면 원본을 지키기 위해 이번 실행 동안 그 파일에 쓰지 않는다.
internal sealed record SettingsLoad(JsonObject Value, bool MayWrite, string? Problem);

internal static class SettingsFile
{
    // 파일이 없을 때만 «처음 실행»으로 본다. 읽기에 실패한 파일을 빈 설정으로 여기고 덮어쓰면 프리셋과 기기 기록을 잃는다.
    internal static SettingsLoad Load(string path, DateTime now)
    {
        if (!File.Exists(path)) return new([], true, null);
        var name = Path.GetFileName(path);
        string text;
        try { text = ReadText(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new([], false, $"{name}을(를) 읽지 못했습니다. 기존 파일은 그대로 두며, 이번 실행에서 바꾼 내용은 이 파일에 저장하지 않습니다. 앱을 다시 켜 보세요. ({ex.Message})");
        }
        try
        {
            if (JsonNode.Parse(text) is JsonObject value)
            {
                _ = value.Count; // 중복 키 같은 지연된 오류도 여기서 드러낸다.
                return new(value, true, null);
            }
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException) { }

        var kept = $"{path}.damaged-{now:yyyyMMdd-HHmmss}";
        try
        {
            File.Copy(path, kept, false);
            return new([], true, $"{name}의 내용이 손상돼 기본값으로 시작합니다. 원래 파일은 {Path.GetFileName(kept)}(으)로 남겨 두었습니다.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new([], false, $"{name}의 내용이 손상됐고 따로 남겨 두지도 못했습니다. 기존 파일은 그대로 두며, 이번 실행에서 바꾼 내용은 이 파일에 저장하지 않습니다. ({ex.Message})");
        }
    }

    // 백신 검사처럼 잠깐 잠긴 경우를 위해 짧게 몇 번 다시 읽는다.
    private static string ReadText(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                return reader.ReadToEnd();
            }
            catch (IOException) when (attempt < 4) { Thread.Sleep(100); }
        }
    }
}

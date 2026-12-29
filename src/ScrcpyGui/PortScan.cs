using System.Net;
using System.Threading.Channels;

namespace ScrcpyGui;

// 무선 디버깅 포트 검색의 순서·취소 판단. 소켓과 adb는 호출하는 쪽이 함수로 넘긴다.
internal static class PortScan
{
    // 열린 포트를 찾는 즉시 tryConnect로 넘기고, 하나라도 성공하면 나머지 검색을 멈춘다.
    // tryConnect는 한 번에 하나씩 호출한 쪽의 문맥(UI 스레드)에서 돈다. 취소되면 OperationCanceledException을 던진다.
    internal static async Task<int?> FindAsync(IEnumerable<int> ports, int parallelism,
        Func<int, CancellationToken, Task<bool>> isOpen, Func<int, CancellationToken, Task<bool>> tryConnect, CancellationToken cancellation)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var open = Channel.CreateUnbounded<int>();
        var scan = Task.Run(async () =>
        {
            try
            {
                await Parallel.ForEachAsync(ports, new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = stop.Token },
                    async (port, token) => { if (await isOpen(port, token)) open.Writer.TryWrite(port); });
            }
            finally { open.Writer.TryComplete(); }
        });
        try
        {
            await foreach (var port in open.Reader.ReadAllAsync(cancellation))
                if (await tryConnect(port, cancellation)) return port;
            await scan;
            return null;
        }
        finally
        {
            stop.Cancel();
            try { await scan; } catch (OperationCanceledException) { }
        }
    }

    // 못 찾을 때마다 자동 검색 간격을 30초에서 최대 10분까지 늘린다.
    internal static TimeSpan RetryDelay(int failures) => TimeSpan.FromSeconds(Math.Min(600, 30 * Math.Pow(2, Math.Clamp(failures - 1, 0, 10))));

    internal static bool SameSubnet(IPAddress local, IPAddress mask, IPAddress host)
    {
        byte[] a = local.GetAddressBytes(), m = mask.GetAddressBytes(), b = host.GetAddressBytes();
        return a.Length == 4 && m.Length == 4 && b.Length == 4 && m.Any(part => part != 0)
            && Enumerable.Range(0, 4).All(i => (a[i] & m[i]) == (b[i] & m[i]));
    }

    // 같은 IP라도 다른 Wi-Fi에서는 다른 사람의 기기일 수 있다. 자동 검색은 그 폰이 붙었던 네트워크에서만 하고,
    // 네트워크 기록이 없는 옛 항목은 사용자가 «기기 찾기»를 눌렀을 때만 찾는다.
    internal static bool MayScan(bool userRequested, string recordedNetwork, string? currentNetwork) =>
        userRequested || (recordedNetwork.Length > 0 && recordedNetwork == currentNetwork);
}

// 한 번에 하나만 도는 작업. 자동 검색은 이미 도는 검색이 있으면 건너뛰고, 사용자가 누른 검색은 앞선 검색을 멈추고 이어받는다.
// 필드를 잠그지 않으므로 한 스레드 문맥(UI)에서만 호출한다.
internal sealed class ExclusiveRun
{
    private CancellationTokenSource? _cancellation;
    private Task? _running;

    internal bool IsRunning => _running is not null;
    internal void Cancel() => _cancellation?.Cancel();

    internal async Task<T> RunAsync<T>(bool takeOver, T skipped, Func<CancellationToken, Task<T>> work, CancellationToken outer)
    {
        while (_running is { } running)
        {
            if (!takeOver) return skipped;
            _cancellation?.Cancel();
            await running;
        }
        outer.ThrowIfCancellationRequested();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(outer);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _cancellation = cancellation; _running = done.Task;
        try { return await work(cancellation.Token); }
        finally { _cancellation = null; _running = null; done.SetResult(); }
    }
}

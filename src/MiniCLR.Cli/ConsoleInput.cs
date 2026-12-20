using System.Runtime.ExceptionServices;

namespace MiniCLR.Cli;

internal sealed class ConsoleInput(TextReader source)
{
    private readonly SemaphoreSlim _reader = new(1, 1);
    private Task<(string? Line, ExceptionDispatchInfo? Error)>? _pending;

    public async ValueTask<string?> ReadLineAsync(CancellationToken cancellation)
    {
        await _reader.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            cancellation.ThrowIfCancellationRequested();
            // Console.In 的读取可能阻塞；取消等待时保留这次读取，供下一个请求使用。
            _pending ??= Task.Run(ReadLine);
            var result = await _pending.WaitAsync(cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            _pending = null;
            result.Error?.Throw();
            return result.Line;
        }
        finally
        {
            _reader.Release();
        }
    }

    private (string? Line, ExceptionDispatchInfo? Error) ReadLine()
    {
        try { return (source.ReadLine(), null); }
        catch (Exception error) { return (null, ExceptionDispatchInfo.Capture(error)); }
    }
}

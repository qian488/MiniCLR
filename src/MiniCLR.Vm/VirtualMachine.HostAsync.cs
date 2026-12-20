using System.Threading.Channels;
using MiniCLR.Core.Bytecode;
using MiniCLR.Runtime;

namespace MiniCLR.Vm;

public sealed partial class VirtualMachine
{
    private const int TokenCanceledSlot = HeapLayout.HeaderSlots;

    private sealed class HostScheduler
    {
        public Channel<HostCompletion> Completions { get; } = Channel.CreateUnbounded<HostCompletion>(
            new UnboundedChannelOptions { SingleReader = true });
        public Dictionary<ObjectRef, HostOperation> Pending { get; } = new();
        public Dictionary<ObjectRef, LinkedList<HostOperation>> Tokens { get; } = new();

        public void Add(HostOperation operation)
        {
            Pending.Add(operation.Task, operation);
            if (operation.Token.IsNull) return;
            if (!Tokens.TryGetValue(operation.Token, out var operations))
            {
                operations = new LinkedList<HostOperation>();
                Tokens.Add(operation.Token, operations);
            }
            operation.CancellationNode = operations.AddLast(operation);
        }

        public void Remove(HostOperation operation)
        {
            Pending.Remove(operation.Task);
            if (operation.CancellationNode is not { } node) return;
            var operations = node.List!;
            operations.Remove(node);
            operation.CancellationNode = null;
            if (operations.Count == 0) Tokens.Remove(operation.Token);
        }

        public void Close()
        {
            Completions.Writer.TryComplete();
            while (Completions.Reader.TryRead(out _)) { }
        }
    }

    private sealed class HostOperation(ObjectRef task, ObjectRef token)
    {
        public ObjectRef Task { get; } = task;
        public ObjectRef Token { get; } = token;
        public CancellationTokenSource Source { get; } = new();
        public LinkedListNode<HostOperation>? CancellationNode { get; set; }
        public Task? Observation { get; set; }
    }

    private readonly record struct HostCompletion(HostOperation Operation, string? Result, Exception? Fault);

    private bool IsCancellationRequested(ObjectRef token) => _memory.Heap.GetSlot(token, TokenCanceledSlot) != 0;

    private void CancelToken(ObjectRef token)
    {
        if (IsCancellationRequested(token)) return;
        _memory.Heap.SetSlot(token, TokenCanceledSlot, 1);
        if (_asyncScheduler is not { Host: { } host } scheduler) return;

        DrainHostCompletions(scheduler);
        if (!host.Tokens.TryGetValue(token, out var operations)) return;
        while (operations.First is { Value: var operation })
        {
            host.Remove(operation);
            CompleteTask(scheduler, operation.Task, CreateException(RuntimeExceptionKind.OperationCanceled));
            _ = CancelHostOperationAsync(operation);
        }
        MaybeCollect();
    }

    private static async Task CancelHostOperationAsync(HostOperation operation)
    {
        // 宿主的回调可能阻塞或抛出异常。脚本取消不等待这些回调。
        try { await operation.Source.CancelAsync().ConfigureAwait(false); }
        catch (AggregateException) { }
        await operation.Observation!.ConfigureAwait(false);
        operation.Source.Dispose();
    }

    private ObjectRef StartHostTask(ExecutableMethod method, ObjectRef token, int? milliseconds)
    {
        if (milliseconds < -1)
        {
            throw new VmRuntimeException(RuntimeExceptionKind.IndexOutOfRange, "Task.Delay 的时间必须大于等于 -1 毫秒。");
        }

        var scheduler = _asyncScheduler ??= new AsyncScheduler();
        EnsureStack(method.ParameterSlotCounts.Length == 0 ? 1 : 0);
        var task = AllocateTask(scheduler, method.HostTaskTypeIndex);
        if (!token.IsNull && IsCancellationRequested(token))
        {
            CompleteTask(scheduler, task, CreateException(RuntimeExceptionKind.OperationCanceled));
            return task;
        }

        if (milliseconds == 0)
        {
            CompleteTask(scheduler, task, ObjectRef.Null);
            return task;
        }

        var operation = new HostOperation(task, token);
        ValueTask<string?> pending;
        try
        {
            var cancellation = operation.Source.Token;
            if (milliseconds is { } delay)
            {
                pending = DelayAsync(delay, cancellation);
            }
            else if (_options.AsyncReadLine is not { } readLine)
            {
                throw new InvalidOperationException("宿主未配置 Task.ReadLine 输入。");
            }
            else if (_blocksHostThread && SynchronizationContext.Current is not null)
            {
                pending = new ValueTask<string?>(Task.Run(async () => await readLine(cancellation).ConfigureAwait(false)));
            }
            else
            {
                pending = readLine(cancellation);
            }
        }
        catch (Exception exception)
        {
            FinishHostOperation(scheduler, new HostCompletion(operation, null, exception));
            return task;
        }

        if (pending.IsCompleted)
        {
            FinishHostOperation(scheduler, ReadHostCompletionAsync(operation, pending).GetAwaiter().GetResult());
        }
        else
        {
            var host = scheduler.Host ??= new HostScheduler();
            host.Add(operation);
            operation.Observation = PostHostCompletionAsync(host.Completions.Writer, operation, pending);
        }
        return task;
    }

    private static async ValueTask<string?> DelayAsync(int milliseconds, CancellationToken token)
    {
        await Task.Delay(milliseconds, token).ConfigureAwait(false);
        return null;
    }

    private static async ValueTask<HostCompletion> ReadHostCompletionAsync(HostOperation operation, ValueTask<string?> pending)
    {
        try { return new HostCompletion(operation, await pending.ConfigureAwait(false), null); }
        catch (Exception exception) { return new HostCompletion(operation, null, exception); }
    }

    private static async Task PostHostCompletionAsync(
        ChannelWriter<HostCompletion> writer, HostOperation operation, ValueTask<string?> pending)
    {
        var completion = await ReadHostCompletionAsync(operation, pending).ConfigureAwait(false);
        writer.TryWrite(completion);
    }

    private void DrainHostCompletions(AsyncScheduler scheduler)
    {
        if (scheduler.Host is not { } host) return;
        var completed = false;
        while (host.Completions.Reader.TryRead(out var completion))
        {
            var operation = completion.Operation;
            if (!host.Pending.TryGetValue(operation.Task, out var pending) || !ReferenceEquals(operation, pending)) continue;
            host.Remove(operation);
            FinishHostOperation(scheduler, completion);
            completed = true;
        }
        if (completed) MaybeCollect();
    }

    private void FinishHostOperation(AsyncScheduler scheduler, HostCompletion completion)
    {
        var operation = completion.Operation;
        operation.Source.Dispose();
        var exception = completion.Fault switch
        {
            null => ObjectRef.Null,
            OperationCanceledException => CreateException(RuntimeExceptionKind.OperationCanceled),
            var fault => CreateException(RuntimeExceptionKind.User, fault.Message),
        };
        if (completion.Result is { } result)
        {
            _memory.Heap.SetSlot(operation.Task, TaskResultSlot, _memory.NewString(result).Index);
        }
        CompleteTask(scheduler, operation.Task, exception);
    }
}

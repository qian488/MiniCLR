using MiniCLR.Core.Bytecode;
using MiniCLR.Runtime;

namespace MiniCLR.Vm;

public sealed partial class VirtualMachine
{
    private const int TaskStateSlot = HeapLayout.HeaderSlots;
    private const int TaskExceptionSlot = TaskStateSlot + 1;
    private const int TaskResultSlot = TaskExceptionSlot + 1;

    private AsyncScheduler? _asyncScheduler;

    private enum AsyncTaskState
    {
        Pending,
        Succeeded,
        Faulted,
    }

    private sealed class AsyncFiber(ObjectRef task, CallStack frames, int[] stack, bool[] references)
    {
        public ObjectRef Task { get; } = task;
        public CallStack Frames { get; } = frames;
        public int[] Stack { get; set; } = stack;
        public bool[] References { get; set; } = references;
        public int StackDepth { get; set; }
        public Stack<FinallyContinuation>? Finally { get; set; }
        public int SourceLine { get; set; }
        public int SourceColumn { get; set; }
        public AsyncFiber? Caller { get; set; }
    }

    private sealed class AsyncScheduler
    {
        public AsyncFiber? Current;
        public bool SwitchRequested;
        public HashSet<AsyncFiber> Fibers { get; } = new();
        public HashSet<ObjectRef> PendingTasks { get; } = new();
        public Dictionary<ObjectRef, List<AsyncFiber>> Waiters { get; } = new();
        public Queue<(AsyncFiber? Fiber, ObjectRef Yield)> Ready { get; } = new();
        public HostScheduler? Host { get; set; }
    }

    private bool TryContinueExecution()
    {
        if (_asyncScheduler is not { } scheduler)
        {
            return _callStack.Count > 0 || TryPushStartupFrame();
        }

        if (!scheduler.SwitchRequested && (_callStack.Count > 0 || TryPushStartupFrame())) return true;

        if (scheduler.Current is { } current)
        {
            if (_callStack.Count > 0)
            {
                SaveFiber(current);
            }
            else
            {
                scheduler.Fibers.Remove(current);
            }

            if (current.Caller is { } caller)
            {
                current.Caller = null;
                ActivateFiber(scheduler, caller);
                if (Top.PendingDelegateInvocation is { WaitingForTarget: true } invocation)
                {
                    ResumeMulticastInvocation(Top, invocation);
                }
                return true;
            }

            scheduler.Current = null;
        }

        DrainHostCompletions(scheduler);
        while (scheduler.Ready.TryDequeue(out var work))
        {
            if (work.Fiber is { } fiber)
            {
                ActivateFiber(scheduler, fiber);
                return true;
            }

            CompleteTask(scheduler, work.Yield, ObjectRef.Null);
        }

        if (scheduler.Host is { Pending.Count: > 0 }) return false;

        if (scheduler.PendingTasks.Count > 0)
        {
            throw new VmRuntimeException(RuntimeExceptionKind.InvalidCast, "异步任务停止推进，所有剩余任务都在等待未完成的任务。");
        }

        scheduler.Host?.Close();
        _asyncScheduler = null;
        return false;
    }

    private void StartAsyncCall(ExecutableMethod method)
    {
        var arguments = method.AbsoluteArgumentSlots;
        var start = _sp - arguments;
        var initialDepth = (long)arguments + method.LocalSlotCount;
        if (initialDepth > _options.MaxStackSlots)
        {
            throw new VmRuntimeException(RuntimeExceptionKind.StackOverflow, "异步方法帧超过求值栈容量。");
        }

        if (ActiveCallDepth() >= _options.MaxCallDepth)
        {
            throw new VmRuntimeException(RuntimeExceptionKind.StackOverflow, "调用栈深度超过 " + _options.MaxCallDepth + "。");
        }

        var scheduler = _asyncScheduler ??= new AsyncScheduler();
        var parent = GetCurrentFiber(scheduler);
        var size = Math.Max(arguments, Math.Min(16, _options.MaxStackSlots));
        var stack = new int[size];
        var references = new bool[size];
        Array.Copy(_stack, start, stack, 0, arguments);
        Array.Copy(_stackReferences, start, references, 0, arguments);

        // 任务引用先写入调用方，再切换到任务的独立帧和槽位。
        EnsureStack(arguments == 0 ? 1 : 0);
        var task = AllocateTask(scheduler, method.AsyncTaskTypeIndex);
        _sp = start;
        PushRef(task);
        SaveFiber(parent);
        var child = new AsyncFiber(task, new CallStack(), stack, references)
        {
            StackDepth = arguments,
            Caller = parent,
        };
        scheduler.Fibers.Add(child);
        ActivateFiber(scheduler, child);
        PushFrame(method, arguments, returnPc: -1, stackBase: 0, isEntry: false);
        MaybeCollect();
    }

    private int ActiveCallDepth()
    {
        var depth = _callStack.Count;
        for (var caller = _asyncScheduler?.Current?.Caller; caller is not null; caller = caller.Caller)
        {
            depth += caller.Frames.Count;
        }
        return depth;
    }

    private void AbandonAsyncWork()
    {
        if (_asyncScheduler is not { } scheduler) return;
        if (scheduler.Host is { } host)
        {
            host.Close();
            foreach (var operation in host.Pending.Values)
            {
                operation.CancellationNode = null;
                _ = CancelHostOperationAsync(operation);
            }
        }
        foreach (var fiber in scheduler.Fibers)
        {
            if (ReferenceEquals(fiber.Frames, _callStack)) continue;
            foreach (var frame in fiber.Frames.Frames)
            {
                frame.PendingDelegateInvocation?.Targets.Dispose();
                _framesProducingObject.Remove(frame);
            }
        }
        _asyncScheduler = null;
    }

    private ObjectRef AllocateTask(AsyncScheduler scheduler, int typeIndex)
    {
        var type = TypeAt(typeIndex);
        if (!type.IsTask)
        {
            throw new VmRuntimeException(RuntimeExceptionKind.InvalidCast, "异步方法的返回类型不是 Task。");
        }
        var task = _memory.Heap.Allocate(typeIndex, 0, 2 + type.TaskResultSlotCount);
        scheduler.PendingTasks.Add(task);
        return task;
    }

    private void YieldTask(int typeIndex)
    {
        var scheduler = _asyncScheduler ??= new AsyncScheduler();
        EnsureStack(1);
        var task = AllocateTask(scheduler, typeIndex);
        scheduler.Ready.Enqueue((null, task));
        PushRef(task);
        MaybeCollect();
    }

    private void AwaitTask(Frame frame, int resultSlots)
    {
        frame.RetryingAwait = false;
        var task = PeekRef();
        CheckNonNull(task);
        var heap = _memory.Heap;
        var type = TypeAt(ObjectTypeIndexOf(task));
        if (!type.IsTask || (resultSlots != 0 && type.TaskResultSlotCount != resultSlots))
        {
            throw new VmRuntimeException(RuntimeExceptionKind.InvalidCast, "await 的任务类型与返回槽位数不匹配。");
        }

        var state = (AsyncTaskState)heap.GetSlot(task, TaskStateSlot);
        if (state == AsyncTaskState.Pending)
        {
            var scheduler = _asyncScheduler ??= new AsyncScheduler();
            var fiber = GetCurrentFiber(scheduler);
            if (!scheduler.Waiters.TryGetValue(task, out var waiters))
            {
                waiters = new List<AsyncFiber>();
                scheduler.Waiters.Add(task, waiters);
            }
            waiters.Add(fiber);
            frame.Pc--;
            frame.RetryingAwait = true;
            scheduler.SwitchRequested = true;
            return;
        }

        PopRef();
        if (state == AsyncTaskState.Faulted)
        {
            var exception = new ObjectRef(heap.GetSlot(task, TaskExceptionSlot));
            ThrowException(exception, _lastInstructionSourceLine, _lastInstructionSourceColumn);
            return;
        }

        for (var i = 0; i < resultSlots; i++)
        {
            PushSlot(heap.GetSlot(task, TaskResultSlot + i), type.TaskResultReferences.Contains(i));
        }
    }

    private void CompleteAsyncMethod(int resultSlots, ObjectRef exception)
    {
        var scheduler = _asyncScheduler!;
        var task = scheduler.Current!.Task;
        var heap = _memory.Heap;
        var start = _sp - resultSlots;
        for (var i = 0; i < resultSlots; i++)
        {
            heap.SetSlot(task, TaskResultSlot + i, _stack[start + i]);
        }
        _sp = 0;
        CompleteTask(scheduler, task, exception);
        scheduler.SwitchRequested = true;
    }

    private void CompleteTask(AsyncScheduler scheduler, ObjectRef task, ObjectRef exception)
    {
        var heap = _memory.Heap;
        heap.SetSlot(task, TaskExceptionSlot, exception.Index);
        heap.SetSlot(task, TaskStateSlot, (int)(exception.IsNull ? AsyncTaskState.Succeeded : AsyncTaskState.Faulted));
        scheduler.PendingTasks.Remove(task);
        if (scheduler.Waiters.Remove(task, out var waiters))
        {
            foreach (var waiter in waiters) scheduler.Ready.Enqueue((waiter, ObjectRef.Null));
        }
    }

    private AsyncFiber GetCurrentFiber(AsyncScheduler scheduler)
    {
        if (scheduler.Current is { } current) return current;
        var fiber = new AsyncFiber(ObjectRef.Null, _callStack, _stack, _stackReferences);
        scheduler.Current = fiber;
        scheduler.Fibers.Add(fiber);
        return fiber;
    }

    private void SaveFiber(AsyncFiber fiber)
    {
        fiber.Stack = _stack;
        fiber.References = _stackReferences;
        fiber.StackDepth = _sp;
        fiber.Finally = _pendingFinally;
        fiber.SourceLine = _lastInstructionSourceLine;
        fiber.SourceColumn = _lastInstructionSourceColumn;
    }

    private void ActivateFiber(AsyncScheduler scheduler, AsyncFiber fiber)
    {
        scheduler.Current = fiber;
        scheduler.SwitchRequested = false;
        _callStack = fiber.Frames;
        _stack = fiber.Stack;
        _stackReferences = fiber.References;
        _sp = fiber.StackDepth;
        _pendingFinally = fiber.Finally;
        _lastInstructionSourceLine = fiber.SourceLine;
        _lastInstructionSourceColumn = fiber.SourceColumn;
        UpdatePeakStackDepth();
    }
}

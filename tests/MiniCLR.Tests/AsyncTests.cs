using MiniCLR.Core;
using MiniCLR.Vm;

namespace MiniCLR.Tests;

[TestFixture]
public sealed class AsyncTests
{
    [Test]
    public void TasksStartEagerlyAndResumeInSchedulingOrder()
    {
        var output = TestHost.Run("""
            async Task<int> Work(string before, string after, int result) {
                print(before);
                await Task.Yield();
                print(after);
                return result;
            }
            Task<int> left = Work("a", "A", 2);
            Task<int> right = Work("b", "B", 3);
            print("|");
            print(await left + await right);
            """);
        Assert.That(output, Is.EqualTo("ab|AB5"));
    }

    [Test]
    public void AwaitingCompletedTaskKeepsItsWideResult()
    {
        var output = TestHost.Run("""
            async Task<float> Ready() { return 2.5; }
            async Task<float> Wrap() { return (await Ready()) + 1; }
            Task<float> task = Wrap();
            print(await task, await task);
            """);
        Assert.That(output, Is.EqualTo("3.53.5"));
    }

    [Test]
    public void GenericAsyncMethodsSpecializeValueAndReferenceResults()
    {
        var output = TestHost.Run("""
            async Task<T> Echo<T>(T value) { await Task.Yield(); return value; }
            Task<float> number = Echo(2.5);
            Task<string> text = Echo<string>("text");
            print(await number, await text);
            """);
        Assert.That(output, Is.EqualTo("2.5text"));
    }

    [Test]
    public void AwaitsGenericTasksThroughTheirNonGenericBaseType()
    {
        var output = TestHost.Run("""
            async Task<int> Work() { await Task.Yield(); return 42; }
            Task task = Work();
            await task;
            print(task is Task<int>);
            print(await (Task<int>)task);
            """);
        Assert.That(output, Is.EqualTo("true42"));
    }

    [Test]
    public void InterfaceAndDelegatesCanInvokeAsyncOverrides()
    {
        var output = TestHost.Run("""
            interface IWork { Task<int> Work(); }
            class Parent implements IWork { virtual async Task<int> Work() { return 1; } }
            class Child extends Parent { override async Task<int> Work() { await Task.Yield(); return 9; } }
            delegate Task<int> Delegate();
            Child child = new Child();
            Delegate method = child.Work;
            IWork view = child;
            print(await view.Work(), await method());
            """);
        Assert.That(output, Is.EqualTo("99"));
    }

    [Test]
    public void MultipleWaitersResumeAfterTheSameTaskCompletes()
    {
        var output = TestHost.Run("""
            async Task<int> Produce() { await Task.Yield(); return 7; }
            async Task Observe(Task<int> source, string label) { print(label, await source); }
            Task<int> source = Produce();
            Task first = Observe(source, "a");
            Task second = Observe(source, "b");
            await second;
            await first;
            """);
        Assert.That(output, Is.EqualTo("a7b7"));
    }

    [Test]
    public void AsyncLambdasCanSuspendAndReadCapturedValues()
    {
        var output = TestHost.Run("""
            delegate Task<int> Work(int amount);
            delegate Task Empty();
            int total = 39;
            Work work = async amount => { await Task.Yield(); return total + amount; };
            Empty empty = async () => await Task.Yield();
            await empty();
            print(await work(3));
            """);
        Assert.That(output, Is.EqualTo("42"));
    }

    [Test]
    public void MulticastAsyncDelegatesReturnTheLastTask()
    {
        var output = TestHost.Run("""
            delegate Task<int> Work();
            async Task<int> First() { print("a"); await Task.Yield(); print("A"); return 1; }
            async Task<int> Last() { print("b"); await Task.Yield(); print("B"); return 2; }
            Work combined = First;
            combined += Last;
            Task<int> result = combined();
            print("|");
            print(await result);
            """);
        Assert.That(output, Is.EqualTo("ab|AB2"));
    }

    [Test]
    public void AWaitingCycleReportsADiagnosticInsteadOfSpinning()
    {
        var program = TestHost.Compile("""
            class State { static Task first; static Task second; }
            async Task WaitFirst() { await Task.Yield(); await State.second; }
            async Task WaitSecond() { await State.first; }
            State.first = WaitFirst();
            State.second = WaitSecond();
            await State.first;
            """);
        var vm = new VirtualMachine(ImageBuilder.Build(program));
        var result = vm.Run();
        Assert.That(result.Success, Is.False);
        Assert.That(result.ErrorMessage, Does.Contain("异步任务停止推进"));
    }

    [Test]
    public void AwaitCanSuspendAnExceptionUnwindingThroughFinally()
    {
        var output = TestHost.Run("""
            async Task Fail() {
                try { throw new exception("boom"); }
                finally {
                    print("before");
                    await Task.Yield();
                    print("after");
                }
            }
            Task task = Fail();
            print("|");
            try { await task; } catch (exception e) { print(e.Message); }
            try { await task; } catch (exception e) { print(e.Message); }
            """);
        Assert.That(output, Is.EqualTo("before|afterboomboom"));
    }

    [Test]
    public void SuspendedFibersAndCompletedTaskPayloadsAreGcRoots()
    {
        var program = TestHost.Compile("""
            struct Text { int number; string value; }
            async Task<Text> Later(string text) {
                Text value = new Text() { number = 2, value = text };
                await Task.Yield();
                return value;
            }
            void Collect() {
                for (int i = 0; i < 100; i++) { int[] trash = new int[12]; }
            }
            Task<Text> task = Later("kept");
            Collect();
            await Task.Yield();
            Collect();
            Text result = await task;
            print(result.number, result.value);
            """);
        using var output = new StringWriter();
        var vm = new VirtualMachine(ImageBuilder.Build(program), new VirtualMachineOptions { Output = output, GcThresholdSlots = 32 });
        var result = vm.Run();
        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(result.CollectionCount, Is.GreaterThan(3));
        Assert.That(output.ToString(), Is.EqualTo("2kept"));
    }

    [Test]
    public void DebuggerCanResumeABreakpointInsideAnAsyncFiber()
    {
        var program = TestHost.Compile("""
            async Task<int> Work() { await Task.Yield(); return 42; }
            print(await Work());
            """);
        using var output = new StringWriter();
        var vm = new VirtualMachine(ImageBuilder.Build(program), new VirtualMachineOptions { Output = output });
        vm.SetDebugHook((_, frame, _) => frame.Method.Name.EndsWith(".Work", StringComparison.Ordinal)
            ? DebugHookResult.PauseBefore : DebugHookResult.Continue);
        Assert.That(vm.Run().Success, Is.True);
        Assert.That(vm.CurrentFrame?.Method.Name, Does.EndWith(".Work"));
        vm.CollectGarbage();
        vm.SetDebugHook(null);
        var execution = vm.Resume();
        Assert.That(execution.Success, Is.True, execution.ErrorMessage);
        Assert.That(output.ToString(), Is.EqualTo("42"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task PendingInputYieldsToReadyFibersAndSurvivesCollection(bool concurrentGc)
    {
        var program = TestHost.Compile("""
            async Task Work() { await Task.Yield(); print("ready"); }
            async Task Read() {
                string prefix = "|";
                Task<string> pending = Task.ReadLine();
                Work();
                print(prefix, await pending);
            }
            await Read();
            """);
        var input = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var output = new StringWriter();
        var vm = new VirtualMachine(ImageBuilder.Build(program), new VirtualMachineOptions
        {
            Output = output,
            AsyncReadLine = _ => new ValueTask<string?>(input.Task),
            GcThresholdSlots = 16,
            ConcurrentGcMinSlots = concurrentGc ? 16 : 0,
        });

        var execution = vm.RunAsync();
        Assert.That(execution.IsCompleted, Is.False);
        Assert.That(output.ToString(), Is.EqualTo("ready"));
        if (!concurrentGc) vm.CollectGarbage();
        input.SetResult("line");

        var result = await execution.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(result.Success, Is.True, result.ErrorMessage);
        if (concurrentGc) Assert.That(result.ConcurrentCollections, Is.Positive);
        Assert.That(output.ToString(), Is.EqualTo("ready|line"));
    }

    [Test]
    public async Task CancellationCompletesRequestsEvenIfHostDoesNotStopImmediately()
    {
        var program = TestHost.Compile("""
            CancellationToken token = CancellationToken.Create();
            Task<string> read = Task.ReadLine(token);
            Task delay = Task.Delay(-1, token);
            print(token.IsCancellationRequested());
            await Task.Yield();
            token.Cancel();
            token.Cancel();
            print(token.IsCancellationRequested());
            try { await read; } catch (exception e) { print(e.Message.Contains("OperationCanceledException")); }
            try { await delay; } catch (exception e) { print(e.Message.Contains("OperationCanceledException")); }
            try { token.ThrowIfCancellationRequested(); } catch (exception e) { print(e.Message.Contains("OperationCanceledException")); }
            """);
        var read = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var output = new StringWriter();
        var vm = new VirtualMachine(ImageBuilder.Build(program), new VirtualMachineOptions
        {
            Output = output,
            AsyncReadLine = cancellation =>
            {
                cancellation.Register(() => canceled.TrySetResult());
                return new ValueTask<string?>(read.Task);
            },
        });

        try
        {
            var result = await vm.RunAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(result.Success, Is.True, result.ErrorMessage);
            Assert.That(output.ToString(), Is.EqualTo("falsetruetruetruetrue"));
            await canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            read.TrySetResult("late result");
        }
    }

    [Test]
    public async Task CanceledTokenSkipsHostAndLeavesOtherRequestsUnchanged()
    {
        var program = TestHost.Compile("""
            CancellationToken token = CancellationToken.Create();
            token.Cancel();
            try { await Task.ReadLine(token); } catch (exception e) { print(e.Message.Contains("OperationCanceledException")); }
            delegate Task<string> Read();
            Read input = Task.ReadLine;
            print(await input(), await input() == null);
            await Task.Delay(2);
            """);
        var requests = 0;
        using var output = new StringWriter();
        var vm = new VirtualMachine(ImageBuilder.Build(program), new VirtualMachineOptions
        {
            Output = output,
            AsyncReadLine = _ => new ValueTask<string?>(++requests == 1 ? "line" : null),
        });

        var result = await vm.RunAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(output.ToString(), Is.EqualTo("truelinetrue"));
        Assert.That(requests, Is.EqualTo(2));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task HostErrorsPropagateThroughAwait(bool throwSynchronously)
    {
        var program = TestHost.Compile("""
            try { await Task.ReadLine(); } catch (exception e) { print(e.Message); }
            """);
        var input = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var output = new StringWriter();
        var vm = new VirtualMachine(ImageBuilder.Build(program), new VirtualMachineOptions
        {
            Output = output,
            AsyncReadLine = _ => throwSynchronously ? throw new IOException("input failed") : new ValueTask<string?>(input.Task),
        });

        var execution = vm.RunAsync();
        if (!throwSynchronously)
        {
            Assert.That(execution.IsCompleted, Is.False);
            input.SetException(new IOException("input failed"));
        }
        var result = await execution.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(output.ToString(), Is.EqualTo("input failed"));
    }

    [Test]
    public async Task AnUncaughtScriptErrorCancelsPendingHostOperations()
    {
        var program = TestHost.Compile("""
            Task.ReadLine();
            throw new exception("script failed");
            """);
        var input = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var vm = new VirtualMachine(ImageBuilder.Build(program), new VirtualMachineOptions
        {
            AsyncReadLine = cancellation =>
            {
                cancellation.Register(() => canceled.TrySetResult());
                return new ValueTask<string?>(input.Task.WaitAsync(cancellation));
            },
        });

        var result = await vm.RunAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(result.Success, Is.False);
        Assert.That(result.ErrorMessage, Does.Contain("script failed"));
        await canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task SynchronousRunWaitsForAsyncInputWithoutCapturingCallerContext()
    {
        var program = TestHost.Compile("""
            print(await Task.ReadLine());
            await Task.Delay(2);
            """);
        using var output = new StringWriter();
        var vm = new VirtualMachine(ImageBuilder.Build(program), new VirtualMachineOptions
        {
            Output = output,
            AsyncReadLine = async _ =>
            {
                Assert.That(SynchronizationContext.Current, Is.Null);
                await Task.Yield();
                return "line";
            },
        });

        var result = await Task.Run(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
            try { return vm.Run(); }
            finally { SynchronizationContext.SetSynchronizationContext(null); }
        }).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(output.ToString(), Is.EqualTo("line"));
    }

    [TestCase(DebugHookResult.PauseBefore)]
    [TestCase(DebugHookResult.PauseAfter)]
    public async Task DebugPauseReturnsWhileInputIsStillPending(DebugHookResult pause)
    {
        var program = TestHost.Compile("""
            Task<string> line = Task.ReadLine();
            await Task.Yield();
            print(await line);
            """);
        var input = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var output = new StringWriter();
        var vm = new VirtualMachine(ImageBuilder.Build(program), new VirtualMachineOptions
        {
            Output = output,
            AsyncReadLine = _ => new ValueTask<string?>(input.Task),
        });
        vm.SetDebugHook((_, _, instruction) => instruction.OpCode == MiniCLR.Core.Bytecode.OpCode.AwaitTask
            ? pause : DebugHookResult.Continue);

        var paused = await vm.RunAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(paused.Success, Is.True, paused.ErrorMessage);
        Assert.That(vm.CurrentFrame, Is.Not.Null);
        Assert.That(output.ToString(), Is.Empty);
        vm.SetDebugHook(null);

        var execution = vm.ResumeAsync();
        Assert.That(execution.IsCompleted, Is.False);
        input.SetResult("line");
        var result = await execution.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(output.ToString(), Is.EqualTo("line"));
    }

    [TestCase("async int Invalid() { return 1; }")]
    [TestCase("Task Invalid() { await Task.Yield(); return null; }")]
    [TestCase("await 1;")]
    [TestCase("async Task<int> Invalid() { await Task.Yield(); }")]
    [TestCase("async Task Invalid() { return 1; }")]
    [TestCase("async Task Invalid(ref int x) { return; }")]
    [TestCase("print(await Task.Yield());")]
    [TestCase("Task<int> counterfeit = new Task<int>();")]
    [TestCase("CancellationToken counterfeit = new CancellationToken();")]
    [TestCase("await Task.Delay(\"later\");")]
    [TestCase("delegate int Work(); Work value = async () => 1;")]
    public void InvalidAsyncProgramsProduceDiagnostics(string source)
    {
        var result = Compiler.Compile(source);
        Assert.That(result.Value, Is.Null);
        Assert.That(result.Diagnostics, Is.Not.Empty);
    }
}

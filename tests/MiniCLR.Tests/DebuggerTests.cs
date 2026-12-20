using System.Globalization;
using MiniCLR.Debugger;
using MiniCLR.Runtime;
using MiniCLR.Vm;

namespace MiniCLR.Tests;

/// <summary>阶段 9：调试器测试（断点、单步、变量检查、调用栈）。</summary>
[TestFixture]
public class DebuggerTests
{
    private const string Source = """
        class Calc
        {
            int total = 0;
            void Accumulate(int value)
            {
                total = total + value;
            }
        }

        Calc calc = new Calc();
        int i = 0;
        while (i < 3)
        {
            calc.Accumulate(i);
            i++;
        }
        print(calc.total);
        """;

    private static (DebugSession Session, VirtualMachine Vm) CreateSession(string source = Source, StringWriter? output = null)
    {
        var program = TestHost.Compile(source);
        var image = ImageBuilder.Build(program);
        var vm = new VirtualMachine(image, new VirtualMachineOptions
        {
            Output = output ?? new StringWriter(),
            MaxInstructions = 5_000_000,
        });

        return (new DebugSession(vm), vm);
    }

    [Test]
    public void BreakpointStopsExecutionAtSourceLine()
    {
        var (session, vm) = CreateSession();
        session.AddBreakpoint("<main>", 14);

        vm.Run();

        Assert.That(session.IsPaused, Is.True);
        Assert.That(session.Current, Is.Not.Null);
        Assert.That(session.Current!.Reason, Is.EqualTo(DebugPauseReason.Breakpoint));
        Assert.That(session.Current.Line, Is.EqualTo(14));
    }

    [Test]
    public void ContinueRunsToCompletion()
    {
        var (session, vm) = CreateSession();
        session.AddBreakpoint("<main>", 14);
        vm.Run();
        Assert.That(session.IsPaused, Is.True);

        session.ClearBreakpoints();
        var result = session.Continue();

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(session.IsPaused, Is.False);
    }

    [Test]
    public void StepInAdvancesByOneInstruction()
    {
        using var output = new StringWriter();
        var (session, vm) = CreateSession("int value = 41;\nprint(value + 1);", output);
        session.StepIn();
        vm.Run();

        Assert.That(session.IsPaused, Is.True);
        Assert.That(session.Current!.Reason, Is.EqualTo(DebugPauseReason.StepIn));
        var first = session.Current;
        session.StepIn();
        var result = vm.Resume();

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(session.Current!.Pc, Is.EqualTo(first.Pc + 1));
        Assert.That(session.Current.InstructionCount, Is.EqualTo(first.InstructionCount + 1));
        Assert.That(session.Current.Line, Is.EqualTo(first.Line));

        session.StepIn();
        vm.Resume();
        Assert.That(session.InspectVariables().Single(v => v.Name == "value").Value, Is.EqualTo("41"));
        Assert.That(session.Continue().Success, Is.True);
        Assert.That(output.ToString(), Is.EqualTo("42"));
    }

    [Test]
    public void StepOverStaysInCurrentFrame()
    {
        var (session, vm) = CreateSession();
        session.AddBreakpoint("<main>", 14);
        vm.Run();
        var depth = session.Current!.CallStack.Count;

        session.StepOver();
        var result = vm.Resume();

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(session.IsPaused, Is.True);
        Assert.That(session.Current!.Reason, Is.EqualTo(DebugPauseReason.StepOver));
        Assert.That(session.Current.Line, Is.EqualTo(15));
        Assert.That(session.Current.CallStack.Count, Is.EqualTo(depth));
    }

    [Test]
    public void StepOutStopsInCaller()
    {
        var (session, vm) = CreateSession();
        session.AddBreakpoint("Calc.Accumulate", 6);
        vm.Run();
        var depth = session.Current!.CallStack.Count;

        session.StepOut();
        var result = vm.Resume();

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(session.IsPaused, Is.True);
        Assert.That(session.Current!.Reason, Is.EqualTo(DebugPauseReason.StepOut));
        Assert.That(session.Current.MethodName, Is.EqualTo("<main>"));
        Assert.That(session.Current.CallStack.Count, Is.EqualTo(depth - 1));
    }

    [Test]
    public void ContinuingLineBreakpointRunsThroughACompletedCall()
    {
        using var output = new StringWriter();
        var (session, vm) = CreateSession("""
            class Calc { int Value() { return 7; } }
            Calc calc = new Calc();
            print(calc.Value());
            """, output);
        session.AddBreakpoint("<main>", 3);
        vm.Run();

        Assert.That(session.IsPaused, Is.True);
        Assert.That(session.Continue().Success, Is.True);
        Assert.That(session.IsPaused, Is.False);
        Assert.That(output.ToString(), Is.EqualTo("7"));
    }

    [Test]
    public void MethodBreakpointStopsOncePerInvocation()
    {
        var (session, vm) = CreateSession();
        session.AddMethodBreakpoint("Calc.Accumulate");
        var result = vm.Run();

        for (var i = 0; i < 3; i++)
        {
            Assert.That(session.IsPaused, Is.True);
            Assert.That(session.Current!.Pc, Is.Zero);
            result = session.Continue();
        }

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(session.IsPaused, Is.False);
        Assert.That(session.History, Has.Count.EqualTo(3));
    }

    [Test]
    public void InspectVariablesShowsParametersAndLocals()
    {
        var (session, vm) = CreateSession();
        session.AddBreakpoint("<main>", 17);
        vm.Run();

        var variables = session.InspectVariables();
        var names = variables.Select(v => v.Name).ToArray();

        Assert.That(names, Does.Contain("i"));
        Assert.That(names, Does.Contain("calc"));
    }

    [Test]
    public void InspectVariablesDereferencesRefParametersAndStructThis()
    {
        var (session, vm) = CreateSession("""
            struct Counter {
                int value;
                void Add(ref int change) {
                    print(change);
                    value += change;
                }
            }
            Counter c;
            c.value = 7;
            int amount = 3;
            c.Add(ref amount);
            """);
        session.AddBreakpoint("Counter.Add", 4);
        var run = vm.Run();

        Assert.That(run.Success, Is.True, run.ErrorMessage);
        Assert.That(session.IsPaused, Is.True);
        var variables = session.InspectVariables();
        Assert.That(variables.Single(variable => variable.Name == "this").Value, Is.EqualTo("7"));
        Assert.That(variables.Single(variable => variable.Name == "change").Value, Is.EqualTo("3"));
    }

    [Test]
    public void InspectVariablesDereferencesRefLocalWithoutShowingItsOffset()
    {
        var (session, vm) = CreateSession("""
            int number = 7;
            ref int alias = ref number;
            print(alias);
            """);
        session.AddBreakpoint("<main>", 3);
        var run = vm.Run();

        Assert.That(run.Success, Is.True, run.ErrorMessage);
        var alias = session.InspectVariables().Single(variable => variable.Name == "alias");
        Assert.That(alias.TypeName, Is.EqualTo("ref local"));
        Assert.That(alias.Value, Is.EqualTo("7"));
    }

    [Test]
    public void InspectVariablesReportsActualValues()
    {
        var (session, vm) = CreateSession();
        session.AddBreakpoint("<main>", 17);
        vm.Run();

        var i = session.InspectVariables().Single(v => v.Name == "i");

        Assert.That(i.Value, Is.EqualTo("3"));
    }

    [Test]
    public void CollectingWhilePausedPreservesDisplayedReferencesAndTheirValues()
    {
        using var output = new StringWriter();
        var (session, vm) = CreateSession("""
            class Texts { static string Saved = "static"; }
            string alias = Texts.Saved;
            string discard = "discard";
            string local = "local";
            discard = null;
            print(Texts.Saved);
            print(local);
            """, output);
        session.AddBreakpoint("<main>", 6);

        var paused = vm.Run();
        Assert.That(paused.Success, Is.True, paused.ErrorMessage);
        Assert.That(session.IsPaused, Is.True);
        Assert.That(output.ToString(), Is.Empty);

        var heap = vm.Memory.Heap;
        var localValue = session.InspectVariables().Single(v => v.Name == "local").Value;
        var staticValue = session.InspectStatics().Single().Value;
        var local = new ObjectRef(int.Parse(localValue, CultureInfo.InvariantCulture));
        var saved = new ObjectRef(int.Parse(staticValue, CultureInfo.InvariantCulture));
        var before = heap.EnumerateObjects().ToArray();
        Assert.That(before, Has.Length.EqualTo(3));
        Assert.That(before[0].Reference, Is.EqualTo(saved));
        Assert.That(before[2].Reference, Is.EqualTo(local));
        var discarded = before[1];
        Assert.That(heap.GetString(discarded.Reference), Is.EqualTo("discard"));
        var originalHeapSize = heap.HeapSize;

        Assert.That(vm.CollectGarbage(), Is.EqualTo(1));
        Assert.That(heap.HeapSize, Is.EqualTo(originalHeapSize - discarded.Slots));
        Assert.That(heap.IsAlive(discarded.Reference), Is.False);
        Assert.That(session.InspectVariables().Single(v => v.Name == "local").Value, Is.EqualTo(localValue));
        Assert.That(session.InspectStatics().Single().Value, Is.EqualTo(staticValue));
        Assert.That(heap.GetString(local), Is.EqualTo("local"));
        Assert.That(heap.GetString(saved), Is.EqualTo("static"));

        var resumed = session.Continue();
        Assert.That(resumed.Success, Is.True, resumed.ErrorMessage);
        Assert.That(session.IsPaused, Is.False);
        Assert.That(output.ToString(), Is.EqualTo("staticlocal"));
    }

    [Test]
    public void CallStackShowsNestedFrames()
    {
        var (session, vm) = CreateSession();
        session.AddBreakpoint("Calc.Accumulate", 6);
        vm.Run();

        Assert.That(session.IsPaused, Is.True);
        var stack = session.Current!.CallStack;
        Assert.That(stack, Is.Not.Empty);
        Assert.That(stack[0].MethodName, Does.Contain("Accumulate"));
        Assert.That(stack.Count, Is.GreaterThan(1), "应能看到调用方帧");
    }

    [Test]
    public void GlobalLineBreakpointMatchesAnyMethod()
    {
        var (session, vm) = CreateSession();
        session.AddGlobalBreakpoint(6);
        vm.Run();

        Assert.That(session.IsPaused, Is.True);
        Assert.That(session.Current!.Line, Is.EqualTo(6));
    }

    [Test]
    public void RemovingBreakpointLetsProgramFinish()
    {
        var (session, vm) = CreateSession();
        session.AddBreakpoint("<main>", 14);
        vm.Run();
        Assert.That(session.IsPaused, Is.True);

        Assert.That(session.RemoveBreakpoint("<main>", 14), Is.True);
        var result = session.Continue();

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(session.IsPaused, Is.False);
    }

    [Test]
    public void PauseHistoryIsRecorded()
    {
        var (session, vm) = CreateSession();
        session.AddBreakpoint("<main>", 14);
        vm.Run();
        session.Continue();

        Assert.That(session.History, Is.Not.Empty);
        Assert.That(session.History.All(s => s.Line > 0), Is.True);
    }

    [Test]
    public void DebuggedProgramProducesSameOutput()
    {
        const string source = """
            int s = 0;
            for (int i = 0; i < 5; i++)
            {
                s += i;
            }
            print(s);
            """;
        var program = TestHost.Compile(source);
        var image = ImageBuilder.Build(program);
        var output = new StringWriter();
        var vm = new VirtualMachine(image, new VirtualMachineOptions { Output = output });

        var session = new DebugSession(vm);
        session.AddGlobalBreakpoint(2);
        vm.Run();
        Assert.That(session.IsPaused, Is.True, "应命中循环头断点");

        // 循环头每轮都会命中：反复继续，直到程序结束。
        var guard = 0;
        while (session.IsPaused && guard++ < 100)
        {
            session.Continue();
        }

        Assert.That(session.IsPaused, Is.False);
        Assert.That(output.ToString(), Is.EqualTo("10"));
    }
}

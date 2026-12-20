using MiniCLR.Vm;

namespace MiniCLR.Tests;

[TestFixture]
public sealed class JitTests
{
    [Test]
    public void CompiledScalarMethodsMatchTheInterpreterAndCountInstructions()
    {
        var program = TestHost.Compile("""
            class Arithmetic {
                static int Compute(int left, int right) {
                    int value = left * right;
                    value = value + 7;
                    return value ^ 3;
                }
            }
            int i = 0;
            while (i < 10) { print(Arithmetic.Compute(i, 2)); i++; }
            """);
        var image = ImageBuilder.Build(program);
        using var interpretedOutput = new StringWriter();
        using var compiledOutput = new StringWriter();
        var interpreter = new VirtualMachine(image, new VirtualMachineOptions { EnableJit = false, Output = interpretedOutput });
        var jit = new VirtualMachine(image, new VirtualMachineOptions { EnableJit = true, Output = compiledOutput });

        var interpreted = interpreter.Run();
        var compiled = jit.Run();

        Assert.That(interpreted.Success, Is.True, interpreted.ErrorMessage);
        Assert.That(compiled.Success, Is.True, compiled.ErrorMessage);
        Assert.That(compiledOutput.ToString(), Is.EqualTo(interpretedOutput.ToString()));
        Assert.That(compiled.InstructionsExecuted, Is.EqualTo(interpreted.InstructionsExecuted));
        Assert.That(compiled.PeakStackSlots, Is.EqualTo(interpreted.PeakStackSlots));
        Assert.That(compiled.JitCalls, Is.EqualTo(10));
    }

    [Test]
    public void DebugHooksRetainInstructionLevelExecution()
    {
        var image = ImageBuilder.Build(TestHost.Compile("class A { static int Add(int x) { return x + 1; } } print(A.Add(7));"));
        using var output = new StringWriter();
        var vm = new VirtualMachine(image, new VirtualMachineOptions { EnableJit = true, Output = output });
        var observed = 0;
        vm.SetDebugHook((_, _, _) => { observed++; return DebugHookResult.Continue; });
        var result = vm.Run();

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(observed, Is.EqualTo(result.InstructionsExecuted));
        Assert.That(result.JitCalls, Is.Zero);
        Assert.That(result.JitBlocks, Is.Zero);
        Assert.That(output.ToString(), Is.EqualTo("8"));
    }

    [TestCase(0, "-1")]
    [TestCase(4, "12")]
    public void CompiledBranchesAndLoopsReportActualInstructionAndStackUsage(int input, string expected)
    {
        var image = ImageBuilder.Build(TestHost.Compile($$"""
            int Sum(int count) {
                if (count == 0) { return -1; }
                int sum = 0;
                for (int i = 0; i < count; i++) {
                    sum += (i & 1) == 0 ? i * 2 : i + 2;
                }
                return sum;
            }
            print(Sum({{input}}));
            """));
        using var interpretedOutput = new StringWriter();
        using var compiledOutput = new StringWriter();
        var interpreted = new VirtualMachine(image, new VirtualMachineOptions { EnableJit = false, Output = interpretedOutput }).Run();
        var compiled = new VirtualMachine(image, new VirtualMachineOptions { Output = compiledOutput }).Run();

        Assert.That(interpreted.Success, Is.True, interpreted.ErrorMessage);
        Assert.That(compiled.Success, Is.True, compiled.ErrorMessage);
        Assert.That(interpretedOutput.ToString(), Is.EqualTo(expected));
        Assert.That(compiledOutput.ToString(), Is.EqualTo(expected));
        Assert.That(compiled.InstructionsExecuted, Is.EqualTo(interpreted.InstructionsExecuted));
        Assert.That(compiled.PeakStackSlots, Is.EqualTo(interpreted.PeakStackSlots));
        Assert.That(compiled.JitCalls, Is.EqualTo(1));
    }

    [Test]
    public void ExceptionProducingMethodsRemainInTheInterpreter()
    {
        var image = ImageBuilder.Build(TestHost.Compile("""
            class A { static int Divide(int value) { return 10 / value; } }
            try { print(A.Divide(0)); } catch (exception e) { print("caught"); }
            """));
        using var output = new StringWriter();
        var vm = new VirtualMachine(image, new VirtualMachineOptions { EnableJit = true, Output = output });
        var result = vm.Run();

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(result.JitCalls, Is.Zero);
        Assert.That(output.ToString(), Is.EqualTo("caught"));
    }

    [Test]
    public void FloatingPointJitPreservesWideValuesBranchesAndConversions()
    {
        var image = ImageBuilder.Build(TestHost.Compile("""
            float Transform(float input, int n) {
                float sum = 0.5;
                for (int i = 0; i < n; i++) { sum += input <= i ? input ** 2.0 : i / 2.0; }
                return sum;
            }
            int Classify(float value) { return value >= 0.0 ? (int)value : 7; }
            float nan = 0.0 / 0.0;
            float infinity = 1.0 / 0.0;
            print(Transform(1.5, 4), ",", Classify(nan), ",", Classify(infinity));
            """));
        using var interpretedOutput = new StringWriter();
        using var compiledOutput = new StringWriter();
        var interpreted = new VirtualMachine(image, new VirtualMachineOptions { EnableJit = false, Output = interpretedOutput }).Run();
        var compiled = new VirtualMachine(image, new VirtualMachineOptions { Output = compiledOutput }).Run();

        Assert.That(interpreted.Success, Is.True, interpreted.ErrorMessage);
        Assert.That(compiled.Success, Is.True, compiled.ErrorMessage);
        Assert.That(compiledOutput.ToString(), Is.EqualTo("5.5,7,2147483647"));
        Assert.That(compiledOutput.ToString(), Is.EqualTo(interpretedOutput.ToString()));
        Assert.That(compiled.InstructionsExecuted, Is.EqualTo(interpreted.InstructionsExecuted));
        Assert.That(compiled.PeakStackSlots, Is.EqualTo(interpreted.PeakStackSlots));
        Assert.That(compiled.JitCalls, Is.EqualTo(3));
    }

    [Test]
    public void BasicBlocksPreserveReferencesCallsAndFinallyUnwinding()
    {
        var image = ImageBuilder.Build(TestHost.Compile("""
            class Box {
                int number;
                Box(int value) { number = value; }
                virtual int Scale(int input) { return input * number; }
            }
            class Ops {
                static int initial = Init();
                static int Init() { print("init;"); return 3; }
                static int Twice(int value) { return initial + value * 2; }
            }
            int Read(Box[] data, int divisor) {
                try {
                    Box box = data[0];
                    int value = Ops.Twice(box.Scale(data.Length));
                    data[0].number += value;
                    return box.number / divisor;
                } finally { print("finally;"); }
            }
            Box[] boxes = new Box[1];
            boxes[0] = new Box(7);
            print(Read(boxes, 2), ";");
            try { Read(boxes, 0); } catch (exception e) { print(e.Message, ";", boxes[0].number); }
            """));
        using var compiledOutput = new StringWriter();
        using var interpretedOutput = new StringWriter();
        var compiled = new VirtualMachine(image, new VirtualMachineOptions { Output = compiledOutput }).Run();
        var interpreted = new VirtualMachine(image, new VirtualMachineOptions { Output = interpretedOutput, EnableJit = false }).Run();

        Assert.That(compiled.Success, Is.True, compiled.ErrorMessage);
        Assert.That(interpreted.Success, Is.True, interpreted.ErrorMessage);
        Assert.That(compiledOutput.ToString(), Is.EqualTo(interpretedOutput.ToString()));
        Assert.That(compiledOutput.ToString(), Does.StartWith("init;finally;12;finally;").And.EndWith(";75"));
        Assert.That(compiled.PeakStackSlots, Is.EqualTo(interpreted.PeakStackSlots));
        Assert.That(compiled.InstructionsExecuted, Is.EqualTo(interpreted.InstructionsExecuted));
        Assert.That(compiled.JitBlocks, Is.GreaterThan(0));
        Assert.That(interpreted.JitBlocks, Is.Zero);
    }

    [Test]
    public void CompiledChecksPreserveTheFaultingInstructionLocation()
    {
        var image = ImageBuilder.Build(TestHost.Compile("""
            int Read(int[] values, int index) {
                int next = index + 1;
                return values[next];
            }
            print(Read(new int[1], 1));
            """));
        var compiled = new VirtualMachine(image).Run();
        var interpreted = new VirtualMachine(image, new VirtualMachineOptions { EnableJit = false }).Run();

        Assert.That(compiled.Success, Is.False);
        Assert.That(compiled.Diagnostics.Select(item => (item.Code, item.Span, item.Message)),
            Is.EqualTo(interpreted.Diagnostics.Select(item => (item.Code, item.Span, item.Message))));
        Assert.That(compiled.InstructionsExecuted, Is.EqualTo(interpreted.InstructionsExecuted));
    }
}

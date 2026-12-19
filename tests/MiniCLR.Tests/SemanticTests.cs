using MiniCLR.Core;
using MiniCLR.Core.Diagnostics;

namespace MiniCLR.Tests;

/// <summary>阶段 3：语义分析器测试（类型检查、作用域、诊断码）。</summary>
[TestFixture]
public class SemanticTests
{
    private static IReadOnlyList<Diagnostic> Diagnose(string source) => Compiler.Compile(source).Diagnostics;

    [Test]
    public void AcceptsCorrectProgram()
    {
        var diagnostics = Diagnose("int x = 1; print(x + 2);");
        Assert.That(diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
    }

    [Test]
    public void RejectsUndefinedVariable()
    {
        var codes = Diagnose("print(missing);").Select(d => d.Code);
        Assert.That(codes, Does.Contain(DiagnosticCodes.UndefinedVariable));
    }

    [Test]
    public void RejectsTypeMismatchInDeclaration()
    {
        var codes = Diagnose("int x = \"text\";").Select(d => d.Code);
        Assert.That(codes, Does.Contain(DiagnosticCodes.TypeMismatch));
    }

    [Test]
    public void RejectsWrongArgumentCount()
    {
        var codes = Diagnose("class M { static int F(int a) { return a; } } print(M.F(1, 2));").Select(d => d.Code);
        Assert.That(codes, Does.Contain(DiagnosticCodes.WrongArgumentCount));
    }

    [Test]
    public void RejectsDuplicateLocalVariable()
    {
        var codes = Diagnose("int x = 1; int x = 2;").Select(d => d.Code);
        Assert.That(codes, Does.Contain(DiagnosticCodes.DuplicateDeclaration));
    }

    [Test]
    public void RejectsUndefinedType()
    {
        var codes = Diagnose("Missing m = null;").Select(d => d.Code);
        Assert.That(codes, Does.Contain(DiagnosticCodes.UndefinedType));
    }

    [Test]
    public void RejectsAssignmentToConstant()
    {
        var codes = Diagnose("const int N = 3; N = 4;").Select(d => d.Code);
        Assert.That(codes, Does.Contain(DiagnosticCodes.CannotAssignConstant));
    }

    [Test]
    public void RejectsBreakOutsideLoop()
    {
        var codes = Diagnose("break;").Select(d => d.Code);
        Assert.That(codes, Does.Contain(DiagnosticCodes.ControlFlowViolation));
    }

    [Test]
    public void RejectsMissingReturnForNonVoidMethod()
    {
        var codes = Diagnose("class C { int F() { int x = 1; } }").Select(d => d.Code);
        Assert.That(codes, Does.Contain(DiagnosticCodes.MissingReturn));
    }

    [Test]
    public void AllowsShadowingInInnerScope()
    {
        var diagnostics = Diagnose("int x = 1; if (x > 0) { int x = 2; print(x); } print(x);");
        Assert.That(diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error), Is.Empty, string.Join("; ", diagnostics));
    }

    [Test]
    public void RejectsAccessingPrivateMemberFromOutside()
    {
        var codes = Diagnose("class C { private int Secret = 1; } C c = new C(); print(c.Secret);").Select(d => d.Code);
        Assert.That(codes, Does.Contain(DiagnosticCodes.AccessViolation));
    }

    [Test]
    public void DetectsConstantDivisionByZero()
    {
        var codes = Diagnose("int x = 1 / 0;").Select(d => d.Code);
        Assert.That(codes, Does.Contain(DiagnosticCodes.DivByZeroConstant));
    }

    [Test]
    public void RejectsMissingInterfaceImplementation()
    {
        var codes = Diagnose("interface I { int M(); } class C implements I { }").Select(d => d.Code);
        Assert.That(codes, Does.Contain(DiagnosticCodes.MissingInterfaceImplementation));
    }

    [TestCase("class A extends B { } class B extends A { }")]
    [TestCase("interface A extends A { }")]
    [TestCase("interface A extends B { } interface B extends C { } interface C extends A { }")]
    public void RejectsInheritanceCycles(string source)
    {
        var diagnostics = Diagnose(source);
        Assert.That(diagnostics.Select(d => d.Code), Does.Contain(DiagnosticCodes.DuplicateDeclaration));
    }

    [TestCase("interface I { int M(); } interface J extends I { } class C implements J { }")]
    [TestCase("interface I { int M(float value); } class C implements I { int M(int value) { return value; } }")]
    [TestCase("interface I { float M(); } class C implements I { int M() { return 1; } }")]
    public void RejectsInvalidInheritedContractsAndSignatures(string source)
    {
        var diagnostics = Diagnose(source);
        Assert.That(diagnostics.Select(d => d.Code), Does.Contain(DiagnosticCodes.MissingInterfaceImplementation));
    }

    [Test]
    public void RejectsAssignmentBetweenArraysOfDifferentElementTypes()
    {
        var diagnostics = Diagnose("int[] values = new float[1];");
        Assert.That(diagnostics.Select(d => d.Code), Does.Contain(DiagnosticCodes.TypeMismatch));
    }

    [Test]
    public void ReportsMissingRequiredArgumentsBeforeParamsArray()
    {
        var diagnostics = Diagnose("class C { static void M(int value, params int[] more) { } static void F() { M(); } }");
        Assert.That(diagnostics.Select(d => d.Code), Does.Contain(DiagnosticCodes.WrongArgumentCount));
    }

    [TestCase("while (true) { try { } finally { break; } }")]
    [TestCase("while (true) { try { } finally { continue; } }")]
    [TestCase("class C { void M() { try { } finally { return; } } }")]
    public void RejectsControlFlowLeavingFinally(string source)
    {
        var diagnostics = Diagnose(source);
        Assert.That(diagnostics.Select(d => d.Code), Does.Contain(DiagnosticCodes.ControlFlowViolation));
    }

    [Test]
    public void AcceptsReturnInTryAndLoopsContainedInFinally()
    {
        var diagnostics = Diagnose("""
            class C {
                int M() {
                    try { return 1; }
                    finally { for (int i = 0; i < 2; i++) { if (i == 0) continue; break; } }
                }
            }
            """);
        Assert.That(diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
    }

    [Test]
    public void RejectsCatchVariableOfNonExceptionType()
    {
        var codes = Diagnose("try { print(1); } catch (int e) { }").Select(d => d.Code);
        Assert.That(codes, Is.Not.Empty);
    }
}

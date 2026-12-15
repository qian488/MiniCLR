<#
.SYNOPSIS
    MiniCLR 构建与测试入口。

.DESCRIPTION
    本机沙箱下 `dotnet build MiniCLR.sln` 会在 ValidateSolutionConfiguration 阶段静默失败
    （报告 0 错误但退出码为 1），因此这里逐个构建工程；效果与解决方案构建一致。

    测试使用 tools/MiniCLR.TestRunner（自研 NUnit 进程内运行器）。本沙箱禁止
    Process.EnableRaisingEvents，VSTest 的 testhost 无法启动，所以 `dotnet test` 不可用。

.PARAMETER Configuration
    构建配置，默认 Release。

.PARAMETER Filter
    只运行 FullName 包含该子串的测试（不区分大小写）。

.PARAMETER NoBuild
    跳过构建，直接使用已有输出。

.PARAMETER Diagnose
    输出 Runner 的诊断信息（stderr）。
#>
[CmdletBinding()]
param(
    [string]$Configuration = "Release",
    [string]$Filter = "",
    [switch]$NoBuild,
    [switch]$Diagnose
)

$ErrorActionPreference = "Stop"
$repo = $PSScriptRoot

$projects = @(
    "src/MiniCLR.Core",
    "src/MiniCLR.Runtime",
    "src/MiniCLR.Vm",
    "src/MiniCLR.Debugger",
    "src/MiniCLR.Cli",
    "tests/MiniCLR.Tests",
    "tools/MiniCLR.TestRunner",
    "tools/MiniCLR.Benchmarks"
)

if (-not $NoBuild) {
    Write-Host "==> 构建 ($Configuration) ..." -ForegroundColor Cyan
    foreach ($project in $projects) {
        $path = Join-Path $repo $project
        dotnet build $path -c $Configuration --nologo -v q
        if ($LASTEXITCODE -ne 0) {
            Write-Host "构建失败：$project" -ForegroundColor Red
            exit 1
        }
    }

    Write-Host "构建完成。" -ForegroundColor Green
}

$runnerDll = Join-Path $repo "tools/MiniCLR.TestRunner/bin/$Configuration/net8.0/MiniCLR.TestRunner.dll"
$testDll = Join-Path $repo "tests/MiniCLR.Tests/bin/$Configuration/net8.0/MiniCLR.Tests.dll"

if (-not (Test-Path $runnerDll)) {
    Write-Host "找不到测试运行器：$runnerDll" -ForegroundColor Red
    exit 2
}

if (-not (Test-Path $testDll)) {
    Write-Host "找不到测试程序集：$testDll" -ForegroundColor Red
    exit 2
}

$runnerArgs = @($runnerDll, $testDll)
if ($Filter) {
    $runnerArgs += "--filter"
    $runnerArgs += $Filter
}

if ($Diagnose) {
    $runnerArgs += "--diagnose"
}

& dotnet @runnerArgs
exit $LASTEXITCODE

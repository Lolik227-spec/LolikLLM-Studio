<#
    Compiles the Context Engine sources into a tiny console host (no WPF) and runs the
    #if DEBUG self-tests. This keeps the checks xUnit-free and avoids building the whole
    studio UI while still exercising the exact production source files.

    Usage:  pwsh -File tests/context/run_context_tests.ps1
#>

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$contextDir = Join-Path $repoRoot 'studio\LolikStudio\Services\Context'
$modelsFile = Join-Path $repoRoot 'studio\LolikStudio\Models\ContextModels.cs'

if (-not (Test-Path $contextDir)) { throw "Context source directory not found: $contextDir" }
if (-not (Test-Path $modelsFile)) { throw "Context models file not found: $modelsFile" }

$tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("lolik-context-tests-" + [guid]::NewGuid().ToString('N'))
$hostDir = Join-Path $tempRoot 'host'
$workDir = Join-Path $tempRoot 'work'
New-Item -ItemType Directory -Path $hostDir -Force | Out-Null
New-Item -ItemType Directory -Path $workDir -Force | Out-Null

$projectPath = Join-Path $hostDir 'ContextTestHost.csproj'
$programPath = Join-Path $hostDir 'Program.cs'

$contextSources = (Get-ChildItem -Path $contextDir -Filter '*.cs' -File | ForEach-Object { $_.FullName })
$chatModelsFile = Join-Path $repoRoot 'studio\LolikStudio\Models\ChatModels.cs'
$compileIncludes = @($modelsFile, $chatModelsFile) + $contextSources

$csproj = @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <LangVersion>latest</LangVersion>
    <AssemblyName>ContextTestHost</AssemblyName>
    <RootNamespace>ContextTestHost</RootNamespace>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Microsoft.Data.Sqlite" Version="10.0.0" />
    <PackageReference Include="SQLitePCLRaw.bundle_e_sqlite3" Version="2.1.14" />
  </ItemGroup>
  <ItemGroup>
$($compileIncludes | ForEach-Object { "    <Compile Include=`"$($_)`" />" } | Out-String)
  </ItemGroup>
</Project>
"@

$program = @"
using LolikStudio.Services.Context;

var report = ContextSelfTests.RunAll(args.Length > 0 ? args[0] : null);
Console.WriteLine(report.ToText());
return report.Passed ? 0 : 1;
"@

Set-Content -Path $projectPath -Value $csproj -Encoding UTF8
Set-Content -Path $programPath -Value $program -Encoding UTF8

try {
    Write-Host "Compiling and running Context Engine self-tests..."
    & dotnet run --project $projectPath -c Debug --nologo -- $workDir
    $exitCode = $LASTEXITCODE
    if ($exitCode -ne 0) {
        Write-Error "Context self-tests failed with exit code $exitCode."
        exit $exitCode
    }
    Write-Host "Context self-tests passed."
    exit 0
}
finally {
    try { Remove-Item -Path $tempRoot -Recurse -Force -ErrorAction SilentlyContinue } catch { }
}

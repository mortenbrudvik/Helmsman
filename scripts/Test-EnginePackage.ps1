<#
.SYNOPSIS
    Proves that an app can consume the Helmsman.Engine package: builds and runs a small console
    app that references it from a local feed.

.DESCRIPTION
    In a fresh temp folder, creates a net10.0-windows console project that references
    Helmsman.Engine at the version in Directory.Build.props, from -Feed only (package source
    mapping; every other package comes from nuget.org), restored into a packages folder of its own
    so a package packed again under the same version is never served from the global cache.
    Then it builds the project with warnings as errors and checks that:
      1. the build log shows no CsWinRT projection step, and restore imported none of CsWinRT's
         build files (the engine's projection is generated into Helmsman.Engine.dll; a consumer
         must not run the generator);
      2. Helmsman.Engine.dll, WinRT.Runtime.dll and Interop.UIAutomationClient.dll reached the
         output folder;
      3. the program exits 0, serves exactly the tools it named, and prints the open windows'
         count. It hosts the engine as an embedding app does: AddHelmsmanEngine with an audit and
         a layouts folder in the temp folder and its settings given in code (takeover detection
         warn, the pause hotkey off, a deny list read through a function, its own settings
         source), so no HELMSMAN_ variable is read; AddHelmsmanTools with
         ToolsetSelection.Only(get_server_info, find_windows) on an MCP server without a
         transport. Then it starts the host, checks that the settings are in force with their
         source (a process on its deny list is refused) and that the tool collection holds the
         two tools and no other, resolves every tool class, loads the OCR wrapper
         (Helmsman.Native.OcrEngineWrapper) and reads the OCR capabilities through WinRT, and
         lists the open windows through the window service, as a direct call run through
         IEngineCalls.RunAsync ("smoke_list_windows", without the input gate);
      4. that direct call wrote its line, with via direct, to the audit folder.
    It changes nothing on the desktop and writes only to the temp folder, which it deletes when
    the check passes (and keeps, printing its path, when it fails or with -Keep).

    Pack the engine first with scripts/Pack-Engine.ps1.

.PARAMETER Feed
    The folder the package is read from. Defaults to %USERPROFILE%\.nuget\local-feed.

.PARAMETER Keep
    Keep the temp folder (the project, its build log and the built program) when the check passes.
    The program takes the work folder and, optionally, a number of seconds to keep the engine
    running: EngineSmoke\bin\Release\net10.0-windows\EngineSmoke.exe <folder> [seconds].

.EXAMPLE
    ./scripts/Test-EnginePackage.ps1

.EXAMPLE
    ./scripts/Test-EnginePackage.ps1 -Feed D:\feeds\helmsman -Keep
#>
[CmdletBinding()]
param(
    [string]$Feed = (Join-Path $env:USERPROFILE '.nuget\local-feed'),
    [switch]$Keep
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReleaseCommon.ps1')

$packageId = 'Helmsman.Engine'
$root = Get-RepoRoot
$version = Get-PropsVersion $root
$package = Join-Path $Feed "$packageId.$version.nupkg"

if (-not (Test-Path -LiteralPath $package -PathType Leaf)) {
    Write-Host "FAIL: $packageId $version is not in the feed $Feed. Run scripts/Pack-Engine.ps1 first." -ForegroundColor Red
    exit 1
}
$Feed = (Resolve-Path -LiteralPath $Feed).Path

$work = Join-Path ([System.IO.Path]::GetTempPath()) ("helmsman-engine-smoke-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Path $work | Out-Null

# The project in a folder of its own, so its default **/*.cs glob does not take in the packages folder next to it
$app = Join-Path $work 'EngineSmoke'
New-Item -ItemType Directory -Path $app | Out-Null

function Write-WorkFile([string]$Name, [string]$Text) {
    [System.IO.File]::WriteAllText((Join-Path $work $Name), $Text, $script:Utf8NoBom)
}

$feedXml = [System.Security.SecurityElement]::Escape($Feed)

# Its own sources (the feed only for Helmsman.Engine), its own packages folder, and no settings
# from the folders above the temp folder
Write-WorkFile 'nuget.config' @"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <config>
    <add key="globalPackagesFolder" value="packages" />
  </config>
  <packageSources>
    <clear />
    <add key="helmsman-local" value="$feedXml" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <clear />
    <packageSource key="helmsman-local">
      <package pattern="$packageId" />
    </packageSource>
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
"@
Write-WorkFile 'Directory.Build.props' "<Project />`r`n"
Write-WorkFile 'Directory.Build.targets' "<Project />`r`n"

Write-WorkFile 'EngineSmoke\EngineSmoke.csproj' @"
<Project Sdk="Microsoft.NET.Sdk">

  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0-windows</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>

  <ItemGroup>
    <PackageReference Include="$packageId" Version="[$version]" />
  </ItemGroup>

</Project>
"@

Write-WorkFile 'EngineSmoke\Program.cs' @'
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using Helmsman.Infrastructure;
using Helmsman.Models;
using Helmsman.Native;
using Helmsman.Services;
using Helmsman.Services.Interfaces;

// EngineSmoke <work folder> [seconds to keep the engine running]
var work = args[0];
var holdSeconds = args.Length > 1 ? int.Parse(args[1]) : 0;

// The settings in code, as an embedding app gives them: the engine reads no HELMSMAN_ variable
const string settings = "EngineSmoke settings";
var builder = Host.CreateApplicationBuilder();
builder.Services.AddHelmsmanEngine(new HelmsmanEngineOptions(Path.Combine(work, "audit"))
{
    LayoutsFolder = Path.Combine(work, "layouts"),
    SettingsSource = settings,
    TakeoverDetection = TakeoverMode.Warn,
    PauseHotkey = PauseHotkeyOptions.Off(settings),
    DeniedProcesses = () => [.. TargetPolicySettings.DefaultDeniedProcesses, "EngineSmokeDenied"],
});
// Exactly these tools, on an MCP server without a transport: nothing is served to a client
builder.Services.AddMcpServer().AddHelmsmanTools(ToolsetSelection.Only(["get_server_info", "find_windows"]));
using var host = builder.Build();
await host.StartAsync();

var hotkey = host.Services.GetRequiredService<IPauseHotkey>().Status;
Console.WriteLine($"Pause hotkey {hotkey.Chord ?? "none"}: {hotkey.State} ({hotkey.Source}) {hotkey.Error}");
var takeover = host.Services.GetRequiredService<TakeoverOptions>();
Console.WriteLine($"Takeover detection: {takeover.Mode} ({takeover.Source})");
var policy = host.Services.GetRequiredService<ITargetPolicy>();
var denied = policy.Evaluate(["EngineSmokeDenied"]);
Console.WriteLine($"Deny list ({policy.Settings.DenyListSource}): {policy.Settings.DeniedProcesses.Count} names; " +
                  $"EngineSmokeDenied refused: {!denied.Allowed} ({denied.Reason})");
if (hotkey.Chord != null || hotkey.Source != settings || takeover.Mode != TakeoverMode.Warn || takeover.Source != settings ||
    denied.Allowed || policy.Settings.DenyListSource != settings)
{
    throw new InvalidOperationException("The engine options are not in force");
}

var served = host.Services.GetRequiredService<IOptions<McpServerOptions>>().Value.ToolCollection?
    .Select(tool => tool.ProtocolTool.Name).Order(StringComparer.Ordinal).ToList() ?? [];
Console.WriteLine($"Tools served: {string.Join(", ", served)}");
if (!served.SequenceEqual(["find_windows", "get_server_info"]))
{
    throw new InvalidOperationException("ToolsetSelection.Only did not serve exactly the tools it names");
}

var toolTypes = typeof(EngineRegistration).Assembly.GetTypes()
    .Where(type => type.GetCustomAttribute<McpServerToolTypeAttribute>() != null)
    .OrderBy(type => type.Name)
    .ToList();
if (toolTypes.Count == 0)
{
    throw new InvalidOperationException("Helmsman.Engine has no tool classes");
}
foreach (var type in toolTypes)
{
    host.Services.GetRequiredService(type);
}
Console.WriteLine($"Tool classes resolved: {toolTypes.Count}");

var ocrWrapper = typeof(OcrEngineWrapper);
var ocr = host.Services.GetRequiredService<IOcrEngineWrapper>();
var capabilities = ocr.GetCapabilities(); // through the projection in Helmsman.Engine.dll and WinRT.Runtime.dll
Console.WriteLine($"OCR wrapper {ocrWrapper.FullName}: {ocr.GetType().Name}, languages [{string.Join(", ", capabilities.Languages)}]");

var uia = Assembly.Load("Interop.UIAutomationClient");
Console.WriteLine($"UI Automation client: {uia.GetName().Name} {uia.GetName().Version}");

// A direct call of a service, audited as a tool call is (it only reads, so it takes no input gate)
var calls = host.Services.GetRequiredService<IEngineCalls>();
var windows = await calls.RunAsync("smoke_list_windows", null,
    _ => Task.FromResult(host.Services.GetRequiredService<IWindowService>().GetAllWindows()), CancellationToken.None);
Console.WriteLine($"Open windows: {windows.Count}");

// Its line in the audit folder, once the log's writer has written it
var auditFolder = Path.Combine(work, "audit");
string? auditLine = null;
for (var attempt = 0; auditLine == null && attempt < 50; attempt++)
{
    if (attempt > 0)
    {
        await Task.Delay(100);
    }

    auditLine = (Directory.Exists(auditFolder) ? Directory.GetFiles(auditFolder, "*.jsonl") : [])
        .SelectMany(ReadLines)
        .FirstOrDefault(line => line.Contains("\"tool\":\"smoke_list_windows\"") && line.Contains("\"via\":\"direct\""));
}

if (auditLine == null)
{
    throw new InvalidOperationException("The direct call wrote no audit line to " + auditFolder);
}
Console.WriteLine("Direct call audited: smoke_list_windows, via direct");

if (holdSeconds > 0)
{
    Console.WriteLine($"Keeping the engine running for {holdSeconds} s");
    await Task.Delay(TimeSpan.FromSeconds(holdSeconds));
}

await host.StopAsync();
Console.WriteLine("Engine stopped");

// A day file's lines, read beside the log's writer
static IEnumerable<string> ReadLines(string path)
{
    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    using var reader = new StreamReader(stream);
    var lines = new List<string>();
    while (reader.ReadLine() is { } line)
    {
        lines.Add(line);
    }

    return lines;
}
'@

$failures = New-Object System.Collections.Generic.List[string]
$buildLog = Join-Path $work 'build.log'

Write-Host "Building a consumer of $packageId $version from $Feed in $work"
& dotnet build (Join-Path $app 'EngineSmoke.csproj') -c Release -warnaserror -nologo -tl:off -v:detailed *> $buildLog
$buildExit = $LASTEXITCODE
$log = [System.IO.File]::ReadAllText($buildLog)
if ($buildExit -ne 0) {
    $failures.Add("The build failed (exit code $buildExit); see $buildLog")
    Get-Content -LiteralPath $buildLog | Select-String -Pattern ': (error|warning) ' | Select-Object -First 20 | ForEach-Object { Write-Host "  $_" }
}
elseif ($log -notmatch '(?m)^\s*0 Warning\(s\)') {
    $failures.Add("The build reported warnings; see $buildLog")
}

# 1. No CsWinRT build step in the consumer: no CsWinRT target ran, and restore imported no CsWinRT build file
$projectionTargets = [regex]::Matches($log, 'Target "(CsWinRT\w*)"') | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique
if ($projectionTargets) {
    $failures.Add("CsWinRT targets ran in the consumer's build: $($projectionTargets -join ', ')")
}
foreach ($imports in @(Get-ChildItem -LiteralPath (Join-Path $app 'obj') -Filter '*.nuget.g.*' -ErrorAction SilentlyContinue)) {
    if ((Get-Content -LiteralPath $imports.FullName -Raw) -match '(?i)microsoft\.windows\.cswinrt') {
        $failures.Add("Restore imported CsWinRT's build files into the consumer ($($imports.Name))")
    }
}

# 2. The engine's runtime dependencies reached the output
$output = Join-Path $app 'bin\Release\net10.0-windows'
if ($buildExit -eq 0) {
    foreach ($file in @('Helmsman.Engine.dll', 'WinRT.Runtime.dll', 'Interop.UIAutomationClient.dll')) {
        if (-not (Test-Path -LiteralPath (Join-Path $output $file))) {
            $failures.Add("$file is not in the consumer's output folder")
        }
    }
}

# 3. The program hosts the engine and lists the open windows
if ($buildExit -eq 0) {
    $exe = Join-Path $output 'EngineSmoke.exe'
    Write-Host "Running $exe"
    $runOutput = & $exe $work 2>&1 | ForEach-Object { "$_" }
    $runExit = $LASTEXITCODE
    $runOutput | ForEach-Object { Write-Host "  $_" }
    if ($runExit -ne 0) {
        $failures.Add("The program exited with code $runExit")
    }
    elseif (-not ($runOutput -match '^Open windows: \d+$')) {
        $failures.Add('The program did not print the open windows count')
    }
    elseif (-not ($runOutput -match '^Tools served: find_windows, get_server_info$')) {
        $failures.Add('The program did not serve exactly the two tools it named')
    }
    elseif (-not ($runOutput -match '^Direct call audited: smoke_list_windows, via direct$')) {
        $failures.Add('The direct call through IEngineCalls wrote no audit line')
    }
}

if ($failures.Count -gt 0) {
    Write-Host "FAIL: the $packageId $version package cannot be consumed (the project is kept in $work):" -ForegroundColor Red
    $failures | ForEach-Object { Write-Host "  - $_" -ForegroundColor Red }
    exit 1
}

Write-Host "PASS: a net10.0-windows app builds against $packageId $version with 0 warnings and no CsWinRT build step, and hosts the engine with its settings in code." -ForegroundColor Green
if ($Keep) {
    Write-Host "The project is kept in $work"
}
else {
    Remove-Item -LiteralPath $work -Recurse -Force
}
exit 0

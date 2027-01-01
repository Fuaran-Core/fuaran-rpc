#Requires -Version 7.0
<#
.SYNOPSIS
    Check the Fuaran.RPC repository: tools, the publication boundary, the specification's corpus, formatting, build,
    the package and its suite on .NET, the suite under Fable, the contract generator, the client and the server
    core, the effects for Fuaran.MVU, and the ASP.NET Core adapter.

.DESCRIPTION
    Drop into this directory and run one command: `pwsh ./run.ps1`. Needs PowerShell 7, git, the .NET SDK that
    global.json pins, Node 22 or later with npm (for the Fable, generator, conformance and mvu stages), and a checkout of the
    Fuaran.RPC specification
    (https://github.com/Fuaran-Core/fuaran-rpc-specification) at the commit Directory.Build.props pins: named by the
    FUARAN_RPC_SPEC variable, or cloned beside this repository at ../Fuaran-RPC-Specification. Stages, in order; the
    first failure stops the run and exits non-zero, naming the stage:

      1. tools     dotnet tool restore (Fantomas, Fable).
      2. boundary  the publication-boundary sweep: every tracked file, and every untracked file git does not ignore,
                   read line by line against the rules in tests/Fuaran.RPC.Tests/publication-boundary.json. Each rule
                   must first match its own example, so no rule can be edited into silence.
      3. corpus    the specification checkout: found by FUARAN_RPC_SPEC, else beside this repository; at the commit
                   <FuaranRpcSpecificationCommit> in Directory.Build.props names; its corpus/ unmodified. Absent, at
                   another commit or modified, the run fails here, naming where it looked. FUARAN_RPC_SPEC is then set
                   to the checkout's full path for the stages after it.
      4. format    fantomas --check over src/ and tests/. The goldens under tests/goldens/ are generated, and are
                   held to the generator's bytes by stage 8, not formatted.
      5. build     dotnet build Fuaran.RPC.slnx.
      6. tests     the library packed to artifacts/pack/, then the Expecto suite: every vector of the core, binary,
                   batching, streaming and jobs profiles for the caller and server roles, each count held to the
                   manifest's, the harness shown to fail
                   on changed vectors, the runtime's own cases, and the package cases, which read the nupkg just packed
                   (its dependency set, its fable/ sources).
      7. fable     the shared cases under Fable: tests/Fuaran.RPC.Tests/Node transpiled with the repository's `fable`
                   tool (it compiles the library from its sources, by project reference) and run under Node, the
                   corpus included.
      8. generator the contract generator (src/Fuaran.RPC.Generator, the command `fuaran-rpc`), in five steps:
                   the goldens under tests/goldens/inventory/ held byte for byte to what the generator writes for
                   tests/goldens/inventory.contract.json (the command's own --check); the generator packed as a tool
                   to artifacts/pack/; its Expecto suite, which compiles the golden F# into itself, all but
                   Effects.fs, which stage 10 compiles (the named refusals, the goldens, the evidence, the generated
                   code used as a host would, and the package cases, which read the tool package just packed); the
                   same golden F# transpiled by Fable with the shared cases and run under Node; and the golden
                   TypeScript client, with the client the generator writes for the corpus's fixture contract (to
                   artifacts/catalogue/, from the checkout stage 3 found), type-checked by tsc, at the version
                   tests/Fuaran.RPC.Generator.Tests/ts/package-lock.json pins (installed by `npm ci`, the stage's one
                   use of the network), then run under Node: the golden client against a fake HTTP function, and the
                   fixture client against every caller vector of the binary, batching, streaming and jobs profiles,
                   each count held to the manifest's; and the client the generator writes for
                   tests/Fuaran.RPC.Generator.Tests/ts/alone.contract.json (to artifacts/alone/), a contract with a
                   method declared alone, run by alone.ts: each such call sent in its own request, the rest batched.
      9. conformance the client (src/Fuaran.RPC.Client) and the server core (src/Fuaran.RPC.Server), packed to
                   artifacts/pack/; then tests/Fuaran.RPC.Conformance.Tests: the client against every vector of the
                   core, binary, batching, streaming and jobs profiles for the caller role and the server core
                   against every one of the server role, each count
                   held to the manifest's and an absent corpus a failure; each on its own (the client over a
                   scripted transport, the server core over the generated entries of the sample contract); the two
                   against each other in process; and the package cases, which read the two nupkg files just packed.
                   Then the same shared cases transpiled by Fable, with both packages compiled from their sources,
                   and run under Node.
     10. mvu       the effects for Fuaran.MVU (src/Fuaran.RPC.MVU), packed to artifacts/pack/; then
                   tests/Fuaran.RPC.MVU.Tests, which compiles the golden Effects.fs into itself and runs the generated
                   effects in a Fuaran.MVU runtime over a virtual transport: the idempotency keys, a call as an effect
                   value and its typed reply, a drain's calls sent together and answered as one drain, the cache held
                   per identity, a query kept fresh, the batcher's ordering property over listed seeds, a drain sent
                   as one batch request, a stream and a job's watch as resources, and the package cases, which read the nupkg just packed. Then the same shared cases transpiled by Fable,
                   with the package compiled from its sources and Fuaran.MVU from the sources its package ships, and
                   run under Node.
     11. aspnetcore the ASP.NET Core adapter (src/Fuaran.RPC.AspNetCore), packed to artifacts/pack/; then
                   tests/Fuaran.RPC.AspNetCore.Tests, which compiles the golden F# into itself and runs the generated
                   client over the HttpClient an in-memory ASP.NET Core TestServer gives (JSON and binary CBOR calls,
                   batches, refusals with status and envelope, streams flushed frame by frame with buffering disabled,
                   streams whose reader disconnects so server work stops, jobs started and watched to completion, two
                   concurrent jobs, and the package cases, which read the nupkg just packed and hold Fuaran.RPC.Server
                   free of any web framework).

    Every stage seeds $global:LASTEXITCODE before it runs, so a stage that is skipped, or that runs no native command,
    cannot inherit another stage's verdict. A skipped stage reports SKIPPED, never PASS.

.PARAMETER SkipFormat
    Skip stage 4 while iterating.

.PARAMETER SkipBuild
    Skip stage 5. Stage 6 then builds what it needs itself.

.PARAMETER SkipTests
    Skip stage 6.

.PARAMETER SkipFable
    Skip stage 7.

.PARAMETER SkipGenerator
    Skip stage 8.

.PARAMETER SkipConformance
    Skip stage 9.

.PARAMETER SkipMvu
    Skip stage 10.

.PARAMETER SkipAspNetCore
    Skip stage 11.
#>
[CmdletBinding()]
param(
    [switch] $SkipFormat,
    [switch] $SkipBuild,
    [switch] $SkipTests,
    [switch] $SkipFable,
    [switch] $SkipGenerator,
    [switch] $SkipConformance,
    [switch] $SkipMvu,
    [switch] $SkipAspNetCore
)

$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)

function Write-Stage([string] $Name) { Write-Host "`n=== $Name ===" -ForegroundColor Cyan }
function Write-Skip([string] $Name, [string] $Why) { Write-Host "`n=== ${Name}: SKIPPED ($Why) ===" -ForegroundColor Yellow }

function Stop-OnFailure([string] $Name) {
    if ($global:LASTEXITCODE -ne 0) {
        Write-Host "FAIL - $Name (exit $global:LASTEXITCODE)" -ForegroundColor Red
        exit $global:LASTEXITCODE
    }
    Write-Host "PASS - $Name" -ForegroundColor Green
}

function Invoke-Npm {
    # Node 22.x ships an npm.ps1 shim that rebuilds args from the caller's command-line text via
    # Substring(InvocationName.Length). Called from inside another .ps1 as `& npm ci ...`, the
    # 3-char slice eats `& n` and npm sees `pm ci ...` — `Unknown command: "pm"`. Resolving npm.cmd
    # directly skips the shim.
    #
    # `Get-Command npm.cmd` returns EVERY npm.cmd on PATH — typically two (Program Files installer
    # shim + %APPDATA%\npm self-update shim). `$cmd.Source` would then be an array and `& $cmd.Source`
    # concatenates the paths into one bogus string. Pin to the first match — both shims behave alike.
    [CmdletBinding()]
    param([Parameter(ValueFromRemainingArguments = $true)] $Arguments)
    $cmd = Get-Command npm.cmd -CommandType Application -ErrorAction Stop | Select-Object -First 1
    & $cmd.Source @Arguments
}

function Invoke-NpmAnyOs {
    # Windows takes the canonical helper (the shim bug it dodges is Windows-only); elsewhere resolve the
    # npm APPLICATION on PATH explicitly — never a bare `& npm`. Pin to the first match, as above.
    param([Parameter(ValueFromRemainingArguments = $true)] $Arguments)
    if ($IsWindows) {
        Invoke-Npm @Arguments
    }
    else {
        $cmd = Get-Command npm -CommandType Application -ErrorAction Stop | Select-Object -First 1
        & $cmd.Source @Arguments
    }
}

# node, or nothing: the stages that need it say so and fail.
function Get-Node {
    Get-Command node -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
}

# 1. tools
Write-Stage "tools"
$global:LASTEXITCODE = 0
dotnet tool restore
Stop-OnFailure "tools"

# 2. boundary
Write-Stage "boundary"
$global:LASTEXITCODE = 0
$rulesPath = "tests/Fuaran.RPC.Tests/publication-boundary.json"
$rules = @((Get-Content -Raw -LiteralPath $rulesPath | ConvertFrom-Json).rules)
if ($rules.Count -eq 0) {
    Write-Host "the rule file $rulesPath holds no rule: a sweep of nothing would pass" -ForegroundColor Red
    $global:LASTEXITCODE = 1
}
$compiled = @(
    foreach ($rule in $rules) {
        $regex = [regex]::new($rule.pattern, [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
        if (-not $regex.IsMatch($rule.example)) {
            Write-Host "rule '$($rule.id)' does not match its own example: '$($rule.example)'" -ForegroundColor Red
            $global:LASTEXITCODE = 1
        }
        [pscustomobject]@{ Id = $rule.id; Regex = $regex; Say = $rule.say }
    }
)
$files = @(git -c core.quotepath=off ls-files --cached --others --exclude-standard)
if ($LASTEXITCODE -ne 0) { Stop-OnFailure "boundary (git ls-files)" }
$swept = 0
$hits = 0
foreach ($file in $files) {
    if ($file -eq $rulesPath -or -not (Test-Path -LiteralPath $file -PathType Leaf)) { continue }
    $bytes = [System.IO.File]::ReadAllBytes((Join-Path $PSScriptRoot $file))
    if ([Array]::IndexOf($bytes, [byte]0) -ge 0) { continue }
    $swept++
    $lines = [System.Text.Encoding]::UTF8.GetString($bytes) -split "`r`n|`n|`r"
    for ($i = 0; $i -lt $lines.Count; $i++) {
        foreach ($rule in $compiled) {
            if ($rule.Regex.IsMatch($lines[$i])) {
                Write-Host "${file}:$($i + 1): [$($rule.Id)] $($rule.Say)" -ForegroundColor Red
                $hits++
            }
        }
    }
}
Write-Host "swept $swept file(s) against $($compiled.Count) rule(s): $hits finding(s)"
if ($hits -gt 0) { $global:LASTEXITCODE = 1 }
Stop-OnFailure "boundary"

# 3. corpus
Write-Stage "corpus"
$global:LASTEXITCODE = 0
$pinned = ([xml](Get-Content -Raw -LiteralPath "Directory.Build.props")).Project.PropertyGroup |
    ForEach-Object { $_.FuaranRpcSpecificationCommit } | Where-Object { $_ } | Select-Object -First 1
$sibling = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot ".." "Fuaran-RPC-Specification"))
$spec = if ([string]::IsNullOrEmpty($env:FUARAN_RPC_SPEC)) { $sibling } else { [System.IO.Path]::GetFullPath($env:FUARAN_RPC_SPEC) }
if ([string]::IsNullOrEmpty($pinned)) {
    Write-Host "Directory.Build.props pins no <FuaranRpcSpecificationCommit>" -ForegroundColor Red
    $global:LASTEXITCODE = 1
}
elseif (-not (Test-Path -LiteralPath (Join-Path $spec "corpus" "manifest.json") -PathType Leaf)) {
    Write-Host "the corpus is absent: $spec holds no corpus/manifest.json. Set FUARAN_RPC_SPEC to a checkout of the Fuaran.RPC specification, or clone it beside this repository at $sibling, at commit $pinned." -ForegroundColor Red
    $global:LASTEXITCODE = 1
}
else {
    $head = git -C $spec rev-parse HEAD
    if ($LASTEXITCODE -ne 0) {
        Write-Host "$spec is not a git checkout, so its commit cannot be held to the pin $pinned" -ForegroundColor Red
        $global:LASTEXITCODE = 1
    }
    elseif ($head -ne $pinned) {
        Write-Host "the specification checkout at $spec is at $head; Directory.Build.props pins $pinned. Check the pinned commit out, or move the pin in the change that adopts the new corpus." -ForegroundColor Red
        $global:LASTEXITCODE = 1
    }
    else {
        $changed = @(git -C $spec status --porcelain -- corpus spec)
        if ($LASTEXITCODE -ne 0 -or $changed.Count -gt 0) {
            Write-Host "the specification checkout at $spec has changes under corpus/ or spec/:" -ForegroundColor Red
            $changed | ForEach-Object { Write-Host "  $_" -ForegroundColor Red }
            $global:LASTEXITCODE = 1
        }
        else {
            $env:FUARAN_RPC_SPEC = $spec
            Write-Host "the corpus: $spec at $head"
        }
    }
}
Stop-OnFailure "corpus"

# 4. format
if ($SkipFormat) {
    Write-Skip "format" "-SkipFormat"
}
else {
    Write-Stage "format"
    $global:LASTEXITCODE = 0
    dotnet fantomas --check src tests
    Stop-OnFailure "format"
}

# 5. build
if ($SkipBuild) {
    Write-Skip "build" "-SkipBuild"
}
else {
    Write-Stage "build"
    $global:LASTEXITCODE = 0
    dotnet build Fuaran.RPC.slnx --nologo -c Debug
    Stop-OnFailure "build"
}

# 6. tests
if ($SkipTests) {
    Write-Skip "tests" "-SkipTests"
}
else {
    Write-Stage "tests"
    $packOut = Join-Path "artifacts" "pack"
    if (Test-Path -LiteralPath $packOut) { Remove-Item -LiteralPath $packOut -Recurse -Force }
    $global:LASTEXITCODE = 0
    $project = Join-Path "src" "Fuaran.RPC" "Fuaran.RPC.fsproj"
    if ($SkipBuild) {
        dotnet pack $project -c Debug -o $packOut --nologo
    }
    else {
        dotnet pack $project -c Debug -o $packOut --nologo --no-build
    }
    Stop-OnFailure "tests (pack src/Fuaran.RPC)"

    $global:LASTEXITCODE = 0
    if ($SkipBuild) {
        dotnet run --project tests/Fuaran.RPC.Tests -c Debug -- --summary
    }
    else {
        dotnet run --project tests/Fuaran.RPC.Tests -c Debug --no-build -- --summary
    }
    Stop-OnFailure "tests (Fuaran.RPC.Tests)"
}

# 7. fable
if ($SkipFable) {
    Write-Skip "fable" "-SkipFable"
}
else {
    Write-Stage "fable"
    $nodeProject = Join-Path "tests" "Fuaran.RPC.Tests" "Node"
    $nodeOut = Join-Path $nodeProject "output"
    $global:LASTEXITCODE = 0
    dotnet fable (Join-Path $nodeProject "Fuaran.RPC.Tests.Node.fsproj") -o $nodeOut --noCache
    Stop-OnFailure "fable (transpile tests/Fuaran.RPC.Tests/Node)"

    $global:LASTEXITCODE = 0
    $node = Get-Node
    if ($null -eq $node) {
        Write-Host "the Node runner needs node, and there is no node on PATH" -ForegroundColor Red
        $global:LASTEXITCODE = 1
    }
    else {
        & $node.Source (Join-Path $nodeOut "Main.js")
    }
    Stop-OnFailure "fable (the shared cases under Node)"
}

# 8. generator
if ($SkipGenerator) {
    Write-Skip "generator" "-SkipGenerator"
}
else {
    Write-Stage "generator"
    $generator = Join-Path "src" "Fuaran.RPC.Generator" "Fuaran.RPC.Generator.fsproj"
    $goldens = Join-Path "tests" "goldens"
    $sample = Join-Path $goldens "inventory"
    $suite = Join-Path "tests" "Fuaran.RPC.Generator.Tests"

    # The goldens, held to the generator's bytes by the command a build would run.
    $global:LASTEXITCODE = 0
    $generate = @("generate", "--contract", (Join-Path $goldens "inventory.contract.json"), "--namespace", "Sample.Stock", "--out", $sample, "--check")
    if ($SkipBuild) {
        dotnet run --project $generator -c Debug -- @generate
    }
    else {
        dotnet run --project $generator -c Debug --no-build -- @generate
    }
    Stop-OnFailure "generator (the goldens are what the sample contract generates)"

    # The tool package, for the suite's package cases.
    $packOut = Join-Path "artifacts" "pack"
    Get-ChildItem -LiteralPath $packOut -Filter "Fuaran.RPC.Generator.*.nupkg" -ErrorAction SilentlyContinue | Remove-Item -Force
    $global:LASTEXITCODE = 0
    if ($SkipBuild) {
        dotnet pack $generator -c Debug -o $packOut --nologo
    }
    else {
        dotnet pack $generator -c Debug -o $packOut --nologo --no-build
    }
    Stop-OnFailure "generator (pack src/Fuaran.RPC.Generator)"

    $global:LASTEXITCODE = 0
    if ($SkipBuild) {
        dotnet run --project $suite -c Debug -- --summary
    }
    else {
        dotnet run --project $suite -c Debug --no-build -- --summary
    }
    Stop-OnFailure "generator (Fuaran.RPC.Generator.Tests)"

    # The golden F# under Fable.
    $nodeProject = Join-Path $suite "Node"
    $nodeOut = Join-Path $nodeProject "output"
    $global:LASTEXITCODE = 0
    dotnet fable (Join-Path $nodeProject "Fuaran.RPC.Generator.Tests.Node.fsproj") -o $nodeOut --noCache
    Stop-OnFailure "generator (transpile the golden F# with Fable)"

    $node = Get-Node
    $global:LASTEXITCODE = 0
    if ($null -eq $node) {
        Write-Host "the generator stage needs node, and there is no node on PATH" -ForegroundColor Red
        $global:LASTEXITCODE = 1
    }
    else {
        & $node.Source (Join-Path $nodeOut "Main.js")
    }
    Stop-OnFailure "generator (the golden F# under Node)"

    # The TypeScript clients: the golden one, and the one the generator writes for the corpus's fixture contract.
    $fixture = Join-Path "artifacts" "catalogue"
    if (Test-Path -LiteralPath $fixture) { Remove-Item -LiteralPath $fixture -Recurse -Force }
    $global:LASTEXITCODE = 0
    $generateFixture = @("generate", "--contract", (Join-Path $env:FUARAN_RPC_SPEC "corpus" "contract" "catalogue.json"), "--namespace", "Fixture.Catalogue", "--out", $fixture)
    if ($SkipBuild) {
        dotnet run --project $generator -c Debug -- @generateFixture
    }
    else {
        dotnet run --project $generator -c Debug --no-build -- @generateFixture
    }
    Stop-OnFailure "generator (the client of the corpus's fixture contract)"

    # And the client of the small contract with a method declared alone, for alone.ts.
    $aloneClient = Join-Path "artifacts" "alone"
    if (Test-Path -LiteralPath $aloneClient) { Remove-Item -LiteralPath $aloneClient -Recurse -Force }
    $global:LASTEXITCODE = 0
    $generateAlone = @("generate", "--contract", (Join-Path $suite "ts" "alone.contract.json"), "--namespace", "Fixture.Ledger", "--out", $aloneClient)
    if ($SkipBuild) {
        dotnet run --project $generator -c Debug -- @generateAlone
    }
    else {
        dotnet run --project $generator -c Debug --no-build -- @generateAlone
    }
    Stop-OnFailure "generator (the client of the contract with a method declared alone)"

    # Installed compiler, type check, then the compiled clients run under Node.
    $ts = Join-Path $suite "ts"
    $tsOut = Join-Path $ts "output"
    if (Test-Path -LiteralPath $tsOut) { Remove-Item -LiteralPath $tsOut -Recurse -Force }
    $global:LASTEXITCODE = 0
    Push-Location $ts
    try {
        Invoke-NpmAnyOs ci --no-fund --no-audit
    }
    finally {
        Pop-Location
    }
    Stop-OnFailure "generator (npm ci for the TypeScript check)"

    $global:LASTEXITCODE = 0
    & $node.Source (Join-Path $ts "node_modules" "typescript" "bin" "tsc") -p (Join-Path $ts "tsconfig.json")
    Stop-OnFailure "generator (tsc over the TypeScript clients)"

    # tsc compiles each client.ts; the codec beside it is JavaScript already, so it is copied beside the compiled client.
    $global:LASTEXITCODE = 0
    $missing = @()
    foreach ($client in @($sample, $fixture, $aloneClient)) {
        $compiled = Join-Path $tsOut $client
        if (Test-Path -LiteralPath (Join-Path $compiled "client.js") -PathType Leaf) {
            Copy-Item -LiteralPath (Join-Path $client "codec.js") -Destination (Join-Path $compiled "codec.js") -Force
        }
        else {
            $missing += "$compiled/client.js"
        }
    }
    if ($missing.Count -gt 0) {
        Write-Host "tsc wrote no $($missing -join ', ')" -ForegroundColor Red
        $global:LASTEXITCODE = 1
    }
    else {
        & $node.Source (Join-Path $tsOut $ts "smoke.js")
    }
    Stop-OnFailure "generator (the golden TypeScript client under Node)"

    $global:LASTEXITCODE = 0
    & $node.Source (Join-Path $tsOut $ts "corpus.js")
    Stop-OnFailure "generator (the fixture TypeScript client against the corpus's caller vectors)"

    $global:LASTEXITCODE = 0
    & $node.Source (Join-Path $tsOut $ts "alone.js")
    Stop-OnFailure "generator (sendBatch sends a call of a method declared alone in its own request)"
}

# 9. conformance
if ($SkipConformance) {
    Write-Skip "conformance" "-SkipConformance"
}
else {
    Write-Stage "conformance"
    $packOut = Join-Path "artifacts" "pack"
    foreach ($id in @("Fuaran.RPC.Client", "Fuaran.RPC.Server")) {
        Get-ChildItem -LiteralPath $packOut -Filter "$id.*.nupkg" -ErrorAction SilentlyContinue | Remove-Item -Force
        $global:LASTEXITCODE = 0
        $project = Join-Path "src" $id "$id.fsproj"
        if ($SkipBuild) {
            dotnet pack $project -c Debug -o $packOut --nologo
        }
        else {
            dotnet pack $project -c Debug -o $packOut --nologo --no-build
        }
        Stop-OnFailure "conformance (pack src/$id)"
    }

    $suite = Join-Path "tests" "Fuaran.RPC.Conformance.Tests"
    $global:LASTEXITCODE = 0
    if ($SkipBuild) {
        dotnet run --project $suite -c Debug -- --summary
    }
    else {
        dotnet run --project $suite -c Debug --no-build -- --summary
    }
    Stop-OnFailure "conformance (Fuaran.RPC.Conformance.Tests)"

    $nodeProject = Join-Path $suite "Node"
    $nodeOut = Join-Path $nodeProject "output"
    $global:LASTEXITCODE = 0
    dotnet fable (Join-Path $nodeProject "Fuaran.RPC.Conformance.Tests.Node.fsproj") -o $nodeOut --noCache
    Stop-OnFailure "conformance (transpile tests/Fuaran.RPC.Conformance.Tests/Node)"

    $global:LASTEXITCODE = 0
    $node = Get-Node
    if ($null -eq $node) {
        Write-Host "the conformance stage needs node, and there is no node on PATH" -ForegroundColor Red
        $global:LASTEXITCODE = 1
    }
    else {
        & $node.Source (Join-Path $nodeOut "Main.js")
    }
    Stop-OnFailure "conformance (the shared cases under Node)"
}

# 10. mvu
if ($SkipMvu) {
    Write-Skip "mvu" "-SkipMvu"
}
else {
    Write-Stage "mvu"
    $packOut = Join-Path "artifacts" "pack"
    $id = "Fuaran.RPC.MVU"
    Get-ChildItem -LiteralPath $packOut -Filter "$id.*.nupkg" -ErrorAction SilentlyContinue | Remove-Item -Force
    $global:LASTEXITCODE = 0
    $project = Join-Path "src" $id "$id.fsproj"
    if ($SkipBuild) {
        dotnet pack $project -c Debug -o $packOut --nologo
    }
    else {
        dotnet pack $project -c Debug -o $packOut --nologo --no-build
    }
    Stop-OnFailure "mvu (pack src/$id)"

    $suite = Join-Path "tests" "Fuaran.RPC.MVU.Tests"
    $global:LASTEXITCODE = 0
    if ($SkipBuild) {
        dotnet run --project $suite -c Debug -- --summary
    }
    else {
        dotnet run --project $suite -c Debug --no-build -- --summary
    }
    Stop-OnFailure "mvu (Fuaran.RPC.MVU.Tests)"

    $nodeProject = Join-Path $suite "Node"
    $nodeOut = Join-Path $nodeProject "output"
    $global:LASTEXITCODE = 0
    dotnet fable (Join-Path $nodeProject "Fuaran.RPC.MVU.Tests.Node.fsproj") -o $nodeOut --noCache
    Stop-OnFailure "mvu (transpile tests/Fuaran.RPC.MVU.Tests/Node)"

    $global:LASTEXITCODE = 0
    $node = Get-Node
    if ($null -eq $node) {
        Write-Host "the mvu stage needs node, and there is no node on PATH" -ForegroundColor Red
        $global:LASTEXITCODE = 1
    }
    else {
        & $node.Source (Join-Path $nodeOut "Main.js")
    }
    Stop-OnFailure "mvu (the shared cases under Node)"
}

# 11. aspnetcore
if ($SkipAspNetCore) {
    Write-Skip "aspnetcore" "-SkipAspNetCore"
}
else {
    Write-Stage "aspnetcore"
    $packOut = Join-Path "artifacts" "pack"
    $id = "Fuaran.RPC.AspNetCore"
    Get-ChildItem -LiteralPath $packOut -Filter "$id.*.nupkg" -ErrorAction SilentlyContinue | Remove-Item -Force
    $global:LASTEXITCODE = 0
    $project = Join-Path "src" $id "$id.fsproj"
    if ($SkipBuild) {
        dotnet pack $project -c Debug -o $packOut --nologo
    }
    else {
        dotnet pack $project -c Debug -o $packOut --nologo --no-build
    }
    Stop-OnFailure "aspnetcore (pack src/$id)"

    $suite = Join-Path "tests" "Fuaran.RPC.AspNetCore.Tests"
    $global:LASTEXITCODE = 0
    if ($SkipBuild) {
        dotnet run --project $suite -c Debug -- --summary
    }
    else {
        dotnet run --project $suite -c Debug --no-build -- --summary
    }
    Stop-OnFailure "aspnetcore (Fuaran.RPC.AspNetCore.Tests)"
}

Write-Host "`nEvery stage that ran passed." -ForegroundColor Green

# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Modules Pester

# scripts/Run-Tests.ps1 is what every CI test job runs, so its verdict is the job's verdict. These tests run
# the real script against a small repository with a fake `dotnet` (and a fake `docker`, so the container
# cleanup it does after every run never touches a real container) first on PATH. The fake records each
# call, builds a test DLL for the configuration it is asked for, and answers `dotnet test` with a recorded
# output and exit code. The fakes are POSIX shell scripts, so these tests skip themselves on Windows.

BeforeDiscovery {
  $script:NoPosixShell = $IsWindows
}

BeforeAll {
  $script:Root = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..')).Path

  # A repository holding the real Run-Tests.ps1 and its modules, and one Unit test project in the solution.
  # Returns the repository path; the fakes live in <repo>/.fake.
  function New-FakeRepo([string]$TestType = 'Unit') {
    $repo = Join-Path $TestDrive ([guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path (Join-Path $repo 'scripts'), (Join-Path $repo 'tests' 'A.Tests'), (Join-Path $repo '.fake' 'bin') | Out-Null
    Copy-Item -LiteralPath (Join-Path $Root 'scripts' 'Run-Tests.ps1') -Destination (Join-Path $repo 'scripts')
    Copy-Item -LiteralPath (Join-Path $Root 'scripts' 'lib') -Destination (Join-Path $repo 'scripts') -Recurse
    Set-Content -LiteralPath (Join-Path $repo 'Whizbang.slnx') -Value '<Solution><Project Path="tests/A.Tests/A.Tests.csproj" /></Solution>'
    Set-Content -LiteralPath (Join-Path $repo 'tests' 'A.Tests' 'A.Tests.csproj') -Value "<Project><PropertyGroup><IsTestProject>true</IsTestProject><WhizbangTestType>$TestType</WhizbangTestType><WhizbangTestTags>Fake</WhizbangTestTags></PropertyGroup></Project>"

    $bin = Join-Path $repo '.fake' 'bin'
    # `dotnet build` writes A.Tests.dll under the configuration it was given (Debug when none, as the real
    # one does), unless FAKE_BUILD_NO_OUTPUT is set; `dotnet test` prints FAKE_TEST_OUTPUT and exits
    # FAKE_TEST_EXIT; `dotnet run` (the -Coverage path) does the same after writing a cobertura report under
    # its configuration's TestResults; `dotnet tool list` reports reportgenerator installed; `dotnet msbuild
    # -getProperty:TargetFrameworks` answers FAKE_FRAMEWORKS, or net10.0, the one framework the fake builds;
    # anything else succeeds. The fake reportgenerator only records its call.
    Set-Content -LiteralPath (Join-Path $bin 'dotnet') -Value @'
#!/bin/sh
echo "dotnet $*" >> "$FAKE_LOG"
cfg=Debug; prev=""
for a in "$@"; do
  if [ "$prev" = "--configuration" ] || [ "$prev" = "-c" ]; then cfg="$a"; fi
  prev="$a"
done
case "$1" in
  build)
    # What it builds: the project or solution filter it is given, else every project in Whizbang.slnx. Each
    # project built is logged as "built <name>" and gets its DLL (#2685).
    target=""
    for a in "$@"; do case "$a" in *.csproj|*.slnf) target="$a";; esac; done
    case "$target" in
      *.csproj) projs="$target";;
      *.slnf) projs=$(grep -o '"[^"]*\.csproj"' "$target" | tr -d '"');;
      *) projs=$(grep -o 'Path="[^"]*\.csproj"' "$FAKE_REPO/Whizbang.slnx" | sed 's/^Path="//; s/"$//');;
    esac
    for p in $projs; do
      case "$p" in /*) ;; *) p="$FAKE_REPO/$p";; esac
      name=$(basename "$p" .csproj)
      echo "built $name" >> "$FAKE_LOG"
      if [ -z "$FAKE_BUILD_NO_OUTPUT" ]; then
        mkdir -p "$(dirname "$p")/bin/$cfg/net10.0"
        touch "$(dirname "$p")/bin/$cfg/net10.0/$name.dll"
      fi
    done
    exit 0;;
  test)
    # As the platform does with --results-directory-layout per-module: each module's results under
    # <results directory>/<assembly>/<framework>_<runtime>. Without it they would land in ./TestResults.
    rd=""; mods=""; layout=""; prev=""
    for a in "$@"; do
      case "$prev" in
        --results-directory) rd="$a";;
        --test-modules) mods="$a";;
        --results-directory-layout) layout="$a";;
      esac
      prev="$a"
    done
    if [ -n "$rd" ] && [ "$layout" = "per-module" ]; then
      echo "$mods" | tr ';' '\n' | while read -r m; do
        [ -n "$m" ] || continue
        name=$(basename "$m" .dll); fw=$(basename "$(dirname "$m")")
        mkdir -p "$rd/$name/${fw}_x64"
        echo '<TestRun />' > "$rd/$name/${fw}_x64/${name}_${fw}_x64.trx"
        echo '<coverage line-rate="1" />' > "$rd/$name/${fw}_x64/run.cobertura.xml"
      done
    else
      mkdir -p TestResults && echo '<TestRun />' > TestResults/cwd.trx
    fi
    # The stalled-test report settings the modules inherit (#2733), and the report a stalled module writes.
    echo "stall-report after=$WHIZBANG_STALLED_TEST_REPORT_AFTER directory=$WHIZBANG_STALLED_TEST_REPORT_DIRECTORY" >> "$FAKE_LOG"
    if [ -n "$FAKE_STALL_REPORT" ] && [ -n "$WHIZBANG_STALLED_TEST_REPORT_DIRECTORY" ]; then
      mkdir -p "$WHIZBANG_STALLED_TEST_REPORT_DIRECTORY"
      echo "$FAKE_STALL_REPORT" > "$WHIZBANG_STALLED_TEST_REPORT_DIRECTORY/A.Tests_99_stalled.log"
    fi
    if [ -n "$FAKE_TEST_OUTPUT" ]; then cat "$FAKE_TEST_OUTPUT"; fi
    exit "${FAKE_TEST_EXIT:-0}";;
  run)
    mkdir -p "$FAKE_REPO/tests/A.Tests/bin/$cfg/net10.0/TestResults"
    echo '<coverage line-rate="1" />' > "$FAKE_REPO/tests/A.Tests/bin/$cfg/net10.0/TestResults/run.cobertura.xml"
    if [ -n "$FAKE_TEST_OUTPUT" ]; then cat "$FAKE_TEST_OUTPUT"; fi
    exit "${FAKE_TEST_EXIT:-0}";;
  tool)
    echo "dotnet-reportgenerator-globaltool   5.4.0   reportgenerator"
    exit 0;;
  msbuild)
    # A project's own frameworks (-Framework asks which a selected project targets, #2427): its fake-targets file,
    # or the build's.
    case "$*" in *-getProperty:TargetFramework\ *)
      t=$(cat "$(dirname "$2")/fake-targets" 2>/dev/null || echo "${FAKE_FRAMEWORKS:-net10.0}")
      echo "{\"Properties\":{\"TargetFramework\":\"\",\"TargetFrameworks\":\"$t\"}}"
      exit 0;;
    esac
    # The release frameworks (#3167): a project that always targets them may be tested on one the development build
    # does not target. The build's own frameworks unless a test names others.
    case "$*" in *-getProperty:WhizbangReleaseTargetFrameworks*) echo "${FAKE_RELEASE_FRAMEWORKS:-${FAKE_FRAMEWORKS:-net10.0}}"; exit 0;; esac
    # The runner reads the frameworks to test from Directory.Build.props (#2135); this repository builds one
    # unless a test names more, as a release build does.
    case "$*" in *TargetFrameworks*) echo "${FAKE_FRAMEWORKS:-net10.0}";; esac
    exit 0;;
  *) exit 0;;
esac
'@
    Set-Content -LiteralPath (Join-Path $bin 'reportgenerator') -Value "#!/bin/sh`necho `"reportgenerator `$*`" >> `"`$FAKE_LOG`"`nexit 0"
    Set-Content -LiteralPath (Join-Path $bin 'docker') -Value "#!/bin/sh`nexit 0"
    chmod +x (Join-Path $bin 'dotnet') (Join-Path $bin 'reportgenerator') (Join-Path $bin 'docker')
    $repo
  }

  # Adds a second Unit test project, B.Tests, to the solution, targeting $Targets (';'-separated, as MSBuild
  # evaluates it) and built for $Built.
  function Add-ProjectB([string]$Repo, [string]$Targets, [string[]]$Built) {
    $dir = Join-Path $Repo 'tests' 'B.Tests'
    New-Item -ItemType Directory -Path $dir -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $dir 'B.Tests.csproj') -Value '<Project><PropertyGroup><IsTestProject>true</IsTestProject><WhizbangTestType>Unit</WhizbangTestType><WhizbangTestTags>Fake</WhizbangTestTags></PropertyGroup></Project>'
    Set-Content -LiteralPath (Join-Path $dir 'fake-targets') -Value $Targets
    Set-Content -LiteralPath (Join-Path $Repo 'Whizbang.slnx') -Value '<Solution><Project Path="tests/A.Tests/A.Tests.csproj" /><Project Path="tests/B.Tests/B.Tests.csproj" /></Solution>'
    foreach ($framework in $Built) {
      $bin = Join-Path $dir 'bin' 'Release' $framework
      New-Item -ItemType Directory -Path $bin -Force | Out-Null
      New-Item -ItemType File -Path (Join-Path $bin 'B.Tests.dll') -Force | Out-Null
    }
  }

  # Marks the test project as built for a configuration, as a CI download of the build output does.
  function Set-Built([string]$Repo, [string]$Configuration, [string[]]$Frameworks = @('net10.0')) {
    foreach ($framework in $Frameworks) {
      $dir = Join-Path $Repo 'tests' 'A.Tests' 'bin' $Configuration $framework
      New-Item -ItemType Directory -Path $dir -Force | Out-Null
      New-Item -ItemType File -Path (Join-Path $dir 'A.Tests.dll') -Force | Out-Null
    }
  }

  # Runs the copied Run-Tests.ps1 in a child pwsh with the fakes first on PATH. `dotnet test` prints
  # $TestOutput and exits $TestExitCode. $Frameworks is what the build targets, ';'-separated as MSBuild
  # prints it (net10.0 when empty). Returns the exit code, the combined output and the fake's call log.
  function Invoke-RunTests {
    param([string]$Repo, [string[]]$Arguments, [string]$TestOutput = '', [int]$TestExitCode = 0, [switch]$BuildWritesNothing, [string]$Frameworks = '', [string]$StallReport = '', [string]$ReleaseFrameworks = '')
    $outputFile = Join-Path $Repo '.fake' 'test-output.txt'
    $log = Join-Path $Repo '.fake' 'calls.log'
    Set-Content -LiteralPath $outputFile -Value $TestOutput
    Set-Content -LiteralPath $log -Value ''
    $saved = @{ PATH = $env:PATH; FAKE_LOG = $env:FAKE_LOG; FAKE_REPO = $env:FAKE_REPO; FAKE_TEST_OUTPUT = $env:FAKE_TEST_OUTPUT; FAKE_TEST_EXIT = $env:FAKE_TEST_EXIT; FAKE_BUILD_NO_OUTPUT = $env:FAKE_BUILD_NO_OUTPUT; FAKE_FRAMEWORKS = $env:FAKE_FRAMEWORKS; FAKE_RELEASE_FRAMEWORKS = $env:FAKE_RELEASE_FRAMEWORKS; GITHUB_ACTIONS = $env:GITHUB_ACTIONS; FAKE_STALL_REPORT = $env:FAKE_STALL_REPORT; WHIZBANG_STALLED_TEST_REPORT_AFTER = $env:WHIZBANG_STALLED_TEST_REPORT_AFTER; WHIZBANG_STALLED_TEST_REPORT_DIRECTORY = $env:WHIZBANG_STALLED_TEST_REPORT_DIRECTORY }
    try {
      $env:PATH = "$(Join-Path $Repo '.fake' 'bin')$([IO.Path]::PathSeparator)$($saved.PATH)"
      $env:FAKE_LOG = $log
      $env:FAKE_REPO = $Repo
      $env:FAKE_TEST_OUTPUT = $outputFile
      $env:FAKE_TEST_EXIT = "$TestExitCode"
      $env:FAKE_BUILD_NO_OUTPUT = if ($BuildWritesNothing) { '1' } else { $null }
      $env:FAKE_FRAMEWORKS = if ($Frameworks) { $Frameworks } else { $null }
      $env:FAKE_RELEASE_FRAMEWORKS = if ($ReleaseFrameworks) { $ReleaseFrameworks } else { $null }
      $env:GITHUB_ACTIONS = $null
      $env:FAKE_STALL_REPORT = if ($StallReport) { $StallReport } else { $null }
      Push-Location $Repo
      try {
        $out = & pwsh -NoProfile -File (Join-Path $Repo 'scripts' 'Run-Tests.ps1') @Arguments 2>&1 | Out-String
        $code = $LASTEXITCODE
      } finally {
        Pop-Location
      }
    } finally {
      foreach ($k in $saved.Keys) { Set-Item -Path "env:$k" -Value $saved[$k] }
    }
    [pscustomobject]@{ ExitCode = $code; Output = $out; Calls = @(Get-Content -LiteralPath $log | Where-Object { $_ }) }
  }

  # What `dotnet test` prints when a test module's process dies partway through (a stack overflow here):
  # the runtime's own report, the platform's "didn't exit gracefully" line, a module error counted as
  # `error: 1`, and the counts of only the tests that ran before it died. Exit code 7 is the platform's
  # "test host process exited non-gracefully".
  $script:CrashOutput = @'
Stack overflow.
Repeat 2000 times:
--------------------------------
   at A.Tests.Recursive.Next()
--------------------------------
[+10/x0/?0] A.Tests.dll (net10.0|arm64)
Test application process didn't exit gracefully, exit code is '7'
Test run summary: Aborted! - A.Tests.dll (net10.0|arm64)
  total: 10
  failed: 0
  succeeded: 10
  skipped: 0
  error: 1
'@

  # A module that stopped making progress (#2731): the hang dump fired, taking the dump threw, the runtime aborted the
  # process (exit 134), and `dotnet test` printed only the module's error and the counts of the tests that finished.
  # The thousand-odd tests still queued never ran, so this is a crash, not cleanup noise.
  $script:HangDumpOutput = @'
Hang dump timeout of '00:10:00' expired
Dumping process 3528 - dotnet
Error while taking dump of process 3528 - dotnet: System.ArgumentException: A BadImageFormatException has been thrown while parsing the signature.
Unhandled exception. System.ArgumentException: A BadImageFormatException has been thrown while parsing the signature.
   at Microsoft.Testing.Platform.Hosts.CommonHost.RunAsync()
A.Tests.dll (net10.0|arm64) failed [+10/x0/?0] (11m 31s)
Exit code: 134
Test run summary: Failed!
  total: 10
  failed: 0
  succeeded: 10
  skipped: 0
  error: 1
Test run completed with non-success exit code: 134.
'@

  # A crash the platform reports only by its exit code: no runtime or platform message reached the output.
  $script:SilentCrashOutput = @'
Test run summary: Aborted! - A.Tests.dll (net10.0|arm64)
  total: 10
  failed: 0
  succeeded: 10
  skipped: 0
  error: 1
'@

  # Every test ran and passed; the named pipe broke while the test host was being torn down. This is the
  # cleanup noise the script tolerates with a warning.
  $script:CleanupNoiseOutput = @'
Test run summary: Passed! - A.Tests.dll (net10.0|arm64)
  total: 10
  failed: 0
  succeeded: 10
  skipped: 0
  error: 1
System.IO.IOException: Broken pipe
   at System.IO.Pipes.PipeStream.WriteCore(ReadOnlySpan`1 buffer)
   at Microsoft.Testing.Platform.IPC.NamedPipeServer.SendMessageAsync()
'@
}

Describe 'Run-Tests.ps1 reports a crashed test process as a failure (#2231)' -Skip:$NoPosixShell {
  It 'fails a <Mode> run whose test process crashed, naming the crash' -ForEach @(
    @{ Mode = 'Unit' }, @{ Mode = 'AiUnit' }) {
    $repo = New-FakeRepo
    Set-Built $repo 'Release'
    $r = Invoke-RunTests -Repo $repo -Arguments @('-Mode', $Mode, '-Configuration', 'Release', '-NoBuild') -TestOutput $CrashOutput -TestExitCode 7
    ($r.Calls -join "`n") | Should -Match '(?m)^dotnet test .*--test-modules tests/A\.Tests/bin/Release/net10\.0/A\.Tests\.dll' -Because 'the test step must have run, or a failure here would prove nothing'
    $r.ExitCode | Should -Not -Be 0
    $r.Output | Should -Match 'TEST PROCESS CRASHED'
    $r.Output | Should -Match "didn't exit gracefully"
    $r.Output | Should -Not -Match 'cleanup noise'
  }

  It 'fails a <Mode> run whose test process exited with code 7 and printed nothing about it' -ForEach @(
    @{ Mode = 'Unit' }, @{ Mode = 'AiUnit' }) {
    $repo = New-FakeRepo
    Set-Built $repo 'Release'
    $r = Invoke-RunTests -Repo $repo -Arguments @('-Mode', $Mode, '-Configuration', 'Release', '-NoBuild') -TestOutput $SilentCrashOutput -TestExitCode 7
    $r.ExitCode | Should -Not -Be 0
    $r.Output | Should -Match 'TEST PROCESS CRASHED'
    $r.Output | Should -Match 'exit code 7'
  }

  It 'fails a <Mode> run whose test module the hang dump killed, naming the hang (#2731)' -ForEach @(
    @{ Mode = 'Unit' }, @{ Mode = 'AiUnit' }) {
    $repo = New-FakeRepo
    Set-Built $repo 'Release'
    $r = Invoke-RunTests -Repo $repo -Arguments @('-Mode', $Mode, '-Configuration', 'Release', '-NoBuild') -TestOutput $HangDumpOutput -TestExitCode 1
    ($r.Calls -join "`n") | Should -Match '(?m)^dotnet test ' -Because 'the test step must have run, or a failure here would prove nothing'
    $r.ExitCode | Should -Not -Be 0
    $r.Output | Should -Not -Match 'cleanup noise'
    $r.Output | Should -Not -Match 'All tests passed'
  }

  It 'names the hang dump as the crash in an AiUnit run (#2731)' {
    $repo = New-FakeRepo
    Set-Built $repo 'Release'
    $r = Invoke-RunTests -Repo $repo -Arguments @('-Mode', 'AiUnit', '-Configuration', 'Release', '-NoBuild') -TestOutput $HangDumpOutput -TestExitCode 1
    $r.Output | Should -Match 'TEST PROCESS CRASHED'
    $r.Output | Should -Match "Hang dump timeout of '00:10:00' expired"
  }

  It 'still passes a <Mode> run whose only problem is a broken pipe after every test passed' -ForEach @(
    @{ Mode = 'Unit' }, @{ Mode = 'AiUnit' }) {
    $repo = New-FakeRepo
    Set-Built $repo 'Release'
    $r = Invoke-RunTests -Repo $repo -Arguments @('-Mode', $Mode, '-Configuration', 'Release', '-NoBuild') -TestOutput $CleanupNoiseOutput -TestExitCode 1
    ($r.Calls -join "`n") | Should -Match '(?m)^dotnet test ' -Because 'the test step must have run'
    $r.ExitCode | Should -Be 0
    $r.Output | Should -Match 'cleanup noise'
    $r.Output | Should -Not -Match 'TEST PROCESS CRASHED'
  }
}

# A test module that hangs holds its suite until the job's own limit cancels it, which writes no result, takes no dump
# and leaves no trace of which test hung (#2402). -HangDumpTimeout hands every module the testing platform's hang dump:
# after that long with no test activity the module dumps itself, names the tests still running, and is killed, so the
# job fails while it still has time to upload the dump.
Describe 'Run-Tests.ps1 -HangDumpTimeout (#2402)' -Skip:$NoPosixShell {
  BeforeAll {
    $script:Passing = @'
Test run summary: Passed! - A.Tests.dll (net10.0|arm64)
  total: 3
  failed: 0
  succeeded: 3
  skipped: 0
'@
  }

  It 'gives every test module a hang dump after <Timeout> in a <Mode> run' -ForEach @(
    @{ Mode = 'Unit'; Type = 'Unit'; Timeout = '7m' }
    @{ Mode = 'AiUnit'; Type = 'Unit'; Timeout = '90s' }
    @{ Mode = 'Component'; Type = 'Component'; Timeout = '1h' }
    @{ Mode = 'Integration'; Type = 'Integration'; Timeout = '30m' }) {
    $repo = New-FakeRepo -TestType $Type
    Set-Built $repo 'Release'
    $r = Invoke-RunTests -Repo $repo -Arguments @('-Mode', $Mode, '-Configuration', 'Release', '-NoBuild', '-ModuleCoverage', '-HangDumpTimeout', $Timeout) -TestOutput $Passing
    ($r.Calls -join "`n") | Should -Match "(?m)^dotnet test .*--hangdump --hangdump-timeout $Timeout( |$)"
    $r.ExitCode | Should -Be 0
  }

  It 'takes no hang dump unless asked' {
    $repo = New-FakeRepo
    Set-Built $repo 'Release'
    $r = Invoke-RunTests -Repo $repo -Arguments @('-Mode', 'Unit', '-Configuration', 'Release', '-NoBuild') -TestOutput $Passing
    ($r.Calls -join "`n") | Should -Match '(?m)^dotnet test ' -Because 'the test step must have run, or the absence below would prove nothing'
    ($r.Calls -join "`n") | Should -Not -Match '--hangdump'
    $r.ExitCode | Should -Be 0
  }

  It 'refuses the timeout <Timeout>, which the platform would read differently or not at all' -ForEach @(
    @{ Timeout = '7' }, @{ Timeout = '7min' }, @{ Timeout = '0m' }, @{ Timeout = '-5m' }) {
    $repo = New-FakeRepo
    Set-Built $repo 'Release'
    $r = Invoke-RunTests -Repo $repo -Arguments @('-Mode', 'Unit', '-Configuration', 'Release', '-NoBuild', '-HangDumpTimeout', $Timeout) -TestOutput $Passing
    ($r.Calls -join "`n") | Should -Not -Match '(?m)^dotnet test '
    $r.ExitCode | Should -Not -Be 0
    $r.Output | Should -Match 'HangDumpTimeout'
    $r.Output | Should -Not -Match 'cannot be found that matches parameter name' -Because 'the script must know the parameter and refuse the value'
  }

  It 'refuses it with -Coverage, whose per-project runs would silently not take it' {
    $repo = New-FakeRepo
    Set-Built $repo 'Release'
    $r = Invoke-RunTests -Repo $repo -Arguments @('-Mode', 'AiUnit', '-Coverage', '-Configuration', 'Release', '-NoBuild', '-HangDumpTimeout', '5m') -TestOutput $Passing
    ($r.Calls -join "`n") | Should -Not -Match '(?m)^dotnet (test|run) '
    $r.ExitCode | Should -Not -Be 0
    $r.Output | Should -Match '-HangDumpTimeout and -Coverage'
    $r.Output | Should -Not -Match 'ScriptHalted'
  }

  # The refusal this one is modeled on lost its message the same way: Write-Error under the script's error trap
  # printed only ScriptHalted.
  It 'names -Coverage and -ModuleCoverage as alternatives when both are given' {
    $repo = New-FakeRepo
    Set-Built $repo 'Release'
    $r = Invoke-RunTests -Repo $repo -Arguments @('-Mode', 'AiUnit', '-Coverage', '-ModuleCoverage', '-Configuration', 'Release', '-NoBuild') -TestOutput $Passing
    ($r.Calls -join "`n") | Should -Not -Match '(?m)^dotnet (test|run) '
    $r.ExitCode | Should -Not -Be 0
    $r.Output | Should -Match '-Coverage and -ModuleCoverage are alternatives'
    $r.Output | Should -Not -Match 'ScriptHalted'
  }
}

# A module that stops making progress is ended by the platform's hang dump, which names the tests still running only
# after it names the dump file; when that throws (#2733) the process aborts and the hung test goes unnamed. So with a
# hang dump every module also reports its own stalls (tests/StalledTestReport.cs) after half the timeout, to
# TestResults under the repository root, and the run prints what they wrote.
Describe 'Run-Tests.ps1 has stalled modules name their running tests (#2733)' -Skip:$NoPosixShell {
  BeforeAll {
    $script:Passing = @'
Test run summary: Passed! - A.Tests.dll (net10.0|arm64)
  total: 3
  failed: 0
  succeeded: 3
  skipped: 0
'@
  }

  It 'turns the report on for every module after half the hang dump timeout' {
    $repo = New-FakeRepo -TestType 'Component'
    Set-Built $repo 'Release'
    $r = Invoke-RunTests -Repo $repo -Arguments @('-Mode', 'Component', '-Configuration', 'Release', '-NoBuild', '-HangDumpTimeout', '10m') -TestOutput $Passing
    $results = Join-Path $repo 'TestResults'
    ($r.Calls -join "`n") | Should -Match "(?m)^stall-report after=300s directory=$([regex]::Escape($results))$"
    $r.ExitCode | Should -Be 0
  }

  It 'leaves the report off without a hang dump, even when the calling shell had it on' {
    $repo = New-FakeRepo
    Set-Built $repo 'Release'
    $env:WHIZBANG_STALLED_TEST_REPORT_AFTER = '1s'
    $env:WHIZBANG_STALLED_TEST_REPORT_DIRECTORY = '/somewhere/else'
    $r = Invoke-RunTests -Repo $repo -Arguments @('-Mode', 'Unit', '-Configuration', 'Release', '-NoBuild') -TestOutput $Passing
    ($r.Calls -join "`n") | Should -Match '(?m)^stall-report after= directory=$' -Because 'the test step must have run with the report off'
  }

  It 'prints what a stalled module wrote, in <Mode> mode' -ForEach @(@{ Mode = 'Component' }, @{ Mode = 'AiComponent' }) {
    $repo = New-FakeRepo -TestType 'Component'
    Set-Built $repo 'Release'
    $r = Invoke-RunTests -Repo $repo -Arguments @('-Mode', $Mode, '-Configuration', 'Release', '-NoBuild', '-HangDumpTimeout', '10m') -TestOutput $HangDumpOutput -TestExitCode 134 -StallReport '  [00:07:00] Ns.Class.NeverFinishesAsync'
    $r.Output | Should -Match 'A\.Tests_99_stalled\.log'
    $r.Output | Should -Match 'Ns\.Class\.NeverFinishesAsync'
    $r.ExitCode | Should -Not -Be 0
  }

  It 'removes a report an earlier run left before it starts' {
    $repo = New-FakeRepo -TestType 'Component'
    Set-Built $repo 'Release'
    New-Item -ItemType Directory -Path (Join-Path $repo 'TestResults') | Out-Null
    Set-Content -LiteralPath (Join-Path $repo 'TestResults' 'Old.Tests_1_stalled.log') -Value '  [00:09:00] Ns.Old.FromYesterdayAsync'
    $r = Invoke-RunTests -Repo $repo -Arguments @('-Mode', 'Component', '-Configuration', 'Release', '-NoBuild', '-HangDumpTimeout', '10m') -TestOutput $Passing
    $r.Output | Should -Not -Match 'FromYesterdayAsync'
    Test-Path -LiteralPath (Join-Path $repo 'TestResults' 'Old.Tests_1_stalled.log') | Should -BeFalse
  }
}

# A test module whose process the runtime kills (an internal CLR error, an access violation, a FailFast) used to leave
# only an exit code: nothing to say what the process was doing (#2446). -CrashDumpType hands every module the testing
# platform's crash dump, so the process that dies writes a dump of that type for the suite to upload.
Describe 'Run-Tests.ps1 -CrashDumpType (#2446)' -Skip:$NoPosixShell {
  BeforeAll {
    $script:Passing = @'
Test run summary: Passed! - A.Tests.dll (net10.0|arm64)
  total: 3
  failed: 0
  succeeded: 3
  skipped: 0
'@
  }

  It 'gives every test module a <Type> crash dump in a <Mode> run, beside coverage and the hang dump' -ForEach @(
    @{ Mode = 'Unit'; TestType = 'Unit'; Type = 'Heap' }
    @{ Mode = 'AiUnit'; TestType = 'Unit'; Type = 'Mini' }
    @{ Mode = 'Component'; TestType = 'Component'; Type = 'Triage' }
    @{ Mode = 'Integration'; TestType = 'Integration'; Type = 'Full' }) {
    $repo = New-FakeRepo -TestType $TestType
    Set-Built $repo 'Release'
    $r = Invoke-RunTests -Repo $repo -Arguments @('-Mode', $Mode, '-Configuration', 'Release', '-NoBuild', '-ModuleCoverage', '-HangDumpTimeout', '10m', '-CrashDumpType', $Type) -TestOutput $Passing
    $calls = $r.Calls -join "`n"
    $calls | Should -Match "(?m)^dotnet test .*--crashdump --crashdump-type $Type( |$)"
    $calls | Should -Match '(?m)^dotnet test .*--coverage '
    $calls | Should -Match '(?m)^dotnet test .*--hangdump '
    $r.ExitCode | Should -Be 0
  }

  It 'takes no crash dump unless asked' {
    $repo = New-FakeRepo
    Set-Built $repo 'Release'
    $r = Invoke-RunTests -Repo $repo -Arguments @('-Mode', 'Unit', '-Configuration', 'Release', '-NoBuild') -TestOutput $Passing
    ($r.Calls -join "`n") | Should -Match '(?m)^dotnet test ' -Because 'the test step must have run, or the absence below would prove nothing'
    ($r.Calls -join "`n") | Should -Not -Match '--crashdump'
    $r.ExitCode | Should -Be 0
  }

  It 'refuses the type <Type>, which the platform does not know' -ForEach @(@{ Type = 'Huge' }, @{ Type = 'heapdump' }) {
    $repo = New-FakeRepo
    Set-Built $repo 'Release'
    $r = Invoke-RunTests -Repo $repo -Arguments @('-Mode', 'Unit', '-Configuration', 'Release', '-NoBuild', '-CrashDumpType', $Type) -TestOutput $Passing
    ($r.Calls -join "`n") | Should -Not -Match '(?m)^dotnet test '
    $r.ExitCode | Should -Not -Be 0
    $r.Output | Should -Match 'CrashDumpType'
    $r.Output | Should -Not -Match 'cannot be found that matches parameter name' -Because 'the script must know the parameter and refuse the value'
  }

  It 'refuses it with -Coverage, whose per-project runs would silently not take it' {
    $repo = New-FakeRepo
    Set-Built $repo 'Release'
    $r = Invoke-RunTests -Repo $repo -Arguments @('-Mode', 'AiUnit', '-Coverage', '-Configuration', 'Release', '-NoBuild', '-CrashDumpType', 'Heap') -TestOutput $Passing
    ($r.Calls -join "`n") | Should -Not -Match '(?m)^dotnet (test|run) '
    $r.ExitCode | Should -Not -Be 0
    $r.Output | Should -Match '-CrashDumpType and -Coverage'
    $r.Output | Should -Not -Match 'ScriptHalted'
  }
}

# A release build tests net10.0 and net11.0. An integration test module of each framework shares one broker and one
# database server with the other's, so two run at once read each other's dead letters and contend for the server.
Describe 'Get-TestModuleParallelism' {
  BeforeAll {
    Import-Module (Join-Path $Root 'scripts' 'lib' 'TestModuleParallelism.psm1') -Force
  }

  It 'runs one module at a time in a <Mode> run on net10.0 and net11.0' -ForEach @(
    @{ Mode = 'Integration' }, @{ Mode = 'AiIntegrations' }) {
    Get-TestModuleParallelism -Mode $Mode -Frameworks @('net10.0', 'net11.0') -Requested 0 -ProcessorCount 8 | Should -Be 1
  }

  It 'gives a <Mode> run on <Frameworks> the processor count' -ForEach @(
    @{ Mode = 'Integration'; Frameworks = @('net11.0') }
    @{ Mode = 'Unit'; Frameworks = @('net10.0', 'net11.0') }
    @{ Mode = 'Component'; Frameworks = @('net10.0', 'net11.0') }) {
    Get-TestModuleParallelism -Mode $Mode -Frameworks $Frameworks -Requested 0 -ProcessorCount 8 | Should -Be 8
  }

  It 'keeps a parallelism the caller asked for, on any frameworks' {
    Get-TestModuleParallelism -Mode 'Integration' -Frameworks @('net10.0', 'net11.0') -Requested 4 -ProcessorCount 8 | Should -Be 4
  }
}

# A release build tests net10.0 and net11.0, and CI runs each framework as its own job (#2427): -Framework narrows
# the run to one of the frameworks the build has, so the integration modules run in parallel again.
Describe 'Run-Tests.ps1 -Framework (#2427)' -Skip:$NoPosixShell {
  BeforeAll {
    $script:Passing = @'
Test run summary: Passed! - A.Tests.dll (net11.0|arm64)
  total: 3
  failed: 0
  succeeded: 3
  skipped: 0
'@
    $script:Processors = [Environment]::ProcessorCount
  }

  It 'runs only the <Framework> modules of a build on net10.0 and net11.0' -ForEach @(
    @{ Framework = 'net10.0'; Other = 'net11.0' }, @{ Framework = 'net11.0'; Other = 'net10.0' }) {
    $repo = New-FakeRepo
    Set-Built $repo 'Release' -Frameworks @('net10.0', 'net11.0')
    $r = Invoke-RunTests -Repo $repo -Frameworks 'net10.0;net11.0' -Arguments @('-Mode', 'Unit', '-Configuration', 'Release', '-NoBuild', '-Framework', $Framework) -TestOutput $Passing
    $calls = ($r.Calls -join "`n")
    $calls | Should -Match "(?m)^dotnet test .*--test-modules tests/A\.Tests/bin/Release/$([regex]::Escape($Framework))/A\.Tests\.dll"
    $calls | Should -Not -Match "bin/Release/$([regex]::Escape($Other))/"
    $r.ExitCode | Should -Be 0
  }

  It 'runs the integration modules of one framework in parallel on a build on net10.0 and net11.0' {
    $repo = New-FakeRepo -TestType 'Integration'
    Set-Built $repo 'Release' -Frameworks @('net10.0', 'net11.0')
    $r = Invoke-RunTests -Repo $repo -Frameworks 'net10.0;net11.0' -Arguments @('-Mode', 'Integration', '-Configuration', 'Release', '-NoBuild', '-Framework', 'net11.0') -TestOutput $Passing
    ($r.Calls -join "`n") | Should -Match "(?m)^dotnet test --max-parallel-test-modules $Processors .*bin/Release/net11\.0/A\.Tests\.dll"
    $r.ExitCode | Should -Be 0
  }

  It 'runs the integration modules one at a time on net10.0 and net11.0 without it' {
    $repo = New-FakeRepo -TestType 'Integration'
    Set-Built $repo 'Release' -Frameworks @('net10.0', 'net11.0')
    $r = Invoke-RunTests -Repo $repo -Frameworks 'net10.0;net11.0' -Arguments @('-Mode', 'Integration', '-Configuration', 'Release', '-NoBuild') -TestOutput $Passing
    ($r.Calls -join "`n") | Should -Match '(?m)^dotnet test --max-parallel-test-modules 1 '
    $r.ExitCode | Should -Be 0
  }

  # The samples target net11.0 alone, also in a release build, so a net10.0 leg has no output for them (#2427).
  It 'skips a project that does not target <Framework>, and runs one that does' -ForEach @(
    @{ Framework = 'net10.0'; RunsB = $false }, @{ Framework = 'net11.0'; RunsB = $true }) {
    $repo = New-FakeRepo
    Set-Built $repo 'Release' -Frameworks @('net10.0', 'net11.0')
    Add-ProjectB $repo 'net11.0' -Built @('net11.0')
    $r = Invoke-RunTests -Repo $repo -Frameworks 'net10.0;net11.0' -Arguments @('-Mode', 'Unit', '-Configuration', 'Release', '-NoBuild', '-Framework', $Framework) -TestOutput $Passing
    $test = (($r.Calls | Where-Object { $_ -match '^dotnet test ' }) -join "`n")
    $test | Should -Match "tests/A\.Tests/bin/Release/$([regex]::Escape($Framework))/A\.Tests\.dll"
    if ($RunsB) { $test | Should -Match 'tests/B\.Tests/bin/Release/net11\.0/B\.Tests\.dll' } else { $test | Should -Not -Match 'B\.Tests' }
    $r.ExitCode | Should -Be 0
  }

  It 'still refuses -NoBuild for a project that targets the framework and has no output for it' {
    $repo = New-FakeRepo
    Set-Built $repo 'Release' -Frameworks @('net10.0', 'net11.0')
    Add-ProjectB $repo 'net10.0;net11.0' -Built @('net11.0')
    $r = Invoke-RunTests -Repo $repo -Frameworks 'net10.0;net11.0' -Arguments @('-Mode', 'Unit', '-Configuration', 'Release', '-NoBuild', '-Framework', 'net10.0') -TestOutput $Passing
    ($r.Calls -join "`n") | Should -Not -Match '(?m)^dotnet test '
    $r.ExitCode | Should -Not -Be 0
    $r.Output | Should -Match '-NoBuild: this run selects 1 test project\(s\) with no Release build output.*B\.Tests'
  }

  # The EF Core suite targets every release framework on every branch (#3167), so its net10.0 leg runs on a development
  # build, which targets net11.0 alone; a project on the development framework is left out of that leg.
  It 'runs a project that targets a release framework the development build does not, and skips the rest' {
    $repo = New-FakeRepo
    Set-Built $repo 'Release' -Frameworks @('net11.0')
    Add-ProjectB $repo 'net10.0;net11.0' -Built @('net10.0', 'net11.0')
    $r = Invoke-RunTests -Repo $repo -Frameworks 'net11.0' -ReleaseFrameworks 'net10.0;net11.0' -Arguments @('-Mode', 'Unit', '-Configuration', 'Release', '-NoBuild', '-Framework', 'net10.0') -TestOutput $Passing
    $test = (($r.Calls | Where-Object { $_ -match '^dotnet test ' }) -join "`n")
    $test | Should -Match 'tests/B\.Tests/bin/Release/net10\.0/B\.Tests\.dll'
    $test | Should -Not -Match 'A\.Tests'
    $r.ExitCode | Should -Be 0
  }

  It 'refuses a framework neither the build nor a release targets' {
    $repo = New-FakeRepo
    Set-Built $repo 'Release' -Frameworks @('net11.0')
    $r = Invoke-RunTests -Repo $repo -Frameworks 'net11.0' -ReleaseFrameworks 'net10.0;net11.0' -Arguments @('-Mode', 'Unit', '-Configuration', 'Release', '-NoBuild', '-Framework', 'net9.0') -TestOutput $Passing
    ($r.Calls -join "`n") | Should -Not -Match '(?m)^dotnet test '
    $r.ExitCode | Should -Not -Be 0
    $r.Output | Should -Match '-Framework net9\.0 is not one this build or a release targets \(net11\.0;net10\.0\)'
  }

  It 'refuses a framework the build does not target' {
    $repo = New-FakeRepo
    Set-Built $repo 'Release' -Frameworks @('net10.0', 'net11.0')
    $r = Invoke-RunTests -Repo $repo -Frameworks 'net10.0;net11.0' -Arguments @('-Mode', 'Unit', '-Configuration', 'Release', '-NoBuild', '-Framework', 'net9.0') -TestOutput $Passing
    ($r.Calls -join "`n") | Should -Not -Match '(?m)^dotnet test '
    $r.ExitCode | Should -Not -Be 0
    $r.Output | Should -Match '-Framework net9\.0 is not one this build or a release targets \(net10\.0;net11\.0\)'
  }
}

# Coverage is measured on one framework, the development one (#2135). A release build runs each suite once per
# framework, and the other framework's leg runs its tests without collecting, so its reports never reach the gate.
Describe 'Run-Tests.ps1 -CoverageFramework' -Skip:$NoPosixShell {
  BeforeAll {
    $script:Passing = @'
Test run summary: Passed! - A.Tests.dll (net11.0|arm64)
  total: 3
  failed: 0
  succeeded: 3
  skipped: 0
'@
  }

  It 'with coverage measured on net11.0, <Case>' -ForEach @(
    @{ Case = 'collects it on the net11.0 leg'; Framework = 'net11.0'; Collects = $true },
    @{ Case = 'runs the net10.0 leg without it'; Framework = 'net10.0'; Collects = $false },
    @{ Case = 'collects it on a run of every framework'; Framework = ''; Collects = $true }) {
    $repo = New-FakeRepo
    Set-Built $repo 'Release' -Frameworks @('net10.0', 'net11.0')
    $arguments = @('-Mode', 'Unit', '-Configuration', 'Release', '-NoBuild', '-ModuleCoverage', '-CoverageFramework', 'net11.0')
    if ($Framework) { $arguments += @('-Framework', $Framework) }
    $r = Invoke-RunTests -Repo $repo -Frameworks 'net10.0;net11.0' -Arguments $arguments -TestOutput $Passing
    $test = (($r.Calls | Where-Object { $_ -match '^dotnet test ' }) -join "`n")
    $test | Should -Not -BeNullOrEmpty
    if ($Collects) {
      $test | Should -Match ' --coverage '
    } else {
      $test | Should -Not -Match '--coverage'
      $r.Output | Should -Match 'Coverage is measured on net11\.0 only; this net10\.0 leg runs its tests without collecting it\.'
    }
    $r.ExitCode | Should -Be 0
  }

  It 'collects coverage on every framework without it' {
    $repo = New-FakeRepo
    Set-Built $repo 'Release' -Frameworks @('net10.0', 'net11.0')
    $r = Invoke-RunTests -Repo $repo -Frameworks 'net10.0;net11.0' -Arguments @('-Mode', 'Unit', '-Configuration', 'Release', '-NoBuild', '-ModuleCoverage', '-Framework', 'net10.0') -TestOutput $Passing
    (($r.Calls | Where-Object { $_ -match '^dotnet test ' }) -join "`n") | Should -Match ' --coverage '
    $r.ExitCode | Should -Be 0
  }
}

Describe 'Run-Tests.ps1 builds the configuration it runs (#2244)' -Skip:$NoPosixShell {
  BeforeAll {
    $script:Passing = @'
Test run summary: Passed! - A.Tests.dll (net10.0|arm64)
  total: 3
  failed: 0
  succeeded: 3
  skipped: 0
'@
  }

  It 'builds <Configuration> for a <Mode> run that has no <Configuration> build output, then runs it' -ForEach @(
    @{ Mode = 'Unit'; Configuration = 'Release' }, @{ Mode = 'AiUnit'; Configuration = 'Release' }, @{ Mode = 'AiUnit'; Configuration = 'Debug' }) {
    $repo = New-FakeRepo
    $r = Invoke-RunTests -Repo $repo -Arguments @('-Mode', $Mode, '-Configuration', $Configuration) -TestOutput $Passing
    $calls = $r.Calls -join "`n"
    $calls | Should -Match "(?m)^dotnet build .*--configuration $Configuration( |$)"
    $calls | Should -Match "(?m)^dotnet test .*--test-modules tests/A\.Tests/bin/$Configuration/net10\.0/A\.Tests\.dll"
    $r.ExitCode | Should -Be 0
  }

  It 'names the error when the build leaves no <Configuration> test assembly for <Case>' -ForEach @(
    @{ Case = 'the mode'; Extra = @(); Configuration = 'Release' }
    @{ Case = 'a project filter'; Extra = @('-ProjectFilter', 'A'); Configuration = 'Release' }
    @{ Case = 'a tag'; Extra = @('-Tag', 'Fake'); Configuration = 'Release' }
    @{ Case = 'the mode in Debug'; Extra = @(); Configuration = 'Debug' }) {
    $repo = New-FakeRepo
    $r = Invoke-RunTests -Repo $repo -Arguments (@('-Mode', 'AiUnit', '-Configuration', $Configuration) + $Extra) -BuildWritesNothing
    ($r.Calls -join "`n") | Should -Match "(?m)^dotnet build .*--configuration $Configuration( |$)" -Because 'the build must have been attempted'
    ($r.Calls -join "`n") | Should -Not -Match '(?m)^dotnet test ' -Because 'there was nothing to run'
    $r.ExitCode | Should -Be 1
    $r.Output | Should -Match "No test assemblies found: .*bin/$Configuration/net10\.0"
    $r.Output | Should -Not -Match 'ScriptHalted'
  }

  It 'reads -Coverage results from the <Configuration> build it ran' -ForEach @(
    @{ Configuration = 'Release' }, @{ Configuration = 'Debug' }) {
    $repo = New-FakeRepo
    $r = Invoke-RunTests -Repo $repo -Arguments @('-Mode', 'AiUnit', '-Coverage', '-Configuration', $Configuration) -TestOutput $Passing
    $calls = $r.Calls -join "`n"
    $calls | Should -Match "(?m)^dotnet build .*--configuration $Configuration( |$)"
    $calls | Should -Match "(?m)^reportgenerator -reports:\S*tests/A\.Tests/bin/$Configuration/net10\.0/TestResults/run\.cobertura\.xml"
    $r.Output | Should -Not -Match 'No cobertura XML files found'
    $r.ExitCode | Should -Be 0
  }
}

# -Mode All, the default, passes the platform's own output through rather than parsing it as it goes, so it never set
# the pass, fail and skip totals the run history records at the end: under strict mode every run then ended in
# ScriptHalted, a failure, however its tests did. It reads them from the summary the platform printed.
Describe 'Run-Tests.ps1 -Mode All records its totals' -Skip:$NoPosixShell {
  It 'exits <Exit> for a <Case> run and records its counts in the run history' -ForEach @(
    @{ Case = 'passing'; Exit = 0; Output = "Test run summary: Passed! - A.Tests.dll (net10.0|arm64)`n  total: 3`n  failed: 0`n  succeeded: 3`n  skipped: 0"; Passed = 3; Failed = 0; Skipped = 0 }
    @{ Case = 'failing'; Exit = 1; Output = "Test run summary: Failed! - A.Tests.dll (net10.0|arm64)`n  total: 4`n  failed: 1`n  succeeded: 2`n  skipped: 1"; Passed = 2; Failed = 1; Skipped = 1 }
  ) {
    $repo = New-FakeRepo
    Set-Built $repo 'Release'
    $r = Invoke-RunTests -Repo $repo -Arguments @('-Mode', 'All', '-Configuration', 'Release', '-NoBuild', '-NoFailFast') -TestOutput $Output -TestExitCode $Exit
    $r.Output | Should -Not -Match 'ScriptHalted'
    $r.ExitCode | Should -Be $Exit
    $entry = Get-Content -LiteralPath (Join-Path $repo 'logs' 'test-runs.jsonl') | Select-Object -Last 1 | ConvertFrom-Json
    $entry.mode | Should -Be 'All'
    $entry.passed | Should -Be $Passed
    $entry.failed | Should -Be $Failed
    $entry.skipped | Should -Be $Skipped
  }
}

# A run that finds a project already built used to run that build as it was: `dotnet test --test-modules` builds
# nothing, and the build before it ran only when some project had no output at all. So a run tested whatever was
# last built, not the tree (#2685). Every mode now builds every project it runs, unless -NoBuild says the build
# output is already the tree's (CI). The fake `dotnet build` logs "built <name>" for each project it builds.
Describe 'Run-Tests.ps1 builds every project it runs (#2685)' -Skip:$NoPosixShell {
  BeforeAll {
    $script:Passing = @'
Test run summary: Passed! - A.Tests.dll (net10.0|arm64)
  total: 3
  failed: 0
  succeeded: 3
  skipped: 0
'@

    # The fake repository with a Unit (A.Tests), a Component (Comp.Tests) and an Integration (Integ.Tests) project
    # in the solution, each already built in Debug: stale output a run must not trust.
    function New-StaleRepo {
      $repo = New-FakeRepo
      foreach ($p in @(@{ Name = 'Comp.Tests'; Type = 'Component' }, @{ Name = 'Integ.Tests'; Type = 'Integration' })) {
        $dir = Join-Path $repo 'tests' $p.Name
        New-Item -ItemType Directory -Path $dir -Force | Out-Null
        Set-Content -LiteralPath (Join-Path $dir "$($p.Name).csproj") -Value "<Project><PropertyGroup><IsTestProject>true</IsTestProject><WhizbangTestType>$($p.Type)</WhizbangTestType><WhizbangTestTags>Fake</WhizbangTestTags></PropertyGroup></Project>"
      }
      Set-Content -LiteralPath (Join-Path $repo 'Whizbang.slnx') -Value '<Solution><Project Path="tests/A.Tests/A.Tests.csproj" /><Project Path="tests/Comp.Tests/Comp.Tests.csproj" /><Project Path="tests/Integ.Tests/Integ.Tests.csproj" /></Solution>'
      foreach ($name in 'A.Tests', 'Comp.Tests', 'Integ.Tests') {
        $bin = Join-Path $repo 'tests' $name 'bin' 'Debug' 'net10.0'
        New-Item -ItemType Directory -Path $bin -Force | Out-Null
        New-Item -ItemType File -Path (Join-Path $bin "$name.dll") -Force | Out-Null
      }
      $repo
    }

    # The projects a run ran: its `dotnet test --test-modules` modules and its `dotnet run --project` projects.
    function Get-RanProject([string[]]$Calls) {
      @(foreach ($call in $Calls) {
          if ($call -match '^dotnet test .*--test-modules (\S+)') {
            $Matches[1] -split ';' | Where-Object { $_ } | ForEach-Object { [IO.Path]::GetFileNameWithoutExtension($_) }
          } elseif ($call -match '^dotnet run --project (\S+)') {
            [IO.Path]::GetFileNameWithoutExtension($Matches[1])
          }
        }) | Sort-Object -Unique
    }

    function Get-BuiltProject([string[]]$Calls) {
      @($Calls | Where-Object { $_ -match '^built (\S+)$' } | ForEach-Object { ($_ -split ' ')[1] }) | Sort-Object -Unique
    }
  }

  It 'builds each project a <Mode> run runs<Case>' -ForEach @(
    @{ Mode = 'Unit'; Extra = @(); Case = ''; Runs = @('A.Tests') }
    @{ Mode = 'AiUnit'; Extra = @(); Case = ''; Runs = @('A.Tests') }
    @{ Mode = 'Component'; Extra = @(); Case = ''; Runs = @('Comp.Tests') }
    @{ Mode = 'AiComponent'; Extra = @(); Case = ''; Runs = @('Comp.Tests') }
    @{ Mode = 'Integration'; Extra = @(); Case = ''; Runs = @('Integ.Tests') }
    @{ Mode = 'AiIntegrations'; Extra = @(); Case = ''; Runs = @('Integ.Tests') }
    @{ Mode = 'All'; Extra = @(); Case = ''; Runs = @('A.Tests', 'Comp.Tests', 'Integ.Tests') }
    @{ Mode = 'Ai'; Extra = @(); Case = ''; Runs = @('A.Tests', 'Comp.Tests', 'Integ.Tests') }
    @{ Mode = 'AiComponent'; Extra = @('-ProjectFilter', 'Comp'); Case = ' with a project filter'; Runs = @('Comp.Tests') }
    @{ Mode = 'Ai'; Extra = @('-Tag', 'Fake'); Case = ' with a tag'; Runs = @('A.Tests', 'Comp.Tests', 'Integ.Tests') }
    @{ Mode = 'AiComponent'; Extra = @('-Coverage'); Case = ' with -Coverage'; Runs = @('Comp.Tests') }
  ) {
    $repo = New-StaleRepo
    $r = Invoke-RunTests -Repo $repo -Arguments (@('-Mode', $Mode, '-Configuration', 'Debug') + $Extra) -TestOutput $Passing
    $ran = @(Get-RanProject $r.Calls)
    $ran | Should -Be $Runs
    $built = @(Get-BuiltProject $r.Calls)
    foreach ($project in $ran) { $built | Should -Contain $project -Because "a $Mode run ran $project, so it must have built it first" }
    $r.ExitCode | Should -Be 0
  }

  It 'builds each project once when the build of the solution already covered it' {
    $repo = New-StaleRepo
    Remove-Item -LiteralPath (Join-Path $repo 'tests' 'Integ.Tests' 'bin') -Recurse -Force
    $r = Invoke-RunTests -Repo $repo -Arguments @('-Mode', 'AiComponent', '-Configuration', 'Debug') -TestOutput $Passing
    @($r.Calls | Where-Object { $_ -match '^built Comp\.Tests$' }).Count | Should -Be 1
    $r.ExitCode | Should -Be 0
  }

  It 'builds nothing with -NoBuild, whose build output is already the tree''s' {
    $repo = New-StaleRepo
    $r = Invoke-RunTests -Repo $repo -Arguments @('-Mode', 'AiComponent', '-Configuration', 'Debug', '-NoBuild') -TestOutput $Passing
    ($r.Calls -join "`n") | Should -Not -Match '(?m)^dotnet build '
    @(Get-RanProject $r.Calls) | Should -Be @('Comp.Tests')
    $r.ExitCode | Should -Be 0
  }

  It 'fails, running nothing, when the build of the projects it runs fails' {
    $repo = New-StaleRepo
    $fake = Join-Path $repo '.fake' 'bin' 'dotnet'
    (Get-Content -LiteralPath $fake -Raw).Replace("  build)`n", "  build)`n    echo 'error CS1002: ; expected'; exit 1`n") | Set-Content -LiteralPath $fake -NoNewline
    $r = Invoke-RunTests -Repo $repo -Arguments @('-Mode', 'AiComponent', '-Configuration', 'Debug') -TestOutput $Passing
    ($r.Calls -join "`n") | Should -Match '(?m)^dotnet build '
    ($r.Calls -join "`n") | Should -Not -Match '(?m)^dotnet test '
    $r.ExitCode | Should -Be 1
    $r.Output | Should -Match 'Build failed'
  }
}

# Run-PR.ps1 builds the solution once, then runs each suite with -NoBuild. When that build was skipped (-SkipBuild)
# or failed (and the run went on without -FailFast), -NoBuild would run whatever was last built (#2685), so a suite
# takes -NoBuild only after the build step succeeded.
Describe 'Get-RunTestsBuildArgument' {
  BeforeAll {
    Import-Module (Join-Path $Root 'scripts' 'lib' 'PR-Readiness-Common.psm1') -Force
  }

  It 'is <Expected> when the solution build <Case>' -ForEach @(
    @{ Case = 'succeeded'; Built = $true; Expected = '-NoBuild' }
    @{ Case = 'was skipped or failed'; Built = $false; Expected = '' }) {
    Get-RunTestsBuildArgument -SolutionBuilt $Built | Should -BeExactly $Expected
  }
}

# Since Testing Platform 2.5 `dotnet test` writes every module's results to TestResults under its working directory,
# the repository root for every suite, where no upload or coverage gate looks. The run asks for one directory per module
# and moves each back beside its DLL (scripts/lib/ModuleTestResults.psm1), on a failed run too: a failed suite still
# uploads its TRX and coverage. The fake `dotnet test` writes the platform's per-module layout when asked for it.
Describe 'Run-Tests.ps1 leaves each module''s results beside its DLL' -Skip:$NoPosixShell {
  BeforeAll {
    $script:Passing = @'
Test run summary: Passed! - A.Tests.dll (net10.0|arm64)
  total: 3
  failed: 0
  succeeded: 3
  skipped: 0
'@
    $script:Failing = @'
failed A.Tests.SomeTest (12ms)
Test run summary: Failed! - A.Tests.dll (net10.0|arm64)
  total: 3
  failed: 1
  succeeded: 2
  skipped: 0
'@
  }

  It 'puts the TRX and coverage of a <Case> <Mode> run in tests/A.Tests/bin/Release/net10.0/TestResults' -ForEach @(
    @{ Mode = 'Unit'; Case = 'passing'; Exit = 0 }
    @{ Mode = 'AiUnit'; Case = 'passing'; Exit = 0 }
    @{ Mode = 'Unit'; Case = 'failing'; Exit = 1 }
    @{ Mode = 'AiUnit'; Case = 'failing'; Exit = 1 }) {
    $repo = New-FakeRepo
    Set-Built $repo 'Release'
    $output = if ($Exit -eq 0) { $Passing } else { $Failing }
    $r = Invoke-RunTests -Repo $repo -Arguments @('-Mode', $Mode, '-Configuration', 'Release', '-NoBuild', '-ModuleCoverage', '-ReportTrx', '-NoFailFast') -TestOutput $output -TestExitCode $Exit
    ($r.Calls -join "`n") | Should -Match '(?m)^dotnet test .*--results-directory \S+ --results-directory-layout per-module'
    $results = Join-Path $repo 'tests' 'A.Tests' 'bin' 'Release' 'net10.0' 'TestResults'
    Join-Path $results 'A.Tests_net10.0_x64.trx' | Should -Exist
    Join-Path $results 'run.cobertura.xml' | Should -Exist
    # The run's own two files (#3235) belong there; a module's results do not.
    @(Get-ChildItem -Path (Join-Path $repo 'TestResults') -Recurse -File -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -ne 'coverage-run-started.txt' -and $_.Name -notlike 'run-tests_*_failed-output.log' }).Count |
      Should -Be 0 -Because 'no module''s result is left at the repository root'
    $r.ExitCode | Should -Be $Exit
  }
}

# -Coverage runs each project on its own and merges their cobertura reports. A project cut short mid-run leaves a
# truncated report whose unrun tests' lines would read as uncovered, so it is dropped from the merge: a project the
# script killed (143), any failure under fail-fast, and a crashed test process (#2231), which is cut short by
# definition. A project whose tests all ran and some failed still measured every line, so its report is kept.
# -NoFailFast throughout: under fail-fast every failure is dropped already, which would prove nothing here.
Describe 'Run-Tests.ps1 -Coverage drops the report of a crashed project (#2231)' -Skip:$NoPosixShell {
  BeforeAll {
    $script:Ran = @'
  total: 10
  failed: 0
  succeeded: 10
  skipped: 0
'@
    $script:FailedTest = @'
failed A.Tests.SomeTest (12ms)
  total: 10
  failed: 1
  succeeded: 9
  skipped: 0
'@
    $script:StackOverflow = "Stack overflow.`nRepeat 2000 times:`n   at A.Tests.Recursive.Next()`n"
  }

  It 'drops a <Type> project''s report when <Case>' -ForEach @(
    @{ Type = 'Unit'; Mode = 'AiUnit'; Case = 'it exited with code 7'; Exit = 7; Crash = $false }
    @{ Type = 'Unit'; Mode = 'AiUnit'; Case = 'it printed a crash line and exited 1'; Exit = 1; Crash = $true }
    @{ Type = 'Unit'; Mode = 'AiUnit'; Case = 'it printed a crash line and exited 0'; Exit = 0; Crash = $true }
    @{ Type = 'Integration'; Mode = 'AiIntegrations'; Case = 'it exited with code 7'; Exit = 7; Crash = $false }
    @{ Type = 'Integration'; Mode = 'AiIntegrations'; Case = 'it printed a crash line and exited 1'; Exit = 1; Crash = $true }
  ) {
    $repo = New-FakeRepo -TestType $Type
    $out = if ($Crash) { $StackOverflow + $Ran } else { $Ran }
    $r = Invoke-RunTests -Repo $repo -Arguments @('-Mode', $Mode, '-Coverage', '-NoFailFast', '-Configuration', 'Release') -TestOutput $out -TestExitCode $Exit
    ($r.Calls -join "`n") | Should -Match '(?m)^dotnet run --project ' -Because 'the project must have run, or a dropped report would prove nothing'
    $r.Output | Should -Match 'Excluded 1 truncated cobertura file\(s\) \(project cut short mid-run\): A\.Tests'
    ($r.Calls -join "`n") | Should -Not -Match '(?m)^reportgenerator ' -Because 'its report was the only one, so nothing is left to merge'
    $r.ExitCode | Should -Be 1 -Because 'a crashed project failed, whatever its exit code'
  }

  It 'keeps a <Type> project''s report when its tests ran and one failed' -ForEach @(
    @{ Type = 'Unit'; Mode = 'AiUnit' }, @{ Type = 'Integration'; Mode = 'AiIntegrations' }) {
    $repo = New-FakeRepo -TestType $Type
    $r = Invoke-RunTests -Repo $repo -Arguments @('-Mode', $Mode, '-Coverage', '-NoFailFast', '-Configuration', 'Release') -TestOutput $FailedTest -TestExitCode 2
    $r.Output | Should -Not -Match 'truncated cobertura'
    ($r.Calls -join "`n") | Should -Match '(?m)^reportgenerator -reports:\S*tests/A\.Tests/bin/Release/net10\.0/TestResults/run\.cobertura\.xml'
    $r.ExitCode | Should -Be 1
  }
}

# The new-code coverage gate counts the reports of the run it checks (#3235), which it knows by the start this script
# records in TestResults/coverage-run-started.txt. A run that collects no coverage leaves the last one's record alone.
Describe 'Run-Tests.ps1 records when a coverage run started (#3235)' -Skip:$NoPosixShell {
  BeforeAll {
    $script:Passing = "  total: 1`n  failed: 0`n  succeeded: 1`n  skipped: 0"
  }

  It 'records the start of a run with <Switch>' -ForEach @(@{ Switch = '-Coverage' }, @{ Switch = '-ModuleCoverage' }) {
    $repo = New-FakeRepo
    Set-Built $repo 'Release'
    $before = [DateTime]::UtcNow
    $r = Invoke-RunTests -Repo $repo -Arguments @('-Mode', 'AiUnit', $Switch, '-Configuration', 'Release', '-NoBuild') -TestOutput $Passing
    $r.ExitCode | Should -Be 0 -Because $r.Output
    $recorded = [DateTime]::Parse((Get-Content -LiteralPath (Join-Path $repo 'TestResults' 'coverage-run-started.txt') -Raw).Trim(), [cultureinfo]::InvariantCulture, 'RoundtripKind')
    $recorded.Kind | Should -Be 'Utc'
    $recorded | Should -BeGreaterOrEqual $before
    $report = Get-ChildItem -Path (Join-Path $repo 'tests') -Recurse -Filter '*.cobertura.xml'
    $report.Count | Should -Be 1
    $report[0].LastWriteTimeUtc | Should -BeGreaterOrEqual $recorded
  }

  It 'records nothing for a run without coverage' {
    $repo = New-FakeRepo
    Set-Built $repo 'Release'
    Invoke-RunTests -Repo $repo -Arguments @('-Mode', 'AiUnit', '-Configuration', 'Release', '-NoBuild') -TestOutput $Passing | Out-Null
    Join-Path $repo 'TestResults' 'coverage-run-started.txt' | Should -Not -Exist
  }
}

# The console shows a cut-down view of a failed run, so a failure whose shape it does not know loses its name (#3235).
# The full output is saved to a file, and the summary names the file.
Describe 'Run-Tests.ps1 keeps a failed run''s full output (#3235)' -Skip:$NoPosixShell {
  BeforeAll {
    $script:Passing = "  total: 1`n  failed: 0`n  succeeded: 1`n  skipped: 0"
    # A cause in the middle of the output, in no form the script recognizes, more than any console window from both ends.
    $script:Buried = ((1..200 | ForEach-Object { "before $_" }) + 'THE CAUSE nobody parses' + (1..200 | ForEach-Object { "after $_" }) + $Passing) -join "`n"
    function Get-SavedOutput([string]$Repo) { @(Get-ChildItem -Path $Repo -Recurse -File -Filter '*_failed-output.log') }
  }

  It 'saves a failed <Type> project''s output under its TestResults with -Coverage, and names the file in the summary' -ForEach @(
    @{ Type = 'Unit'; Mode = 'AiUnit' }, @{ Type = 'Integration'; Mode = 'AiIntegrations' }) {
    $repo = New-FakeRepo -TestType $Type
    $r = Invoke-RunTests -Repo $repo -Arguments @('-Mode', $Mode, '-Coverage', '-Configuration', 'Release') -TestOutput $Buried -TestExitCode 1
    $r.ExitCode | Should -Be 1
    $r.Output | Should -Not -Match 'THE CAUSE' -Because 'the console view stays cut down; were the line shown, this test would prove nothing'
    $saved = Get-SavedOutput $repo
    $saved.Count | Should -Be 1
    $saved[0].DirectoryName | Should -BeLike '*/tests/A.Tests/bin/Release/net10.0/TestResults'
    Get-Content -LiteralPath $saved[0].FullName -Raw | Should -Match '(?s)before 1\b.*THE CAUSE nobody parses.*after 200\b'
    ($r.Output -split 'Failed Projects:')[1] | Should -Match ([regex]::Escape($saved[0].Name))
  }

  It 'saves a <Case> run''s output under TestResults and names the file' -ForEach @(
    @{ Case = 'streamed AiUnit'; Mode = 'AiUnit'; Exit = 1 }
    @{ Case = 'streamed Unit'; Mode = 'Unit'; Exit = 1 }
    @{ Case = 'crashed AiUnit'; Mode = 'AiUnit'; Exit = 7 }) {
    $repo = New-FakeRepo
    Set-Built $repo 'Release'
    $r = Invoke-RunTests -Repo $repo -Arguments @('-Mode', $Mode, '-Configuration', 'Release', '-NoBuild') -TestOutput $Buried -TestExitCode $Exit
    $r.ExitCode | Should -Be 1
    $saved = Get-SavedOutput $repo
    $saved.Count | Should -Be 1
    $saved[0].DirectoryName | Should -BeLike '*/TestResults'
    Get-Content -LiteralPath $saved[0].FullName -Raw | Should -Match '(?s)before 1\b.*THE CAUSE nobody parses.*after 200\b'
    $r.Output | Should -Match ([regex]::Escape($saved[0].Name))
  }

  It 'saves nothing for a run that passed <Case>' -ForEach @(
    @{ Case = 'streamed'; Extra = @() }, @{ Case = 'with -Coverage'; Extra = @('-Coverage') }) {
    $repo = New-FakeRepo
    Set-Built $repo 'Release'
    $r = Invoke-RunTests -Repo $repo -Arguments (@('-Mode', 'AiUnit', '-Configuration', 'Release', '-NoBuild') + $Extra) -TestOutput $Buried
    $r.ExitCode | Should -Be 0 -Because $r.Output
    (Get-SavedOutput $repo).Count | Should -Be 0
    @(Get-ChildItem -Path (Join-Path $repo 'TestResults') -Filter '*output*' -ErrorAction SilentlyContinue).Count | Should -Be 0
  }
}

# The rules behind the verdict, one case each, without a child process.
Describe 'Get-TestRunVerdict' {
  BeforeAll {
    Import-Module (Join-Path $Root 'scripts' 'lib' 'TestRunVerdict.psm1') -Force
    function Get-Verdict([hashtable]$Overrides) {
      $a = @{ ExitCode = 0; Passed = 10; Failed = 0; InfrastructureErrors = 0; FailFastTriggered = $false; ProjectErrorCount = 0; BuildErrorCount = 0; CrashLines = @() }
      foreach ($k in $Overrides.Keys) { $a[$k] = $Overrides[$k] }
      Get-TestRunVerdict @a
    }
  }

  It 'is <Expected> for <Case>' -ForEach @(
    @{ Case = 'a clean run'; Overrides = @{}; Expected = $false }
    @{ Case = 'every test skipped (exit 8)'; Overrides = @{ ExitCode = 8 }; Expected = $false }
    @{ Case = 'a failed test'; Overrides = @{ Failed = 1; ExitCode = 2 }; Expected = $true }
    @{ Case = 'fail-fast'; Overrides = @{ FailFastTriggered = $true }; Expected = $true }
    @{ Case = 'a test project error'; Overrides = @{ ProjectErrorCount = 1 }; Expected = $true }
    @{ Case = 'a build error'; Overrides = @{ BuildErrorCount = 1 }; Expected = $true }
    @{ Case = 'a non-zero exit with no infrastructure error'; Overrides = @{ ExitCode = 1 }; Expected = $true }
    @{ Case = 'cleanup noise after passing tests'; Overrides = @{ ExitCode = 1; InfrastructureErrors = 1 }; Expected = $false }
    @{ Case = 'an infrastructure error with no passing test'; Overrides = @{ Passed = 0; ExitCode = 1; InfrastructureErrors = 1 }; Expected = $true }
    @{ Case = 'an infrastructure error on a zero exit with passing tests'; Overrides = @{ InfrastructureErrors = 1 }; Expected = $false }
    @{ Case = 'exit code 7'; Overrides = @{ ExitCode = 7; InfrastructureErrors = 1 }; Expected = $true }
    @{ Case = 'a crash line on a zero exit'; Overrides = @{ CrashLines = @('Stack overflow.') }; Expected = $true }
    @{ Case = 'cleanup-noise counts after a hang dump (#2731)'; Overrides = @{ ExitCode = 1; InfrastructureErrors = 1; CrashLines = @("Hang dump timeout of '00:10:00' expired") }; Expected = $true }
  ) {
    (Get-Verdict $Overrides).HasErrors | Should -Be $Expected
  }

  It 'never calls a crash cleanup noise, and marks its coverage partial' {
    $v = Get-Verdict @{ ExitCode = 7; InfrastructureErrors = 1; CrashLines = @("Test application process didn't exit gracefully, exit code is '7'") }
    $v.Crashed | Should -BeTrue
    $v.CleanupNoise | Should -BeFalse
    $v.HasTestFailures | Should -BeTrue
    $v.CrashReason | Should -Be "Test application process didn't exit gracefully, exit code is '7' (exit code 7)"
  }

  It 'names the crash lines alone when the exit code was zero' {
    (Get-Verdict @{ CrashLines = @('Stack overflow.', 'Test host process crashed') }).CrashReason | Should -Be 'Stack overflow.; Test host process crashed'
  }

  It 'names the exit code when no crash line was printed' {
    (Get-Verdict @{ ExitCode = 7 }).CrashReason | Should -Be 'the test process ended with exit code 7'
  }

  It 'gives no crash reason for a run that did not crash' {
    $v = Get-Verdict @{ ExitCode = 1; InfrastructureErrors = 1 }
    $v.Crashed | Should -BeFalse
    $v.CleanupNoise | Should -BeTrue
    $v.CrashReason | Should -Be ''
  }
}

Describe 'Select-TestProcessCrashLine' {
  BeforeAll {
    Import-Module (Join-Path $Root 'scripts' 'lib' 'TestRunVerdict.psm1') -Force
  }

  It 'selects <Line>' -ForEach @(
    @{ Line = "Test application process didn't exit gracefully, exit code is '7'" }
    @{ Line = 'Test host did not exit gracefully.' }
    @{ Line = 'The active run was aborted: Test host process crashed' }
    @{ Line = 'Stack overflow.' }
    @{ Line = "Hang dump timeout of '00:10:00' expired" }
    @{ Line = 'Unhandled exception. System.ArgumentException: A BadImageFormatException has been thrown' }
  ) {
    @(Select-TestProcessCrashLine -Line @("  $Line  ")) | Should -Be @($Line)
  }

  It 'selects nothing from ordinary output, blank lines or no lines' {
    @(Select-TestProcessCrashLine -Line @('  succeeded: 10', '', $null, 'System.IO.IOException: Broken pipe', 'a test named Stack overflow. guard', 'Assert.Throws: Unhandled exception. expected', 'The hang dump timeout is 10m')) | Should -HaveCount 0
    @(Select-TestProcessCrashLine -Line $null) | Should -HaveCount 0
    @(Select-TestProcessCrashLine -Line @()) | Should -HaveCount 0
  }
}

Describe 'Write-TestProcessCrash' {
  BeforeAll {
    Import-Module (Join-Path $Root 'scripts' 'lib' 'TestRunVerdict.psm1') -Force
  }

  It 'writes a workflow error annotation under GitHub Actions' {
    $saved = $env:GITHUB_ACTIONS
    try {
      $env:GITHUB_ACTIONS = 'true'
      $out = Write-TestProcessCrash -Verdict ([pscustomobject]@{ CrashReason = 'Stack overflow.' }) -Passed 3 6>&1 | Out-String
    } finally {
      $env:GITHUB_ACTIONS = $saved
    }
    $out | Should -Match '::error::TEST PROCESS CRASHED after 3 passing test\(s\); the rest of the suite never ran\. Cause: Stack overflow\.'
  }
}

# The images the selected projects' fixtures start are pulled before the tests, where no test's timeout runs (#3309).
# scripts/lib/TestFixtureImages.psm1 reads which; its own tests are TestFixtureImages.Tests.ps1.
Describe 'Run-Tests.ps1 pulls the fixture images before the tests start (#3309)' -Skip:$NoPosixShell {
  BeforeAll {
    function New-ImageRepo([string]$TestType) {
      $repo = New-FakeRepo -TestType $TestType
      # `docker image inspect` finds nothing local, so each image is pulled.
      Set-Content -LiteralPath (Join-Path $repo '.fake' 'bin' 'docker') -Value @'
#!/bin/sh
echo "docker $*" >> "$FAKE_LOG"
case "$1" in
  image) exit 1;;
  inspect) echo running;;
esac
exit 0
'@
      $containers = Join-Path $repo 'src' 'Whizbang.Testing' 'Containers'
      New-Item -ItemType Directory -Path $containers | Out-Null
      Set-Content -LiteralPath (Join-Path $containers 'FakeImages.cs') -Value 'public const string EMULATOR = "registry.example/emulator:1"; public const string OTHER = "registry.example/other:1";'
      Set-Content -LiteralPath (Join-Path $repo 'tests' 'A.Tests' 'Fixture.cs') -Value 'Start(FakeImages.EMULATOR);'
      Set-Built $repo 'Release'
      $repo
    }
  }

  It 'an Integration run pulls what its projects start, and nothing else, before it runs them' {
    $r = Invoke-RunTests -Repo (New-ImageRepo 'Integration') -Arguments @('-Mode', 'Integration', '-Configuration', 'Release', '-NoBuild', '-NoFailFast')
    $r.ExitCode | Should -Be 0
    $calls = @($r.Calls)
    @($calls | Where-Object { $_ -like 'docker pull*' }) | Should -Be 'docker pull --quiet registry.example/emulator:1'
    $calls.IndexOf('docker pull --quiet registry.example/emulator:1') | Should -BeLessThan ($calls.IndexOf(@($calls | Where-Object { $_ -like 'dotnet test*' })[0]))
  }

  It 'a Unit run pulls nothing' {
    $r = Invoke-RunTests -Repo (New-ImageRepo 'Unit') -Arguments @('-Mode', 'Unit', '-Configuration', 'Release', '-NoBuild', '-NoFailFast')
    $r.ExitCode | Should -Be 0
    @($r.Calls | Where-Object { $_ -like 'docker pull*' }) | Should -BeNullOrEmpty
  }
}

# Several runs share one Docker on a build server, and the first to finish used to remove every whizbang-test-*
# container (the shared postgres and rabbitmq among them) and every Testcontainers reaper, failing the runs still
# in progress (#2952). A run now removes nothing by default; -FullCleanup and -CleanupOnly remove them only when
# asked. The fake `docker` logs each call and lists the shared containers, another run's Service Bus emulator pair
# and another run's reaper.
Describe 'Run-Tests.ps1 removes no other run''s containers (#2952)' -Skip:$NoPosixShell {
  BeforeAll {
    function New-DockerFakeRepo([string]$TestType) {
      $repo = New-FakeRepo -TestType $TestType
      Set-Content -LiteralPath (Join-Path $repo '.fake' 'bin' 'docker') -Value @'
#!/bin/sh
echo "docker $*" >> "$FAKE_LOG"
case "$1" in
  ps)
    case "$*" in
      *name=whizbang-test-*)
        case "$*" in
          *Names*) printf 'id-pg whizbang-test-postgres\nid-rabbit whizbang-test-rabbitmq\nid-sb whizbang-test-servicebus-transport-0\nid-mssql whizbang-test-mssql-transport-0\n';;
          *) printf 'id-pg\nid-rabbit\nid-sb\nid-mssql\n';;
        esac;;
      *testcontainers/ryuk*) printf 'id-ryuk-other\n';;
    esac;;
  inspect) echo running;;
esac
exit 0
'@
      Set-Built $repo 'Release'
      $repo
    }

    $script:AllIds = 'id-pg', 'id-rabbit', 'id-sb', 'id-mssql', 'id-ryuk-other'
    $script:CommonArgs = @('-Configuration', 'Release', '-NoBuild', '-NoFailFast')

    # The containers the run stopped or removed, and whether it pruned anything.
    function Get-Removed($Result) { @($Result.Calls | Where-Object { $_ -match '^docker (stop|rm) ' } | ForEach-Object { ($_ -split ' ')[2] } | Sort-Object -Unique) }
    function Get-Pruned($Result) { @($Result.Calls | Where-Object { $_ -match '^docker (network|volume) prune' }) }
  }

  It 'a <Case> run removes no container and prunes nothing' -ForEach @(
    @{ Case = 'default Unit'; TestType = 'Unit'; Mode = 'Unit'; Extra = @() }
    @{ Case = 'default Integration'; TestType = 'Integration'; Mode = 'Integration'; Extra = @() }
    @{ Case = '-Cleanup:$false Integration'; TestType = 'Integration'; Mode = 'Integration'; Extra = @('-Cleanup:$false') }
  ) {
    $repo = New-DockerFakeRepo $TestType
    $r = Invoke-RunTests -Repo $repo -Arguments (@('-Mode', $Mode) + $CommonArgs + $Extra)
    $r.Output | Should -Not -Match 'ScriptHalted'
    $r.ExitCode | Should -Be 0
    $r.Calls | Should -Contain ($r.Calls | Where-Object { $_ -like 'dotnet test*' } | Select-Object -First 1)
    @($r.Calls | Where-Object { $_ -like 'dotnet test*' }).Count | Should -BeGreaterThan 0
    Get-Removed $r | Should -BeNullOrEmpty
    Get-Pruned $r | Should -BeNullOrEmpty
  }

  It 'an Integration run still starts the shared containers it needs' {
    $repo = New-DockerFakeRepo 'Integration'
    $r = Invoke-RunTests -Repo $repo -Arguments (@('-Mode', 'Integration') + $CommonArgs)
    $r.Calls | Should -Contain 'docker inspect --format={{.State.Status}} whizbang-test-rabbitmq'
    $r.Calls | Should -Contain 'docker inspect --format={{.State.Status}} whizbang-test-postgres'
  }

  It '-Cleanup:$true warns that it no longer removes containers and removes none' {
    $repo = New-DockerFakeRepo 'Unit'
    $r = Invoke-RunTests -Repo $repo -Arguments (@('-Mode', 'Unit', '-Cleanup:$true') + $CommonArgs)
    $r.ExitCode | Should -Be 0
    $r.Output | Should -Match '-FullCleanup'
    Get-Removed $r | Should -BeNullOrEmpty
    Get-Pruned $r | Should -BeNullOrEmpty
  }

  It '-FullCleanup removes every Whizbang test container and reaper after a <Mode> run and prunes' -ForEach @(
    @{ Mode = 'Unit'; TestType = 'Unit' }
    @{ Mode = 'Integration'; TestType = 'Integration' }
  ) {
    $repo = New-DockerFakeRepo $TestType
    $r = Invoke-RunTests -Repo $repo -Arguments (@('-Mode', $Mode, '-FullCleanup') + $CommonArgs)
    $r.ExitCode | Should -Be 0
    Get-Removed $r | Should -Be ($AllIds | Sort-Object)
    Get-Pruned $r | Should -Be @('docker network prune -f', 'docker volume prune -f')
    # The removal comes after the tests, never before them.
    $lastTest = [array]::FindLastIndex([string[]]$r.Calls, [Predicate[string]] { param($c) $c -like 'dotnet test*' })
    $firstRemoval = [array]::FindIndex([string[]]$r.Calls, [Predicate[string]] { param($c) $c -match '^docker (stop|rm) ' })
    $firstRemoval | Should -BeGreaterThan $lastTest
  }

  It '-CleanupOnly removes every Whizbang test container and reaper, prunes, and runs no tests' {
    $repo = New-DockerFakeRepo 'Unit'
    $r = Invoke-RunTests -Repo $repo -Arguments @('-CleanupOnly')
    $r.ExitCode | Should -Be 0
    Get-Removed $r | Should -Be ($AllIds | Sort-Object)
    Get-Pruned $r | Should -Be @('docker network prune -f', 'docker volume prune -f')
    $r.Calls | Where-Object { $_ -like 'dotnet test*' } | Should -BeNullOrEmpty
  }
}

# -ProjectFilter and -ExcludeProjectFilter are one rule at every step (#2974): a regular expression matched against the
# project name, never its path. The script used to match the .csproj path when it built, counted or ran -Coverage, and
# the DLL file name when it discovered what to run, and it ignored an exclude given without -ProjectFilter or -Tag. A
# pattern that selects no project now fails before anything builds, naming the pattern.
Describe 'Run-Tests.ps1 selects projects by name at every step (#2974)' -Skip:$NoPosixShell {
  BeforeAll {
    $script:Passing = @'
Test run summary: Passed! - A.Tests.dll (net10.0|arm64)
  total: 3
  failed: 0
  succeeded: 3
  skipped: 0
'@

    # The fake repository with two Unit projects in the solution, A.Tests and B.Tests, both tagged Fake. Built in
    # Release unless -Unbuilt.
    function New-TwoProjectRepo([switch]$Unbuilt) {
      $repo = New-FakeRepo
      $dir = Join-Path $repo 'tests' 'B.Tests'
      New-Item -ItemType Directory -Path $dir -Force | Out-Null
      Set-Content -LiteralPath (Join-Path $dir 'B.Tests.csproj') -Value '<Project><PropertyGroup><IsTestProject>true</IsTestProject><WhizbangTestType>Unit</WhizbangTestType><WhizbangTestTags>Fake</WhizbangTestTags></PropertyGroup></Project>'
      Set-Content -LiteralPath (Join-Path $repo 'Whizbang.slnx') -Value '<Solution><Project Path="tests/A.Tests/A.Tests.csproj" /><Project Path="tests/B.Tests/B.Tests.csproj" /></Solution>'
      if (-not $Unbuilt) {
        foreach ($name in 'A.Tests', 'B.Tests') {
          $bin = Join-Path $repo 'tests' $name 'bin' 'Release' 'net10.0'
          New-Item -ItemType Directory -Path $bin -Force | Out-Null
          New-Item -ItemType File -Path (Join-Path $bin "$name.dll") -Force | Out-Null
        }
      }
      $repo
    }

    # The projects a run ran: its `dotnet test --test-modules` modules and its `dotnet run --project` projects.
    function Get-RanProject([string[]]$Calls) {
      @(foreach ($call in $Calls) {
          if ($call -match '^dotnet test .*--test-modules (\S+)') {
            $Matches[1] -split ';' | Where-Object { $_ } | ForEach-Object { [IO.Path]::GetFileNameWithoutExtension($_) }
          } elseif ($call -match '^dotnet run --project (\S+)') {
            [IO.Path]::GetFileNameWithoutExtension($Matches[1])
          }
        }) | Sort-Object -Unique
    }
  }

  It 'runs <Runs> for <Case>' -ForEach @(
    @{ Case = 'an exclude-only Unit run'; Extra = @('-Mode', 'Unit', '-ExcludeProjectFilter', '^B\.Tests$'); Runs = @('A.Tests') }
    @{ Case = 'an exclude-only AiUnit run'; Extra = @('-Mode', 'AiUnit', '-ExcludeProjectFilter', '^B\.Tests$'); Runs = @('A.Tests') }
    @{ Case = 'an anchored include'; Extra = @('-Mode', 'Unit', '-ProjectFilter', '^B\.Tests$'); Runs = @('B.Tests') }
    @{ Case = 'an include and an exclude'; Extra = @('-Mode', 'Unit', '-ProjectFilter', 'Tests$', '-ExcludeProjectFilter', '^A\.'); Runs = @('B.Tests') }
    @{ Case = 'an anchored include with a tag'; Extra = @('-Mode', 'Unit', '-Tag', 'Fake', '-ProjectFilter', '^B\.Tests$'); Runs = @('B.Tests') }
    @{ Case = 'an anchored exclude with a tag'; Extra = @('-Mode', 'Unit', '-Tag', 'Fake', '-ExcludeProjectFilter', '^B\.Tests$'); Runs = @('A.Tests') }
    @{ Case = 'an exclude-only -Coverage run'; Extra = @('-Mode', 'Unit', '-Coverage', '-ExcludeProjectFilter', '^B\.Tests$'); Runs = @('A.Tests') }
    @{ Case = 'an anchored include in a -Coverage run'; Extra = @('-Mode', 'Unit', '-Coverage', '-ProjectFilter', '^A\.Tests$'); Runs = @('A.Tests') }
  ) {
    $repo = New-TwoProjectRepo
    $r = Invoke-RunTests -Repo $repo -Arguments (@('-Configuration', 'Release', '-NoBuild') + $Extra) -TestOutput $Passing
    @(Get-RanProject $r.Calls) | Should -Be $Runs
    $r.ExitCode | Should -Be 0
  }

  It 'fails <Case> before building anything, naming the pattern' -ForEach @(
    @{ Case = 'a path-shaped include'; Extra = @('-ProjectFilter', 'B\.Tests[/\\]'); Says = "-ProjectFilter 'B\.Tests[/\\]' selects no test project" }
    @{ Case = 'a path-shaped exclude'; Extra = @('-ExcludeProjectFilter', 'B\.Tests[/\\]'); Says = "-ExcludeProjectFilter 'B\.Tests[/\\]' excludes no test project" }
    @{ Case = 'an include and exclude that leave nothing'; Extra = @('-ProjectFilter', 'B', '-ExcludeProjectFilter', 'Tests'); Says = "-ProjectFilter 'B' and -ExcludeProjectFilter 'Tests' together leave no test project" }
    @{ Case = 'a path-shaped include with -Coverage'; Extra = @('-Coverage', '-ProjectFilter', 'tests[/\\]B'); Says = "-ProjectFilter 'tests[/\\]B' selects no test project" }
    @{ Case = 'a path-shaped include with -CountTests'; Extra = @('-CountTests', '-ProjectFilter', 'tests[/\\]B'); Says = "-ProjectFilter 'tests[/\\]B' selects no test project" }
  ) {
    $repo = New-TwoProjectRepo -Unbuilt
    $r = Invoke-RunTests -Repo $repo -Arguments (@('-Mode', 'Unit', '-Configuration', 'Release') + $Extra) -TestOutput $Passing
    $r.ExitCode | Should -Be 1
    $r.Output | Should -Match ([regex]::Escape($Says))
    $r.Output | Should -Not -Match 'ScriptHalted'
    ($r.Calls -join "`n") | Should -Not -Match '(?m)^dotnet (build|test|run) '
  }

  It 'writes the refusal as a workflow error under GitHub Actions' {
    $repo = New-TwoProjectRepo -Unbuilt
    # Invoke-RunTests clears GITHUB_ACTIONS for the child, so this run sets it itself, with the fakes first on PATH.
    $script = Join-Path $repo 'scripts' 'Run-Tests.ps1'
    $bin = Join-Path $repo '.fake' 'bin'
    $command = "`$env:GITHUB_ACTIONS = 'true'; `$env:PATH = '$bin' + [IO.Path]::PathSeparator + `$env:PATH; & '$script' -Mode Unit -ProjectFilter 'Nope'; exit `$LASTEXITCODE"
    $out = & pwsh -NoProfile -Command $command 2>&1 | Out-String
    $LASTEXITCODE | Should -Be 1
    $out | Should -Match "::error::-ProjectFilter 'Nope' selects no test project"
  }
}

# -Cleanup is ignored since #2952, and a caller that passes it through a shell or a remote runner hands it over as text:
# `pwsh -File Run-Tests.ps1 -Cleanup '$false'` arrives as the string '$false', which a [bool] parameter refuses with
# "Cannot convert value System.String to type System.Boolean" before the run starts.
Describe 'Run-Tests.ps1 accepts -Cleanup as text' -Skip:$NoPosixShell {
  It 'runs with -Cleanup <Value> and <Warns>' -ForEach @(
    @{ Value = '$false'; Warns = 'no warning'; Expected = $false }
    @{ Value = 'false'; Warns = 'no warning'; Expected = $false }
    @{ Value = '0'; Warns = 'no warning'; Expected = $false }
    @{ Value = '$true'; Warns = 'the -FullCleanup warning'; Expected = $true }
    @{ Value = 'true'; Warns = 'the -FullCleanup warning'; Expected = $true }
    @{ Value = '1'; Warns = 'the -FullCleanup warning'; Expected = $true }
  ) {
    $repo = New-FakeRepo
    Set-Built $repo 'Release'
    $r = Invoke-RunTests -Repo $repo -Arguments @('-Mode', 'Unit', '-Configuration', 'Release', '-NoBuild', '-Cleanup', $Value)
    $r.Output | Should -Not -Match 'Cannot convert'
    $r.ExitCode | Should -Be 0
    ($r.Output -match '-FullCleanup') | Should -Be $Expected
  }
}

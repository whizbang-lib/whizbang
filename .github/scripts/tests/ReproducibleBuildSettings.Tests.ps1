# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Modules Pester

# The build settings that make two builds of one commit byte-identical (#2484). Each test fails if a setting the
# reproducible-build check depends on is flipped or dropped; the check itself (reusable-reproducible-build.yml)
# would then fail on the next release branch, far from the change that broke it.

BeforeAll {
  $script:RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
  $script:Generators = Join-Path $script:RepoRoot 'src/Whizbang.Generators/Whizbang.Generators.csproj'

  # Evaluates properties the way the build does (no build, no restore), so the test reads what MSBuild resolves
  # rather than what a file happens to say.
  function Get-BuildProperty([string]$Project, [string[]]$Names, [string[]]$Properties = @()) {
    $arguments = @('msbuild', $Project, '-nologo') + @($Names | ForEach-Object { "-getProperty:$_" }) + @($Properties | ForEach-Object { "-p:$_" })
    $output = & dotnet @arguments 2>$null
    if ($LASTEXITCODE -ne 0) { throw "dotnet msbuild could not evaluate $Project ($LASTEXITCODE)." }
    $text = $output -join "`n"
    # One property prints its bare value; several print JSON. Read the JSON as text so a date stays a string.
    if ($Names.Count -eq 1) { return [pscustomobject]@{ $Names[0] = $text.Trim() } }
    $values = [ordered]@{}
    foreach ($p in [System.Text.Json.JsonDocument]::Parse($text).RootElement.GetProperty('Properties').EnumerateObject()) {
      $values[$p.Name] = $p.Value.GetString()
    }
    return [pscustomobject]$values
  }
}

Describe 'a CI build' {
  BeforeAll {
    $script:Ci = Get-BuildProperty $script:Generators @('ContinuousIntegrationBuild', 'Deterministic', 'DeterministicTimestamp') @('CI=true')
  }

  It 'is a ContinuousIntegrationBuild, which maps the source root to /_/ in every path the compiler writes' {
    $script:Ci.ContinuousIntegrationBuild | Should -Be 'true'
  }

  It 'is deterministic' {
    $script:Ci.Deterministic | Should -Be 'true'
  }

  It 'stamps every package entry with one fixed time, not the time of the pack or of each file' {
    # NuGet reads "false" (its default) as "use each file's time" and "true" as "use now"; only a timestamp is fixed.
    $script:Ci.DeterministicTimestamp | Should -Not -BeNullOrEmpty
    $script:Ci.DeterministicTimestamp | Should -Not -BeIn @('true', 'false')
    $script:Ci.DeterministicTimestamp | Should -Match '^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z$'
  }
}

# The .NET 11 SDK's pack writes the checkout's branch into every nuspec. The two builds of the check come from a branch and
# from a detached worktree of the same commit, so the branch alone made every package differ. Packed for real, from a
# small project in a repository of its own: the value only exists once pack has read the checkout.
Describe 'a package packed from a branch' {
  BeforeAll {
    $script:PackRoot = Join-Path ([System.IO.Path]::GetTempPath()) "whizbang-nuspec-$([guid]::NewGuid().ToString('N'))"
    New-Item -ItemType Directory -Path $script:PackRoot | Out-Null
    Copy-Item (Join-Path $script:RepoRoot 'global.json') $script:PackRoot
    $targets = [xml](Get-Content -Raw (Join-Path $script:RepoRoot 'Directory.Build.targets'))
    $script:Target = $targets.Project.Target | Where-Object Name -EQ 'WhizbangPackagesNameNoBranch'
    Set-Content (Join-Path $script:PackRoot 'A.cs') 'public class A { }'

    function Get-PackedRepository([string]$ExtraTarget) {
      Set-Content (Join-Path $script:PackRoot 'P.csproj') @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <RepositoryUrl>https://example.com/r</RepositoryUrl>
    <RepositoryType>git</RepositoryType>
    <PublishRepositoryUrl>true</PublishRepositoryUrl>
  </PropertyGroup>
  $ExtraTarget
</Project>
"@
      $out = & dotnet pack (Join-Path $script:PackRoot 'P.csproj') -c Release -o (Join-Path $script:PackRoot 'out') -v q 2>&1
      if ($LASTEXITCODE -ne 0) { throw "pack failed: $out" }
      $zip = [System.IO.Compression.ZipFile]::OpenRead((Join-Path $script:PackRoot 'out/P.1.0.0.nupkg'))
      try {
        $reader = [System.IO.StreamReader]::new($zip.GetEntry('P.nuspec').Open())
        return ([xml]$reader.ReadToEnd()).package.metadata.repository
      } finally { $zip.Dispose() }
    }
    git -C $script:PackRoot init -q -b release/v1
    git -C $script:PackRoot remote add origin https://example.com/r.git
    git -C $script:PackRoot add A.cs
    git -C $script:PackRoot -c user.name=t -c user.email=t@example.com -c commit.gpgsign=false commit -q -m t
  }

  AfterAll { Remove-Item -Recurse -Force $script:PackRoot }

  It 'would name the branch without the target, so the target is still needed' {
    (Get-PackedRepository '').branch | Should -Be 'refs/heads/release/v1'
  }

  It 'names the commit and no branch with it' {
    $script:Target | Should -Not -BeNullOrEmpty
    $repository = Get-PackedRepository $script:Target.OuterXml
    $repository.commit | Should -Match '^[0-9a-f]{40}$'
    $repository.GetAttribute('branch') | Should -BeNullOrEmpty
  }
}

# Every generator assembly is merged once, in place, with its symbols embedded, and that one file is what the tests
# load, what coverage reads (the Whizbang.Generators.Shared code merged into it needs the symbols) and what the package
# ships. ILRepack writes the merged assembly to a per-run temp folder and records the symbol file's path from the stream
# it wrote; a separate symbol file therefore puts that temp path in the assembly, while an embedded one is written from
# memory, so the assembly records only the file name and is the same in two builds of one commit. A build of a generator
# that does not embed its symbols fails (WhizbangRequireEmbeddedSymbols, Directory.Build.targets), so a new generator
# cannot ship a temp path by leaving the setting out.
Describe 'every ILRepack merge' {
  BeforeAll {
    $script:Targets = @(Get-ChildItem -Path (Join-Path $script:RepoRoot 'src') -Filter 'ILRepack.targets' -Recurse -File)
    $script:Projects = @($script:Targets | ForEach-Object {
        # The project itself, not its baseline Roslyn build (#2989), which imports it.
        Get-ChildItem -LiteralPath $_.DirectoryName -Filter '*.csproj' -File |
          Where-Object { $_.Name -notlike '*.RoslynBaseline.csproj' } | Select-Object -First 1 })
  }

  It 'is found, so the checks below read something' {
    $script:Targets.Count | Should -BeGreaterThan 4
    $script:Projects.Count | Should -Be $script:Targets.Count
  }

  It 'merges once, in place, with symbols, so the tests, coverage and the package read one file' {
    foreach ($file in $script:Targets) {
      [xml]$xml = Get-Content -Raw -LiteralPath $file.FullName
      $tasks = @($xml.SelectNodes('//*[local-name()="ILRepack"]'))
      $tasks.Count | Should -Be 1 -Because "$($file.FullName) merges once, and that merge is the tested and the shipped one"
      $tasks[0].GetAttribute('OutputFile') | Should -Be "@(IntermediateAssembly->'%(FullPath)')" -Because "$($file.FullName) merges in place"
      $tasks[0].GetAttribute('DebugInfo') | Should -Be 'true' -Because 'coverage of the merged Shared code needs the symbols'
    }
  }

  It 'embeds the symbols, so the assembly records no temp path' {
    foreach ($project in $script:Projects) {
      $evaluated = Get-BuildProperty $project.FullName @('DebugType', 'ILRepackEnabled') @('CI=true', 'Configuration=Release')
      $evaluated.ILRepackEnabled | Should -Be 'true' -Because "$($project.Name) has an ILRepack.targets"
      $evaluated.DebugType | Should -Be 'embedded' -Because "$($project.Name) is merged by ILRepack"
    }
  }

  It 'fails the build of a generator that does not embed its symbols' {
    $output = & dotnet msbuild $script:Generators -nologo -t:WhizbangRequireEmbeddedSymbols -p:DebugType=portable 2>&1
    $LASTEXITCODE | Should -Not -Be 0
    ($output -join "`n") | Should -Match 'DebugType'
  }

  It 'passes the build of a generator that embeds them' {
    & dotnet msbuild $script:Generators -nologo -t:WhizbangRequireEmbeddedSymbols 2>&1 | Out-Null
    $LASTEXITCODE | Should -Be 0
  }

  It 'is what each generator package ships: the build output the tests load, not a copy of its own' {
    foreach ($project in $script:Projects) {
      [xml]$xml = Get-Content -Raw -LiteralPath $project.FullName
      # A generator built only for this repository's own packages (Whizbang.Generators.FrameworkPackage, #3248) ships nothing.
      if ($xml.SelectSingleNode('//*[local-name()="IsPackable"]').InnerText -eq 'false') { continue }
      $analyzers = @($xml.SelectNodes('//*[@PackagePath]') | Where-Object {
          $_.GetAttribute('PackagePath') -like 'analyzers/dotnet/cs*' -and $_.GetAttribute('Include') -notlike '*CodeFixes*' })
      $analyzers.Count | Should -Be 1 -Because "$($project.Name) packs its generator assembly once"
      $analyzers[0].GetAttribute('Include') | Should -BeIn @('$(TargetPath)', '$(OutputPath)/$(AssemblyName).dll') -Because "$($project.Name) must ship the assembly its build wrote"
    }
  }
}

# The check packs what ships the way CI does: it builds the filter, then packs with no build. A pack that builds as it
# goes packs each project after building only what that project references, so a package that bundles another
# project's bin output (Whizbang.Generators and its code fixes) depends on project order to carry it.
Describe 'the reproducible-build check' {
  BeforeAll {
    $script:Workflow = Get-Content -Raw -LiteralPath (Join-Path $script:RepoRoot '.github/workflows/reusable-reproducible-build.yml')
  }

  It 'builds the packable filter before it packs' {
    $script:Workflow | Should -Match 'dotnet build "\$RUNNER_TEMP/packable\.slnf"'
  }

  It 'packs that build without building again' {
    $pack = [regex]::Match($script:Workflow, 'dotnet pack "\$RUNNER_TEMP/packable\.slnf"(?:[^\n]*\\\n)*[^\n]*').Value
    $pack | Should -Not -BeNullOrEmpty
    $pack | Should -Match '--no-build'
  }
}

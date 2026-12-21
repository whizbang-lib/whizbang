# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Modules Pester

# The native AOT GraphQL host (#3142) is published with HotChocolate 16, which is not yet clean under native AOT, so its
# publish reports trim and AOT warnings. Each one it reports today is listed in the host's warning baseline; the check
# fails on a warning the baseline does not list (a new reflection path, in HotChocolate or in Whizbang) and on an entry
# the publish no longer reports (the list only shrinks). These test the reading of the publish log and of the baseline,
# the comparison, the script's exit code, and the committed baseline itself.

BeforeAll {
  $script:Root = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..')).Path
  $script:Script = Join-Path $Root '.github' 'scripts' 'Test-NativeAotWarningBaseline.ps1'
  . $script:Script -Log x -Baseline x
  $script:BaselinePath = Join-Path $Root 'tests' 'Whizbang.NativeAot.GraphQL.Tests' 'native-aot-warnings.txt'
}

Describe 'ConvertTo-IlWarningKey' {
  It 'reads an ILC warning with no origin, dropping the help link and the project' {
    $line = "ILC : Trim analysis warning IL2104: Assembly 'HotChocolate.Types' produced trim warnings. For more information see https://aka.ms/il2104 [/home/runner/work/w/tests/X/X.csproj::TargetFramework=net11.0]"
    ConvertTo-IlWarningKey -Line $line | Should -Be "IL2104: Assembly 'HotChocolate.Types' produced trim warnings."
  }

  It 'reads an AOT analysis warning' {
    $line = "ILC : AOT analysis warning IL3053: Assembly 'HotChocolate.Data' produced AOT analysis warnings. [/a/b.csproj]"
    ConvertTo-IlWarningKey -Line $line | Should -Be "IL3053: Assembly 'HotChocolate.Data' produced AOT analysis warnings."
  }

  It 'drops the file and line of a warning reported at a source location' {
    $line = "/home/github/builds/x/Program.cs(158): Trim analysis warning IL2026: App.Queries.GetItems(): Using member 'X' which has 'RequiresUnreferencedCodeAttribute'. [/x/app.csproj]"
    ConvertTo-IlWarningKey -Line $line | Should -Be "IL2026: App.Queries.GetItems(): Using member 'X' which has 'RequiresUnreferencedCodeAttribute'."
  }

  It 'reads a compiler analyzer warning with a line and column' {
    $line = "  /src/App/Q.cs(12,5): warning IL3050: Using member 'Y' which has 'RequiresDynamicCodeAttribute'. [/src/App/App.csproj]"
    ConvertTo-IlWarningKey -Line $line | Should -Be "IL3050: Using member 'Y' which has 'RequiresDynamicCodeAttribute'."
  }

  It 'reads an IL error the same way, so a failed publish still lists it' {
    ConvertTo-IlWarningKey -Line "ILC : Trim analysis error IL2026: Member 'Z' needs code. [/a.csproj]" | Should -Be "IL2026: Member 'Z' needs code."
  }

  It 'keeps the text of a warning that names no project' {
    ConvertTo-IlWarningKey -Line "ILC : AOT analysis warning IL3000: 'Assembly.Location' is empty." | Should -Be "IL3000: 'Assembly.Location' is empty."
  }

  It 'ignores <what>' -ForEach @(
      @{ what = 'a compiler warning'; line = '/a/B.cs(1,1): warning CS0168: The variable is declared but never used [/a.csproj]' },
      @{ what = 'a NuGet warning'; line = '/a.csproj : warning NU1603: X depends on Y [/a.csproj]' },
      @{ what = 'a line with no warning'; line = '  Restored /a.csproj (in 1.2 sec).' },
      @{ what = 'an empty line'; line = '' },
      @{ what = 'a code outside IL2xxx and IL3xxx'; line = 'ILC : warning IL1005: something [/a.csproj]' }) {
    ConvertTo-IlWarningKey -Line $line | Should -BeNullOrEmpty
  }
}

Describe 'Get-PublishIlWarning' {
  It 'returns each warning once, sorted, however often the log repeats it' {
    $log = Join-Path $TestDrive 'publish.log'
    Set-Content -LiteralPath $log -Value @(
      "ILC : Trim analysis warning IL2104: Assembly 'B' produced trim warnings. For more information see https://aka.ms/il2104 [/a.csproj]",
      'unrelated output',
      "ILC : Trim analysis warning IL2104: Assembly 'A' produced trim warnings. For more information see https://aka.ms/il2104 [/a.csproj]",
      "ILC : Trim analysis warning IL2104: Assembly 'B' produced trim warnings. For more information see https://aka.ms/il2104 [/b.csproj]")
    Get-PublishIlWarning -Path $log | Should -Be @(
      "IL2104: Assembly 'A' produced trim warnings.",
      "IL2104: Assembly 'B' produced trim warnings.")
  }

  It 'returns nothing for a log with no IL warning' {
    $log = Join-Path $TestDrive 'clean.log'
    Set-Content -LiteralPath $log -Value 'Build succeeded.'
    @(Get-PublishIlWarning -Path $log).Count | Should -Be 0
  }
}

Describe 'Read-WarningBaseline' {
  It 'skips comments and blank lines and trims each entry' {
    $file = Join-Path $TestDrive 'baseline.txt'
    Set-Content -LiteralPath $file -Value @('# a comment', '', "  IL2104: Assembly 'A' produced trim warnings.  ", '# another')
    Read-WarningBaseline -Path $file | Should -Be @("IL2104: Assembly 'A' produced trim warnings.")
  }
}

Describe 'Compare-WarningBaseline' {
  It 'reports a warning the baseline does not list as new' {
    $r = Compare-WarningBaseline -Warning @('IL2104: A', 'IL2104: B') -Baseline @('IL2104: A')
    $r.New | Should -Be @('IL2104: B')
    $r.Stale | Should -BeNullOrEmpty
  }

  It 'reports an entry the publish no longer produces as stale' {
    $r = Compare-WarningBaseline -Warning @('IL2104: A') -Baseline @('IL2104: A', 'IL3053: C')
    $r.New | Should -BeNullOrEmpty
    $r.Stale | Should -Be @('IL3053: C')
  }

  It 'reports nothing when the two lists agree' {
    $r = Compare-WarningBaseline -Warning @('IL2104: A') -Baseline @('IL2104: A')
    $r.New | Should -BeNullOrEmpty
    $r.Stale | Should -BeNullOrEmpty
  }

  It 'compares exactly, so a changed message is one new warning and one stale entry' {
    $r = Compare-WarningBaseline -Warning @("IL2104: Assembly 'a' produced trim warnings.") -Baseline @("IL2104: Assembly 'A' produced trim warnings.")
    $r.New | Should -Be @("IL2104: Assembly 'a' produced trim warnings.")
    $r.Stale | Should -Be @("IL2104: Assembly 'A' produced trim warnings.")
  }

  It 'accepts empty lists on both sides' {
    $r = Compare-WarningBaseline -Warning @() -Baseline @()
    $r.New | Should -BeNullOrEmpty
    $r.Stale | Should -BeNullOrEmpty
  }
}

# The script as ci.yml runs it: its exit code and its output are the whole interface.
Describe 'Test-NativeAotWarningBaseline.ps1 run as a script' {
  BeforeAll {
    function script:Invoke-Check([string[]]$LogLines, [string[]]$BaselineLines, [switch]$NoLog) {
      $dir = Join-Path $TestDrive ([guid]::NewGuid())
      New-Item -ItemType Directory -Path $dir | Out-Null
      $log = Join-Path $dir 'publish.log'
      $baseline = Join-Path $dir 'baseline.txt'
      if (-not $NoLog) { Set-Content -LiteralPath $log -Value $LogLines }
      Set-Content -LiteralPath $baseline -Value $BaselineLines
      $out = & pwsh -NoProfile -File $script:Script -Log $log -Baseline $baseline
      return [pscustomobject]@{ Exit = $LASTEXITCODE; Out = ($out -join "`n") }
    }
    $script:Warn = "ILC : Trim analysis warning IL2104: Assembly 'A' produced trim warnings. For more information see https://aka.ms/il2104 [/a.csproj]"
  }

  It 'exits 0 when the publish reports exactly the baselined warnings' {
    $r = Invoke-Check -LogLines @($Warn) -BaselineLines @('# c', "IL2104: Assembly 'A' produced trim warnings.")
    $r.Exit | Should -Be 0
    $r.Out | Should -Match '1 warning, all baselined'
  }

  It 'exits 1 and names every warning the baseline does not list' {
    $r = Invoke-Check -LogLines @($Warn, "ILC : AOT analysis warning IL3053: Assembly 'B' produced AOT analysis warnings. [/a.csproj]") -BaselineLines @()
    $r.Exit | Should -Be 1
    $r.Out | Should -Match ([regex]::Escape("::error::New native AOT warning: IL2104: Assembly 'A' produced trim warnings."))
    $r.Out | Should -Match ([regex]::Escape("::error::New native AOT warning: IL3053: Assembly 'B' produced AOT analysis warnings."))
  }

  It 'exits 1 and names every baseline entry the publish no longer reports' {
    $r = Invoke-Check -LogLines @('Build succeeded.') -BaselineLines @("IL2104: Assembly 'A' produced trim warnings.", 'IL3053: gone')
    $r.Exit | Should -Be 1
    $r.Out | Should -Match ([regex]::Escape("::error::Baselined warning no longer reported (delete the entry): IL2104: Assembly 'A' produced trim warnings."))
    $r.Out | Should -Match ([regex]::Escape('::error::Baselined warning no longer reported (delete the entry): IL3053: gone'))
  }

  It 'exits 1 when the publish log is missing, rather than passing on no warnings' {
    $r = Invoke-Check -NoLog -BaselineLines @()
    $r.Exit | Should -Be 1
    $r.Out | Should -Match 'no publish log'
  }
}

Describe 'The native AOT GraphQL host''s warning baseline' {
  BeforeAll {
    $script:Entries = @(Read-WarningBaseline -Path $BaselinePath)
  }

  It 'exists and lists the warnings HotChocolate is known to produce' {
    $Entries.Count | Should -BeGreaterThan 0 -Because 'HotChocolate 16 is not clean under native AOT; an empty list means the file was not read'
  }

  It 'holds only IL2xxx and IL3xxx entries in the form the check compares' {
    @($Entries | Where-Object { $_ -notmatch '^IL[23]\d{3}: \S' }) | Should -BeNullOrEmpty
  }

  It 'holds nothing that changes from one machine to another (paths, line numbers, temp names)' {
    @($Entries | Where-Object { $_ -match '[/\\]|\(\d+(,\d+)?\)|\.csproj|aka\.ms' }) | Should -BeNullOrEmpty
  }

  It 'lists each warning once, in order' {
    $Entries | Should -Be @($Entries | Sort-Object -Unique -CaseSensitive)
  }

  # Whizbang's assemblies must have no warning. The one the host's own assembly is allowed is HotChocolate's source
  # generator output: the Initialize it writes for a [QueryType] method with [UseFiltering] or [UseSorting] calls
  # Type.GetMethod on a Type it holds without annotations (IL2080), which every consumer that writes such a query gets.
  It 'lists no warning from Whizbang, and from the host only what HotChocolate''s source generator writes into it' {
    @($Entries | Where-Object {
        $_ -match 'Whizbang' -and $_ -notmatch '^IL2080: Whizbang\.NativeAot\.GraphQL\.Tests\.\w+\.<>c\.<Initialize>b__\d+_\d+\(IDescriptorExtension`1<ObjectFieldConfiguration>'
      }) | Should -BeNullOrEmpty
  }
}

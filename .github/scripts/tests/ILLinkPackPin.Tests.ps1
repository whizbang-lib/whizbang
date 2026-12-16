# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Modules Pester

# The trimming/AOT analyzers add an implicit Microsoft.NET.ILLink.Tasks reference, which Directory.Build.targets pins
# (KnownILLinkPack) so the committed lock files do not follow the installed SDK patch. The pin also chooses the ILLink
# targets a publish imports, and those come with the SDK major: the .NET 11 SDK's publish targets call
# _PrepareTrimConfiguration, which only the 11.x package defines. The ECommerce sample, whose Directory.Build.targets
# does not import the root one, kept the 10.0.12 pin when the root moved to 11.0.0 (#2135), so every native AOT
# publish of its services failed with MSB4057 (#3117). One pin everywhere, recorded in every lock file.

BeforeAll {
  $script:Root = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..')).Path

  # Every KnownILLinkPack pin in a tracked Directory.Build.targets, as file and version.
  $script:Pins = @(& git -C $Root ls-files -- '*Directory.Build.targets' | ForEach-Object {
      $file = $_
      [xml]$xml = Get-Content -Raw (Join-Path $Root $file)
      foreach ($node in $xml.SelectNodes('//*[local-name()="KnownILLinkPack"][@Update="Microsoft.NET.ILLink.Tasks"]')) {
        [pscustomobject]@{ File = $file; Version = $node.GetAttribute('ILLinkPackVersion') }
      }
    })
  $script:RootPin = @($Pins | Where-Object File -EQ 'Directory.Build.targets')
}

Describe 'The Microsoft.NET.ILLink.Tasks pin (#3117)' {
  It 'is set once in the root Directory.Build.targets' {
    $RootPin.Count | Should -Be 1
    $RootPin[0].Version | Should -Match '^\d+\.\d+\.\d+$'
  }

  It 'finds the ECommerce sample pin too, so the check below compares more than the root with itself' {
    @($Pins | Where-Object File -EQ 'samples/ECommerce/Directory.Build.targets').Count | Should -Be 1
  }

  It 'pins the same version in every Directory.Build.targets that pins it' {
    $other = @($Pins | Where-Object Version -NE $RootPin[0].Version | ForEach-Object { "$($_.File) pins $($_.Version)" })
    $other | Should -BeNullOrEmpty -Because "the root pins $($RootPin[0].Version); a different pin breaks native AOT publish of the projects under it"
  }

  It 'is the version every committed lock file records' {
    $locks = @(& git -C $Root ls-files -- '*packages.lock.json')
    $recorded = @($locks | ForEach-Object {
        $lock = $_
        $json = Get-Content -Raw (Join-Path $Root $lock) | ConvertFrom-Json -AsHashtable
        foreach ($framework in $json.dependencies.Values) {
          if ($framework.ContainsKey('Microsoft.NET.ILLink.Tasks')) {
            [pscustomobject]@{ Lock = $lock; Version = $framework['Microsoft.NET.ILLink.Tasks'].resolved }
          }
        }
      })
    $recorded.Count | Should -BeGreaterThan 20 -Because 'with no lock file read the check below would pass on nothing'
    $stale = @($recorded | Where-Object Version -NE $RootPin[0].Version | ForEach-Object { "$($_.Lock) records $($_.Version)" })
    $stale | Should -BeNullOrEmpty
  }
}

#!/usr/bin/env pwsh
# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Version 7.0

<#
.SYNOPSIS
    Step output reads (steps.<id>.outputs.<name>) that nothing in the job writes.

.DESCRIPTION
    GitHub Actions evaluates a read of an output no step wrote as an empty string, with no error and
    no warning, so a misspelled, renamed or never-written output passes review and runs: the release
    dry run built its version from four GitVersion outputs its step never wrote (#2648).

    For each job of every workflow, and for each composite action, this finds every
    steps.<id>.outputs.<name> read and checks that the step <id> exists in that job and writes <name>.
    A step writes a name when:
      - its run block writes it to $GITHUB_OUTPUT: an echo/printf line, a { ...; } >> group, a
        heredoc, a one-line shell helper (out() { echo "$1=$2" >> "$GITHUB_OUTPUT"; }) called with the
        name, a PowerShell string piped to Out-File or Add-Content, or core.setOutput in a script;
      - a repository script it runs (.github/scripts/<name>.ps1), or the run block itself when it
        builds names at run time, declares it on a '# Step outputs: a, b' line. Every script that
        writes GITHUB_OUTPUT carries one, and each declared name must appear in its writer's text
        (Find-UnwrittenStepOutputs.Tests.ps1);
      - it uses a local action (./.github/actions/<name>) whose action.yml declares it under outputs:;
      - it uses a third-party action and the name is in that action's entry in $ActionOutputs.
    GitHub matches output names without regard to case, and so does this.

    Dot-source it for the functions; run it to print the findings (exit 1 when there are any).

.EXAMPLE
    pwsh .github/scripts/Find-UnwrittenStepOutputs.ps1
#>
[CmdletBinding()]
param(
  # The repository root. Default: two levels above this script.
  [string]$Root = (Join-Path $PSScriptRoot '..' '..')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# The outputs each third-party action documents, for the ones whose outputs a workflow reads. An action
# not listed here has no known outputs, so reading one from it is a finding until it is added.
# Each list is the action's outputs: block at the commit the workflows pin.
$script:ActionOutputs = @{
  'actions/attest-build-provenance' = @('bundle-path', 'attestation-id', 'attestation-url', 'storage-record-ids')
  'actions/create-github-app-token' = @('token', 'installation-id', 'app-slug')
  'nuget/login'                     = @('NUGET_API_KEY')
}

function Get-WorkflowJob {
  <#
  .SYNOPSIS The jobs of a workflow file, or the one job a composite action's runs: block is.
  .OUTPUTS [pscustomobject] File, Name, Lines.
  #>
  param([Parameter(Mandatory)][string]$Path, [string]$DisplayName = (Split-Path $Path -Leaf))
  $lines = @(Get-Content -LiteralPath $Path)
  if ((Split-Path $Path -Leaf) -match '^action\.ya?ml$') {
    $start = [array]::FindIndex($lines, [Predicate[string]] { param($l) $l -match '^runs:\s*$' })
    if ($start -lt 0) { return }
    $body = [System.Collections.Generic.List[string]]::new()
    for ($i = $start + 1; $i -lt $lines.Count -and $lines[$i] -notmatch '^\S'; $i++) { $body.Add($lines[$i]) }
    return [pscustomobject]@{ File = $DisplayName; Name = 'runs'; Lines = $body.ToArray() }
  }
  $inJobs = $false; $name = $null; $body = $null
  foreach ($line in $lines) {
    if ($line -match '^jobs:\s*$') { $inJobs = $true; continue }
    if (-not $inJobs) { continue }
    if ($line -match '^\S') { break }
    if ($line -match '^  ([A-Za-z0-9_-]+):\s*$') {
      if ($name) { [pscustomobject]@{ File = $DisplayName; Name = $name; Lines = $body.ToArray() } }
      $name = $Matches[1]; $body = [System.Collections.Generic.List[string]]::new()
      continue
    }
    if ($name) { $body.Add($line) }
  }
  if ($name) { [pscustomobject]@{ File = $DisplayName; Name = $name; Lines = $body.ToArray() } }
}

function Get-JobStep {
  <#
  .SYNOPSIS The steps of a job: each one's id (or $null), uses (or $null) and lines.
  #>
  param([Parameter(Mandatory)][AllowEmptyCollection()][AllowEmptyString()][string[]]$Lines)
  $stepsAt = -1; $dash = -1; $current = $null
  for ($i = 0; $i -lt $Lines.Count; $i++) {
    $line = $Lines[$i]
    if ($stepsAt -lt 0) {
      if ($line -match '^(\s*)steps:\s*$') { $stepsAt = $Matches[1].Length }
      continue
    }
    if ($line -match '^\s*$') { if ($current) { $current.Lines.Add($line) }; continue }
    $indent = $line.Length - $line.TrimStart().Length
    if ($indent -le $stepsAt -and $line.TrimStart() -notmatch '^- ') { break }
    if ($dash -lt 0 -and $line.TrimStart().StartsWith('- ')) { $dash = $indent }
    if ($indent -eq $dash -and $line.TrimStart().StartsWith('- ')) {
      if ($current) { $current }
      $current = [pscustomobject]@{ Id = $null; Uses = $null; Lines = [System.Collections.Generic.List[string]]::new() }
    }
    if (-not $current) { continue }
    $current.Lines.Add($line)
    # A step's own keys sit on its dash line or two columns in; anything deeper is a value.
    if ($indent -ne $dash -and $indent -ne $dash + 2) { continue }
    $field = $line.TrimStart() -replace '^- ', ''
    if ($field -match '^id:\s*([A-Za-z0-9_-]+)\s*(#.*)?$') { $current.Id = $Matches[1] }
    if ($field -match '^uses:\s*(\S+)') { $current.Uses = $Matches[1] }
  }
  if ($current) { $current }
}

function Get-RunOutputName {
  <#
  .SYNOPSIS The output names a block of shell, PowerShell or github-script text writes to GITHUB_OUTPUT.
  #>
  param([Parameter(Mandatory)][AllowEmptyCollection()][AllowEmptyString()][string[]]$Lines)
  $names = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
  $token = '(?<![\w$.{-])([A-Za-z_][A-Za-z0-9_-]*)(?:=|<<)'
  $helpers = [System.Collections.Generic.List[string]]::new()
  for ($i = 0; $i -lt $Lines.Count; $i++) {
    $line = $Lines[$i]
    if ($line -match "core\.setOutput\(\s*['""]([A-Za-z0-9_-]+)['""]") { [void]$names.Add($Matches[1]) }
    if ($line -notmatch 'GITHUB_OUTPUT') { continue }
    if ($line -match '(\w[\w-]*)\(\)\s*\{[^}]*\$1=') { $helpers.Add($Matches[1]) }
    # A heredoc into GITHUB_OUTPUT: each name=value line until the delimiter.
    if ($line -match '^\s*cat\b' -and $line -match "<<-?\s*['""]?([A-Za-z_]\w*)['""]?") {
      $delimiter = $Matches[1]
      for ($j = $i + 1; $j -lt $Lines.Count -and $Lines[$j].Trim() -ne $delimiter; $j++) {
        if ($Lines[$j] -match '^\s*([A-Za-z_][A-Za-z0-9_-]*)=') { [void]$names.Add($Matches[1]) }
      }
      continue
    }
    # A { ...; } >> "$GITHUB_OUTPUT" group that spans lines: every echo since the opening brace.
    if ($line -match '^\s*\}\s*>>') {
      for ($j = $i - 1; $j -ge 0; $j--) {
        foreach ($m in [regex]::Matches($Lines[$j], "(?:echo|printf)\s+(?:-[a-z]+\s+)?['""]?([A-Za-z_][A-Za-z0-9_-]*)(?:=|<<)")) { [void]$names.Add($m.Groups[1].Value) }
        if ($Lines[$j] -match '(^\s*\{\s*$)|(\s\{\s*$)') { break }
      }
    }
    foreach ($m in [regex]::Matches($line, $token)) {
      if ($m.Groups[1].Value -ne 'GITHUB_OUTPUT') { [void]$names.Add($m.Groups[1].Value) }
    }
  }
  foreach ($helper in $helpers) {
    foreach ($line in $Lines) {
      if ($line -match "(?:^|[;&|]\s*|\bthen\s+|\belse\s+)$([regex]::Escape($helper))\s+['""]?([A-Za-z_][A-Za-z0-9_-]*)") { [void]$names.Add($Matches[1]) }
    }
  }
  $names
}

function Get-ScriptDeclaredOutput {
  <#
  .SYNOPSIS The names a repository script declares on its '# Step outputs: a, b' line.
  #>
  param([Parameter(Mandatory)][string]$Path)
  foreach ($line in Get-Content -LiteralPath $Path) {
    if ($line -match '^\s*#\s*Step outputs:\s*(.+)$') {
      $Matches[1] -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ }
    }
  }
}

function Get-ActionDeclaredOutput {
  <#
  .SYNOPSIS The keys under a local action's top-level outputs: block.
  #>
  param([Parameter(Mandatory)][string]$Path)
  $in = $false
  foreach ($line in Get-Content -LiteralPath $Path) {
    if ($line -match '^outputs:\s*$') { $in = $true; continue }
    if ($in -and $line -match '^\S') { break }
    if ($in -and $line -match '^  ([A-Za-z0-9_-]+):') { $Matches[1] }
  }
}

function Get-StepWrittenOutput {
  <#
  .SYNOPSIS Every output name a step writes, by the rules in the script's description.
  #>
  param([Parameter(Mandatory)]$Step, [Parameter(Mandatory)][string]$Root, [hashtable]$ActionOutputs = $script:ActionOutputs)
  $names = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
  if ($Step.Uses) {
    $uses = $Step.Uses
    if ($uses.StartsWith('./')) {
      foreach ($file in 'action.yml', 'action.yaml') {
        $path = Join-Path $Root $uses.Substring(2) $file
        if (Test-Path -LiteralPath $path) { Get-ActionDeclaredOutput -Path $path | ForEach-Object { [void]$names.Add($_) } }
      }
    }
    else {
      $action = ($uses -split '@')[0].ToLowerInvariant()
      if ($ActionOutputs.ContainsKey($action)) { $ActionOutputs[$action] | ForEach-Object { [void]$names.Add($_) } }
    }
  }
  Get-RunOutputName -Lines @($Step.Lines) | ForEach-Object { [void]$names.Add($_) }
  # A step that builds its names at run time declares them, as a script does.
  foreach ($line in $Step.Lines) {
    if ($line -match '^\s*#\s*Step outputs:\s*(.+)$') { $Matches[1] -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ } | ForEach-Object { [void]$names.Add($_) } }
  }
  foreach ($m in [regex]::Matches(($Step.Lines -join "`n"), '\.github/scripts/([A-Za-z0-9_.-]+\.ps1)')) {
    $path = Join-Path $Root '.github' 'scripts' $m.Groups[1].Value
    if (Test-Path -LiteralPath $path) { Get-ScriptDeclaredOutput -Path $path | ForEach-Object { [void]$names.Add($_) } }
  }
  $names
}

function Find-UnwrittenStepOutput {
  <#
  .SYNOPSIS Each steps.<id>.outputs.<name> read in a job that no step <id> of the job writes.
  .OUTPUTS [pscustomobject] File, Job, Step, Output, Reason.
  #>
  param([Parameter(Mandatory)]$Job, [Parameter(Mandatory)][string]$Root, [hashtable]$ActionOutputs = $script:ActionOutputs)
  $steps = @(Get-JobStep -Lines @($Job.Lines))
  $reads = [regex]::Matches(($Job.Lines -join "`n"), 'steps\.([A-Za-z0-9_-]+)\.outputs\.([A-Za-z0-9_-]+)')
  $seen = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
  foreach ($read in $reads) {
    $id = $read.Groups[1].Value; $name = $read.Groups[2].Value
    if (-not $seen.Add("$id.$name")) { continue }
    $step = $steps | Where-Object { $_.Id -eq $id } | Select-Object -First 1
    if (-not $step) {
      [pscustomobject]@{ File = $Job.File; Job = $Job.Name; Step = $id; Output = $name; Reason = 'no step has this id' }
      continue
    }
    $written = @(Get-StepWrittenOutput -Step $step -Root $Root -ActionOutputs $ActionOutputs)
    if ($written -notcontains $name) {
      [pscustomobject]@{ File = $Job.File; Job = $Job.Name; Step = $id; Output = $name; Reason = "the step writes: $((@($written) | Sort-Object) -join ', ')" }
    }
  }
}

function Find-RepositoryUnwrittenStepOutput {
  <#
  .SYNOPSIS The findings for every workflow and composite action of a repository.
  #>
  param([Parameter(Mandatory)][string]$Root, [hashtable]$ActionOutputs = $script:ActionOutputs)
  $files = @(Get-ChildItem (Join-Path $Root '.github' 'workflows') -Filter '*.yml' | ForEach-Object { [pscustomobject]@{ Path = $_.FullName; Name = "workflows/$($_.Name)" } })
  $actions = Join-Path $Root '.github' 'actions'
  if (Test-Path -LiteralPath $actions) {
    $files += @(Get-ChildItem $actions -Recurse -Include 'action.yml', 'action.yaml' | ForEach-Object { [pscustomobject]@{ Path = $_.FullName; Name = "actions/$(Split-Path (Split-Path $_.FullName) -Leaf)" } })
  }
  foreach ($file in $files) {
    foreach ($job in @(Get-WorkflowJob -Path $file.Path -DisplayName $file.Name)) {
      Find-UnwrittenStepOutput -Job $job -Root $Root -ActionOutputs $ActionOutputs
    }
  }
}

if ($MyInvocation.InvocationName -ne '.') {
  $findings = @(Find-RepositoryUnwrittenStepOutput -Root (Resolve-Path $Root).Path)
  $findings | Format-Table -AutoSize | Out-String -Width 250 | Write-Output
  exit ([int]($findings.Count -gt 0))
}

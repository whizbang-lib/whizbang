#!/usr/bin/env pwsh
#Requires -Version 7.0
# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

<#
.SYNOPSIS
  Exports one service database's integrity state as a convergence snapshot (#3010): anonymized by default, raw on request.

.DESCRIPTION
  Runs convergence-snapshot-export.sql through psql in a read-only session and writes one JSON line per row of every
  table convergence-snapshot-tables.json names: event stores, archives and their position indexes, purge records,
  digests and epochs, integrity tables, deduplication rows and inbox rows. Payload bodies are never exported; type
  names, tenants, service names, business keys and free text are replaced by aliases derived from -Salt, so the same
  name aliases the same way on every database exported with the same salt, and cannot be read back without it. A text
  column the specification does not classify stops the export with an error naming it.

  Export every service of the pairs you want to replay (each origin and each consumer) with the SAME salt, then load the
  files into the convergence harness.

  Anonymized (the default): every id, name and time is remapped through the salt and every stream digest recomputed over
  the remapped ids, so the file does not resemble its source and replays to the same verdict; it may be committed. When
  the database holds values no remap can recompute (carried folds of cut, purged or archived history, sealed epochs,
  derived composite-child ids, other folds), the export REFUSES and names them; those shapes belong in synthetic
  scenarios.

  Raw (-Raw): the source's ids and times, names still aliased and payloads still dropped, for local diagnosis. The file
  says it must never be committed, the script refuses to write it inside a git repository, and a guard test fails if one
  is ever added to this repository.

  Docs: resilience/integrity-convergence-harness#exporting-a-snapshot

.PARAMETER ConnectionString
  A libpq connection string or URI for the service's database (a read-only role is enough). PG* environment variables
  apply as usual, so a password need not appear on the command line.

.PARAMETER Salt
  The secret the aliases are derived from. Use one salt for every database of one snapshot, and a new one per snapshot.

.PARAMETER OutputPath
  The file to write (one JSON object per line). Its directory is created if missing.

.PARAMETER Schema
  The schema the service's tables live in. Defaults to the connection's search path.

.PARAMETER Raw
  Export the source's ids and times for local diagnosis instead of an anonymized file. Never commit the result.

.EXAMPLE
  $env:PGPASSWORD = '...'
  pwsh scripts/integrity/Export-ConvergenceSnapshot.ps1 -ConnectionString 'host=db user=reader dbname=orders' `
    -Salt $salt -OutputPath ./snapshot/orders.ndjson
#>
[CmdletBinding()]
param(
  [Parameter(Mandatory)] [string] $ConnectionString,
  [Parameter(Mandatory)] [string] $Salt,
  [Parameter(Mandatory)] [string] $OutputPath,
  [string] $Schema,
  [switch] $Raw
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$here = $PSScriptRoot
$spec = Join-Path $here 'convergence-snapshot-tables.json'
$generator = Join-Path $here 'convergence-snapshot-export.sql'
foreach ($file in @($spec, $generator)) {
  if (-not (Test-Path $file)) { throw "missing $file" }
}
if (-not (Get-Command psql -ErrorAction SilentlyContinue)) {
  throw 'psql is required on the PATH (the PostgreSQL client).'
}
if ($Salt.Length -lt 12) {
  throw 'use a salt of at least 12 characters: a short salt makes the aliases guessable.'
}

$directory = Split-Path -Parent ([IO.Path]::GetFullPath($OutputPath))
if (-not (Test-Path $directory)) { New-Item -ItemType Directory -Path $directory | Out-Null }
if ($Raw) {
  # A raw export holds a source database's ids: never inside a repository, where it could be committed.
  $inside = & git -C $directory rev-parse --show-toplevel 2>$null
  if ($LASTEXITCODE -eq 0 -and $inside) {
    throw "a raw export holds the source's ids and must be written outside any git repository; $directory is inside $inside"
  }
}

$arguments = @(
  $ConnectionString, '-X', '-q', '-v', 'ON_ERROR_STOP=1',
  '-v', "spec=$(Get-Content -Raw $spec)",
  '-v', "salt=$Salt",
  '-v', "mode=$(if ($Raw) { 'raw' } else { 'anonymized' })",
  # Read-only before anything else runs: the export can read, never write.
  '-c', 'SET SESSION CHARACTERISTICS AS TRANSACTION READ ONLY'
)
if ($Schema) {
  $arguments += @('-c', "SET search_path TO `"$($Schema.Replace('"', '""'))`"")
}
$arguments += @('-f', $generator, '-o', $OutputPath)

& psql @arguments
if ($LASTEXITCODE -ne 0) {
  throw "the export failed (psql exit $LASTEXITCODE); $OutputPath is incomplete"
}

$lines = (Get-Content $OutputPath | Measure-Object -Line).Lines
Write-Host "exported $($lines - 1) row(s) to $OutputPath"

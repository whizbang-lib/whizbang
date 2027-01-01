#!/usr/bin/env pwsh
# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Version 7.0

<#
.SYNOPSIS
    Prints the images the Azure Service Bus emulator fixtures start, one per line.

.DESCRIPTION
    Reads them from ServiceBusEmulatorImages.cs (src/Whizbang.Testing/Containers), the constants the fixtures
    name their images by, so the CI step that pulls them ahead of the suite cannot drift from what the fixtures
    start. The images come from mcr.microsoft.com, which the CI image mirror does not cover; pulled before the
    suite, a slow registry no longer spends the fixture's startup budget (#3127).

    Fails when the file names no image, or declares a string constant this script cannot read, so a new image
    written another way fails here rather than going unpulled.

.PARAMETER SourcePath
    The C# file holding the constants. Default: src/Whizbang.Testing/Containers/ServiceBusEmulatorImages.cs
    under the repository root.

.EXAMPLE
    pwsh .github/scripts/Get-ServiceBusEmulatorImages.ps1 | ForEach-Object { docker pull $_ }
#>

[CmdletBinding()]
param(
    [string]$SourcePath = (Join-Path $PSScriptRoot '..' '..' 'src' 'Whizbang.Testing' 'Containers' 'ServiceBusEmulatorImages.cs')
)

$ErrorActionPreference = 'Stop'

$source = Get-Content -Raw -LiteralPath $SourcePath
$declared = [regex]::Matches($source, '\bconst\s+string\s+\w+').Count
$images = @([regex]::Matches($source, '\bconst\s+string\s+\w+\s*=\s*"([^"]+)"\s*;') | ForEach-Object { $_.Groups[1].Value })

if ($images.Count -eq 0) {
    throw "No image constant found in $SourcePath."
}
if ($images.Count -ne $declared) {
    throw "$SourcePath declares $declared string constants but only $($images.Count) are plain string literals this script can read. Write each image as `public const string NAME = `"<image>`";`."
}

$images

// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Testing.Containers;

/// <summary>The image the Azure Blob Storage fixture starts.</summary>
/// <remarks>
/// It comes from mcr.microsoft.com, which the CI image mirror does not cover (<see cref="CiImages"/> covers Docker Hub
/// images only). A constant here, as every fixture's image is, so <c>scripts/Run-Tests.ps1</c> can pull it before the
/// tests start (<c>scripts/lib/TestFixtureImages.psm1</c>, #3309).
/// </remarks>
public static class AzuriteImages {
#pragma warning disable CA1707 // project convention: public const strings use UPPER_CASE with underscores
  /// <summary>Azurite, the Azure Storage emulator.</summary>
  public const string EMULATOR = "mcr.microsoft.com/azure-storage/azurite:latest";
#pragma warning restore CA1707
}

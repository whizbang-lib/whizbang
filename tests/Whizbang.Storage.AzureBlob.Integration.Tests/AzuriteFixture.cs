// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Azure.Storage.Blobs;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.Azurite;
using Whizbang.Testing.Containers;

namespace Whizbang.Storage.AzureBlob.Integration.Tests;

/// <summary>
/// One Azurite container for the test run, started on first use. Each test writes to a container of its own, so tests
/// never see each other's objects.
/// </summary>
/// <remarks>
/// Started through <see cref="ReaperFreeContainers"/> (#3275): no resource reaper, ready only once the blob service has
/// answered a request, and removed when the process exits. A start that failed is not retried by every later test:
/// the first test fails with its cause, and every later one fails at once naming it, where 23 tests of one run failed
/// on "Could not find resource 'AzuriteContainer'", the container whose start had failed and was kept.
/// </remarks>
public static class AzuriteFixture {
  private static readonly SharedTestResource<AzuriteContainer> _azurite = new("Azurite", cancellationToken =>
    ReaperFreeContainers.StartAsync(
      // The Azure SDK sends service API versions ahead of the emulator; the tests exercise the store, not the version.
      new AzuriteBuilder("mcr.microsoft.com/azure-storage/azurite:latest").WithCommand("--skipApiVersionCheck"),
      "Azurite",
      static (azurite, ready) => new BlobServiceClient(azurite.GetConnectionString()).GetPropertiesAsync(ready),
      cancellationToken));

  /// <summary>Starts Azurite once and returns its connection string.</summary>
  public static async Task<string> EnsureStartedAsync(CancellationToken cancellationToken = default) =>
    (await _azurite.GetAsync(cancellationToken)).GetConnectionString();
}

/// <summary>Registers a body store the way a host configures one (#2502): through the package's own registration.</summary>
internal static class AzuriteOffloadRegistration {
  /// <summary>The body store <paramref name="providerName"/>, configured by <paramref name="configure"/>.</summary>
  public static IServiceCollection AddAzuriteOffload(this IServiceCollection services, string providerName, Action<AzureBlobOffloadOptions> configure) =>
    services.AddWhizbangAzureBlobStorage(storage => {
      storage.Offloads = new AzureBlobOffloadOptions { ProviderName = providerName };
      configure(storage.Offloads);
    });
}

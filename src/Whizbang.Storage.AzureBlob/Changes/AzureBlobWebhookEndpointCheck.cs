// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Whizbang.Core.StorageChanges;

namespace Whizbang.Storage.AzureBlob;

/// <summary>
/// Refuses to start a service whose webhook source (#3241) has no endpoint: Event Grid would post to nothing, and what it
/// cannot deliver for a day is gone. Checked once every hosted service has started, since a host may map its endpoints as
/// late as when its web server starts.
/// </summary>
/// <param name="options">The package's options.</param>
/// <param name="webhooks">Knows whether an endpoint is mapped.</param>
/// <docs>fundamentals/storage/azure-blob-change-events#the-webhook-source</docs>
/// <tests>tests/Whizbang.Storage.AzureBlob.Component.Tests/AzureBlobWebhookConfigurationTests.cs</tests>
internal sealed class AzureBlobWebhookEndpointCheck(IOptions<AzureBlobStorageOptions> options, StorageChangeWebhooks webhooks) : IHostedLifecycleService {
  /// <inheritdoc />
  public Task StartedAsync(CancellationToken cancellationToken) =>
    options.Value.Changes?.Source == AzureBlobChangeSource.EventGridWebhook && !webhooks.IsMapped
      ? throw new InvalidOperationException(
        $"{AzureBlobStorageOptions.CHANGES_SECTION}:{nameof(AzureBlobChangeOptions.Source)} is {nameof(AzureBlobChangeSource.EventGridWebhook)}, "
        + "and no endpoint is mapped for Event Grid to post to. Call app.MapWhizbangStorageChanges() (Whizbang.Hosting.AspNet).")
      : Task.CompletedTask;

  /// <inheritdoc />
  public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

  /// <inheritdoc />
  public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

  /// <inheritdoc />
  public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

  /// <inheritdoc />
  public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

  /// <inheritdoc />
  public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

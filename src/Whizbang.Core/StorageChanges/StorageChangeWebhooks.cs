// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Whizbang.Core.StorageChanges;

/// <summary>
/// One web request a storage provider made to the service (#3241), as the web host received it: nothing of it has been read
/// or checked yet.
/// </summary>
/// <param name="Method">The HTTP method.</param>
/// <param name="Header">A header's value by name, in any case; <see langword="null"/> when the request has none.</param>
/// <param name="Body">The body, not yet read.</param>
/// <docs>fundamentals/storage/storage-change-events#a-source-the-provider-calls</docs>
/// <tests>tests/Whizbang.Hosting.AspNet.Component.Tests/StorageChangeEndpointsTests.cs</tests>
public sealed record StorageChangeWebhookRequest(string Method, Func<string, string?> Header, Stream Body);

/// <summary>What to answer the provider (#3241).</summary>
/// <param name="StatusCode">The status. It decides whether the provider delivers again, so only its source knows the right one.</param>
/// <docs>fundamentals/storage/storage-change-events#a-source-the-provider-calls</docs>
/// <tests>tests/Whizbang.Hosting.AspNet.Component.Tests/StorageChangeEndpointsTests.cs</tests>
public sealed record StorageChangeWebhookResponse(int StatusCode) {
  /// <summary>The headers to answer with; none by default.</summary>
  public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();

  /// <summary>The body, as JSON; none by default.</summary>
  public string? Json { get; init; }
}

/// <summary>
/// A source nobody reads, because its provider calls the service with each change (#3241). Any instance answers a call, so
/// it needs no reader and no lock: <see cref="StorageChangeWorker"/> leaves it alone, and the web host's endpoint gives each
/// request to <see cref="HandleAsync"/> through <see cref="StorageChangeWebhooks"/>.
/// </summary>
/// <remarks>
/// The source owns its provider's protocol: who may call, what a handshake is answered, and which status makes the provider
/// deliver again. It checks who calls before it reads the body, and answers that a delivery was taken only after
/// the save returned. It has no position, and what it delivers is a <see cref="StorageChangeCapabilities.Push"/>.
/// </remarks>
/// <docs>fundamentals/storage/storage-change-events#a-source-the-provider-calls</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeWebhooksTests.cs</tests>
public interface IStorageChangeWebhookSource : IStorageChangeSource {
  /// <summary>Answers one request.</summary>
  /// <param name="request">The request.</param>
  /// <param name="save">Saves a batch, as <see cref="StorageChangeSaveStep.SaveAsync"/> does, with no position.</param>
  /// <param name="cancellationToken">Canceled when the caller is gone.</param>
  /// <returns>The answer.</returns>
  Task<StorageChangeWebhookResponse> HandleAsync(
    StorageChangeWebhookRequest request, Func<StorageChangeBatch, CancellationToken, Task<StorageChangePass>> save, CancellationToken cancellationToken);
}

/// <summary>
/// Gives each web request of a storage provider to the source it is for (#3241), with the
/// <see cref="StorageChangeSaveStep"/> every trigger saves through. One per service: a web host's endpoint hands it the
/// requests, and says it is mapped so that a source nobody can reach is refused at start.
/// </summary>
/// <param name="services">The service provider the source is resolved from, on the first request.</param>
/// <docs>fundamentals/storage/storage-change-events#a-source-the-provider-calls</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeWebhooksTests.cs</tests>
public sealed class StorageChangeWebhooks(IServiceProvider services) {
  private const int NOT_FOUND = 404;

  private readonly Lazy<StorageChangeSaveStep?> _step = new(() => _stepOf(services));
  private volatile bool _mapped;

  /// <summary>Whether an endpoint gives this service its requests.</summary>
  public bool IsMapped => _mapped;

  /// <summary>Says an endpoint is mapped; the web host's mapping calls it.</summary>
  public void MarkMapped() => _mapped = true;

  /// <summary>Answers one request; 404 when this service's source is not one its provider calls.</summary>
  /// <param name="request">The request.</param>
  /// <param name="cancellationToken">Canceled when the caller is gone.</param>
  /// <returns>The answer.</returns>
  public Task<StorageChangeWebhookResponse> HandleAsync(StorageChangeWebhookRequest request, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(request);
    return _step.Value is { Source: IStorageChangeWebhookSource source } step
      ? source.HandleAsync(request, (batch, ct) => step.SaveAsync(batch, readPosition: null, ct), cancellationToken)
      : Task.FromResult(new StorageChangeWebhookResponse(NOT_FOUND));
  }

  private static StorageChangeSaveStep? _stepOf(IServiceProvider services) {
    var sources = StorageChangeSourceSelection.Resolve(services);
    var called = sources.OfType<IStorageChangeWebhookSource>().ToList();
    if (called.Count > 1) {
      throw new InvalidOperationException(
        $"Several storage change sources are called by their provider ({string.Join(", ", called.Select(static s => s.Name))}), and the "
        + "service has one endpoint for them. Keep one of them.");
    }
    return called.Count == 0
      ? null
      : new StorageChangeSaveStep(called[0], services.GetRequiredService<IOptions<StorageChangeOptions>>().Value,
        services.GetRequiredService<StorageChangeSaveServices>(), services.GetService<TimeProvider>(), sources);
  }
}

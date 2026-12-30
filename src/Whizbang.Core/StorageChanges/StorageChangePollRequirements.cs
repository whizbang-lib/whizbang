// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Temporal;
using Whizbang.Core.Transports;

namespace Whizbang.Core.StorageChanges;

/// <summary>
/// What a service must have to read a polled storage change source (#3241). A schedule reads it, so the start is refused
/// without a Postgres driver, which has the temporal engine, and without a transport, since the ticks are delivered through
/// the outbox. Asked of the registrations, so nothing is built to answer.
/// </summary>
/// <docs>fundamentals/storage/storage-change-events#how-a-polled-source-is-read</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeRegistrationTests.cs</tests>
internal static class StorageChangePollRequirements {
  /// <summary>Why a watch cannot be read, or <see langword="null"/>. Every watch has its source by now.</summary>
  /// <param name="options">The watches.</param>
  /// <param name="sources">The registered sources.</param>
  /// <param name="services">The service provider.</param>
  /// <returns>The refusal, or <see langword="null"/>.</returns>
  internal static string? Refusal(StorageChangeOptions options, IReadOnlyCollection<IStorageChangeSource> sources, IServiceProvider services) {
    foreach (var (name, watch) in options.Watches) {
      var source = StorageChangeOptions.SourceFor(watch, sources)!;
      if (StorageChangePoller.IsPolled(source) && (_withoutTheTemporalEngine(services) ?? _withoutATransport(services)) is { } missing) {
        return $"{StorageChangeOptions.SECTION}:{nameof(StorageChangeOptions.Watches)}:{name} watches the storage change source '{source.Name}', "
          + $"which a schedule reads, {missing}";
      }
    }
    return null;
  }

  private static string? _withoutTheTemporalEngine(IServiceProvider services) => _isRegistered(services, typeof(IScheduleManager))
    ? null
    : "and no temporal engine is registered to run one. Register a Postgres driver that has it "
      + "(.WithEFCore<TDbContext>().WithDriver.Postgres), or use a source that pushes its changes.";

  // A host with no transport does not drain its outbox, so no occurrence is delivered on it. Once occurrences are delivered
  // without a transport (#3408), this method and its use in Refusal are all there is to remove.
  private static string? _withoutATransport(IServiceProvider services) => _isRegistered(services, typeof(ITransport))
    ? null
    : "and no transport is registered: a schedule's ticks are delivered through the outbox, which only a service with a transport "
      + "drains. Register one (Whizbang.Transports.AzureServiceBus or Whizbang.Transports.RabbitMQ).";

  // A container that cannot say what is registered refuses nothing.
  private static bool _isRegistered(IServiceProvider services, Type service) =>
    services.GetService<IServiceProviderIsService>()?.IsService(service) ?? true;
}

// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.StorageChanges;

namespace Whizbang.Data.Postgres.StorageChanges;

/// <summary>
/// Answers a <see cref="StorageChangePollDue"/> by reading the source it names (#3241), through
/// <see cref="StorageChangePoller.PollAsync"/>, which logs a failed read rather than failing the tick: the next one reads
/// again, so a retry of this one would only add to it. In the shared Postgres assembly, like every built-in receptor of a
/// schedule: one in <c>Whizbang.Core</c> would be generated into every application's dispatcher.
/// </summary>
/// <param name="services">The service provider the poller is resolved from, per tick.</param>
/// <param name="logger">Logs a tick no poller can answer.</param>
/// <docs>fundamentals/storage/storage-change-events#how-a-polled-source-is-read</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StorageChanges/StorageChangePollDueReceptorTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StorageChanges/StorageChangePollScheduleTests.cs</tests>
public sealed partial class StorageChangePollDueReceptor(IServiceProvider services, ILogger<StorageChangePollDueReceptor> logger)
    : IReceptor<StorageChangePollDue> {
  /// <inheritdoc />
  public async ValueTask HandleAsync(StorageChangePollDue message, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(message);
    if (services.GetService<StorageChangePoller>() is not { } poller) {
      LogNoPoller(logger, message.Source);
      return;
    }
    _ = await poller.PollAsync(message.Source, cancellationToken).ConfigureAwait(false);
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Warning,
    Message = "Storage changes: a poll of source {Source} is due, and this service does not have storage change events registered, so it does nothing. Register Whizbang with AddWhizbang()")]
  static partial void LogNoPoller(ILogger logger, string source);
}

/// <summary>
/// Registers <see cref="StorageChangePollDueReceptor"/> with the <see cref="IReceptorRegistry"/> at start, at the three
/// stages a built-in schedule receptor needs, for the reason <see cref="ScheduledPrefixTruncateReceptorRegistrar"/> gives.
/// </summary>
/// <docs>fundamentals/storage/storage-change-events#how-a-polled-source-is-read</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StorageChanges/StorageChangePollDueReceptorTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S6672:Generic logger injection should match enclosing type", Justification = "The registrar never logs. It receives the logger for the receptor it constructs and hands it straight over, so the category names the type that actually writes the entries.")]
internal sealed class StorageChangePollDueReceptorRegistrar(
    IServiceProvider services, ILogger<StorageChangePollDueReceptor> receptorLogger) : IHostedService {
  public Task StartAsync(CancellationToken cancellationToken) {
    // INullDefault: a service with no receptors of its own has the default registry, which refuses a registration.
    if (services.GetService<IReceptorRegistry>() is { } registry and not INullDefault) {
      var receptor = new StorageChangePollDueReceptor(services, receptorLogger);
      registry.Register(receptor, LifecycleStage.LocalImmediateInline);
      registry.Register(receptor, LifecycleStage.PreOutboxInline);
      registry.Register(receptor, LifecycleStage.PostInboxInline);
    }
    return Task.CompletedTask;
  }

  public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>The receptor's registration, which the coordination both Postgres drivers share calls.</summary>
/// <docs>fundamentals/storage/storage-change-events#how-a-polled-source-is-read</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStorageChangePollRegistrationTests.cs</tests>
internal static class StorageChangePollRegistration {
  /// <summary>Hosts the registrar of <see cref="StorageChangePollDueReceptor"/>. A second call adds nothing.</summary>
  /// <param name="services">The service collection.</param>
  /// <returns>The same collection.</returns>
  internal static IServiceCollection AddWhizbangStorageChangePolling(this IServiceCollection services) {
    // A factory, not a type: naming the constructor keeps activation free of reflection.
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, StorageChangePollDueReceptorRegistrar>(static sp =>
      new StorageChangePollDueReceptorRegistrar(sp, sp.GetRequiredService<ILogger<StorageChangePollDueReceptor>>())));
    return services;
  }
}

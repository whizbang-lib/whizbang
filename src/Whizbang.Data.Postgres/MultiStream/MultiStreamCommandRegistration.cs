// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Whizbang.Core;
using Whizbang.Core.Commands.System;
using Whizbang.Core.MultiStream;
using Whizbang.Core.Notifications;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Startup;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres.Notifications;

namespace Whizbang.Data.Postgres.MultiStream;

/// <summary>
/// Wires multi-stream commands on Postgres: the store (over the null default an application's handler registration
/// leaves, in either registration order), the worker, its subscription to new-run notices, and its options.
/// </summary>
/// <docs>fundamentals/dispatcher/multi-stream-commands#registration</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MultiStream/MultiStreamCommandPostgresRegistrationTests.cs:AddWhizbangPostgresNotifications_WiresTheStoreAndTheWorkerAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MultiStream/MultiStreamCommandPostgresRegistrationTests.cs:AHandlerRegisteredBeforeTheDriver_StillGetsThePostgresStoreAsync</tests>
internal static class MultiStreamCommandRegistration {
  /// <summary>The notifications path: the store opens connections as the notification stores do, and the worker is woken
  /// by new-run notices on the signal bus.</summary>
  internal static IServiceCollection AddWhizbangMultiStreamCommands(this IServiceCollection services) {
    services.TryAddSingletonOverNullDefault<IMultiStreamCommandStore, PgMultiStreamCommandStore>();
    _addWorker(services);
    services.AddHostedService<MultiStreamCommandSubscriber>();
    return services;
  }

  /// <summary>The Dapper path: the store opens connections from the driver's connection string. The driver registers
  /// the notifications path after it (#3399), which keeps this store and adds the subscription to new-run notices.</summary>
  internal static IServiceCollection AddWhizbangMultiStreamCommands(this IServiceCollection services, string connectionString) {
    ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
    services.TryAddSingletonOverNullDefault<IMultiStreamCommandStore>(sp => new PgMultiStreamCommandStore(
      Options.Create(new WhizbangNotificationOptions { DirectConnectionString = connectionString }),
      sp.GetRequiredService<IConfiguration>(),
      sp.GetService<IOptions<ClaimWorkerOptions>>()));
    _addWorker(services);
    return services;
  }

  // The worker requires the schema gate, and this registration deliberately does not add one: the worker pipeline
  // registers the gate its initializer marks ready. A gate added here would never be marked ready in a host without
  // that initializer, and every other worker that waits on a registered gate would wait on it forever.
  private static void _addWorker(IServiceCollection services) {
    services.AddOptions<MultiStreamCommandOptions>();
    services.TryAddEnumerable(ServiceDescriptor.Singleton<
      IConfigureOptions<MultiStreamCommandOptions>, ConfigureMultiStreamCommandOptionsFromConfiguration>());
    // The worker claims each run's streams under the published partition map: the elected assigner's cache, which every
    // driver registers through the shared coordination (#2559).
    // #1357: a rebuild of named streams, or in place, is worked per stream on each stream's owner.
    services.AddMultiStreamCommandHandler<RebuildPerspectiveStreamsCommand, RebuildPerspectiveStreamsHandler>();
    if (services.Any(d => d.ServiceType == typeof(MultiStreamCommandWorker))) {
      return;
    }
    services.AddSingleton<MultiStreamCommandWorker>();
    services.AddWhizbangWorker(StartupStage.AcceptingCommands, sp => sp.GetRequiredService<MultiStreamCommandWorker>());
  }
}

/// <summary>Subscribes the worker to new-run notices on the signal bus (#2046).</summary>
/// <docs>fundamentals/dispatcher/multi-stream-commands#worker</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MultiStream/MultiStreamCommandPostgresRegistrationTests.cs:Subscriber_SubscribesTheWorkerToNewRunSignalsOnTheBusUntilStoppedAsync</tests>
internal sealed class MultiStreamCommandSubscriber(Whizbang.Core.Signals.ISignalBus bus, MultiStreamCommandWorker worker) : IHostedService {
  private IDisposable? _subscription;

  public Task StartAsync(CancellationToken cancellationToken) {
    _subscription = bus.Subscribe<Whizbang.Core.Signals.MultiStreamWorkSignal>(_ => {
      worker.RequestImmediateRun();
      return ValueTask.CompletedTask;
    });
    return Task.CompletedTask;
  }

  public Task StopAsync(CancellationToken cancellationToken) {
    _subscription?.Dispose();
    _subscription = null;
    return Task.CompletedTask;
  }
}

/// <summary>AOT-safe binding of <see cref="MultiStreamCommandOptions"/> from <see cref="MultiStreamCommandOptions.SECTION"/>.
/// A value that does not parse keeps its default.</summary>
/// <docs>fundamentals/dispatcher/multi-stream-commands#configuration</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MultiStream/MultiStreamCommandPostgresRegistrationTests.cs:Options_BindFromTheirSectionAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MultiStream/MultiStreamCommandPostgresRegistrationTests.cs:Options_AValueThatDoesNotParse_KeepsItsDefaultAsync</tests>
internal sealed class ConfigureMultiStreamCommandOptionsFromConfiguration(IConfiguration configuration)
  : IConfigureOptions<MultiStreamCommandOptions> {

  public void Configure(MultiStreamCommandOptions options) {
    var section = configuration.GetSection(MultiStreamCommandOptions.SECTION);
    if (bool.TryParse(section[nameof(options.Enabled)], out var enabled)) {
      options.Enabled = enabled;
    }
    if (int.TryParse(section[nameof(options.BatchSize)], NumberStyles.Integer, CultureInfo.InvariantCulture, out var batch)) {
      options.BatchSize = batch;
    }
    if (TimeSpan.TryParse(section[nameof(options.Lease)], CultureInfo.InvariantCulture, out var lease)) {
      options.Lease = lease;
    }
    if (int.TryParse(section[nameof(options.MaxAttempts)], NumberStyles.Integer, CultureInfo.InvariantCulture, out var attempts)) {
      options.MaxAttempts = attempts;
    }
    if (TimeSpan.TryParse(section[nameof(options.NoHandlerRetryDelay)], CultureInfo.InvariantCulture, out var noHandler)) {
      options.NoHandlerRetryDelay = noHandler;
    }
    if (TimeSpan.TryParse(section[nameof(options.PollInterval)], CultureInfo.InvariantCulture, out var poll)) {
      options.PollInterval = poll;
    }
    if (TimeSpan.TryParse(section[nameof(options.CompletedRunRetention)], CultureInfo.InvariantCulture, out var retention)) {
      options.CompletedRunRetention = retention;
    }
    if (TimeSpan.TryParse(section[nameof(options.PurgeInterval)], CultureInfo.InvariantCulture, out var purge)) {
      options.PurgeInterval = purge;
    }
  }
}

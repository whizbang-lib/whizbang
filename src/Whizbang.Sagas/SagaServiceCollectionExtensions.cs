// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Routing;
using Whizbang.Sagas.Observability;
using Whizbang.Sagas.Services;

namespace Whizbang.Sagas;

/// <summary>DI registration for Whizbang.Sagas.</summary>
public static class SagaServiceCollectionExtensions {

  /// <summary>
  /// Customizes this container's saga infrastructure, registering it first when no saga registration has. Idempotent
  /// and order-independent with the saga registrations: every call, before or after <see cref="AddSagaService{TService}"/>
  /// or a generated saga's registration, applies <paramref name="configure"/> to the container's one
  /// <see cref="SagaOptions"/> instance.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Registering a saga brings the infrastructure on its own (<see cref="TryAddWhizbangSagas"/>), so a host calls this
  /// only to customize. The dispatcher-backed <see cref="ISagaEventEmitter"/> is a default: an emitter the consumer
  /// registered first is the one saga services get. <c>Whizbang:Sagas</c> binds over the code values when the options
  /// first resolve.
  /// </para>
  /// <para>
  /// The per-item stream namespace a call sets is applied process-wide when the call is made, and the first
  /// registration in the process is kept (#2021); a later one that disagrees is reported when its host starts. A host
  /// that never calls this applies its namespace process-wide when its options first resolve.
  /// </para>
  /// </remarks>
  /// <param name="services">The service collection.</param>
  /// <param name="configure">
  /// Optional configuration callback. The most common use is overriding
  /// <c>opts.PerItemStreamNamespace</c> when the consumer has
  /// pre-existing per-item streams derived from a different namespace
  /// (e.g. a system migrating from a pre-Whizbang saga implementation):
  /// <code>
  /// services.AddWhizbangSagas(opts =&gt;
  ///   opts.PerItemStreamNamespace = Guid.Parse("0b36f8d4-3884-4c3c-b92b-fc6ec74775ea"));
  /// </code>
  /// </param>
  /// <returns>The same service collection.</returns>
  /// <docs>fundamentals/sagas/completion-orchestration#hand-written-sagas</docs>
  /// <tests>tests/Whizbang.Sagas.Component.Tests/Services/SagaWatchdogTickRoutingTests.cs:AddWhizbangSagas_RegistersTheRouterRegistrarAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Component.Tests/Services/SagaFrameworkEventRoutingTests.cs:AServiceWithNoSaga_SubscribesToNoSagaFrameworkEventAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaItemStreamIdDeriverTests.cs:TwoContainers_EachResolveADeriverForTheirOwnNamespaceAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaItemStreamsFirstRegistrationWinsTests.cs:ALaterRegistrationWithADifferentNamespace_WarnsNamingBothAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaRegistrationDefaultsTests.cs:AddWhizbangSagas_BeforeAndAfterTheSagaRegistration_OneOptionsInstanceWithEveryCustomizationAsync</tests>
  public static IServiceCollection AddWhizbangSagas(this IServiceCollection services, Action<SagaOptions>? configure = null) {
    ArgumentNullException.ThrowIfNull(services);
    var infrastructure = _ensureInfrastructure(services);
    var opts = infrastructure.Options;
    configure?.Invoke(opts);

    // This host's per-item stream ids derive from these options: the deriver, and every saga service built with them,
    // read this host's namespace however many hosts the process builds (#1888). The process-wide value, for code with
    // no container (SagaItemStreams.Of without a namespace), is the first registration's (#2021): a later one that
    // disagrees leaves it and says so when its host starts, since no logger exists while services are registered.
    infrastructure.NamespaceApplied = true;
    var processWide = SagaItemStreams.RegisterAppDefaultNamespace(opts.PerItemStreamNamespace);
    if (processWide != opts.PerItemStreamNamespace) {
      var requested = opts.PerItemStreamNamespace;
      services.AddHostedService(sp => new SagaItemStreamNamespaceConflictWarning(
        sp.GetRequiredService<ILogger<SagaItemStreamNamespaceConflictWarning>>(), processWide, requested));
    }
    return services;
  }

  /// <summary>
  /// Registers the saga infrastructure when this container does not have it yet: the host's <see cref="SagaOptions"/>
  /// bound from <c>Whizbang:Sagas</c>, the saga metrics, the per-item stream id deriver, the default
  /// <see cref="ISagaEventEmitter"/>, the router for watchdog ticks and abandon deadlines with their subscriptions, and
  /// the maintenance steps. Does nothing when it is already registered.
  /// </summary>
  /// <remarks>
  /// Every saga registration calls this, <see cref="AddSagaService{TService}"/> and the one a <c>[Saga]</c> declaration
  /// generates alike, so registering a saga is enough for its service to resolve (#2739). It applies no customization;
  /// <see cref="AddWhizbangSagas"/> is the way to customize, before or after.
  /// </remarks>
  /// <param name="services">The service collection.</param>
  /// <returns>The same service collection.</returns>
  /// <docs>fundamentals/sagas/whizbang-sagas#registering-a-saga</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaRegistrationDefaultsTests.cs:AddSagaServiceOnly_ResolvesTheServiceOnConfiguredValuesAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaRegistrationDefaultsTests.cs:GeneratedSagaRegistrationOnly_ResolvesTheServiceOnConfiguredValuesAsync</tests>
  public static IServiceCollection TryAddWhizbangSagas(this IServiceCollection services) {
    ArgumentNullException.ThrowIfNull(services);
    _ensureInfrastructure(services);
    return services;
  }

  /// <summary>The container's saga infrastructure, registered on first use; the one options instance it serves.</summary>
  private static SagaInfrastructure _ensureInfrastructure(IServiceCollection services) {
    foreach (var descriptor in services) {
      if (descriptor.ServiceType == typeof(SagaInfrastructure) && descriptor.ImplementationInstance is SagaInfrastructure existing) {
        return existing;
      }
    }

    var infrastructure = new SagaInfrastructure(new SagaOptions { RegisteredWithHost = true });
    services.AddSingleton(infrastructure);
    var opts = infrastructure.Options;

    // Whizbang:Sagas binds over the code values when the options first resolve, so the watchdog and
    // the stranded-saga sweep can be tuned at deploy time (#1014). A key that is absent leaves the
    // code value alone.
    services.AddSingleton(sp => {
      // A host that never customized applies its namespace process-wide now, the first registration kept (#2021).
      if (!infrastructure.NamespaceApplied) {
        infrastructure.NamespaceApplied = true;
        var processWide = SagaItemStreams.RegisterAppDefaultNamespace(opts.PerItemStreamNamespace);
        if (processWide != opts.PerItemStreamNamespace) {
          new SagaItemStreamNamespaceConflictWarning(
            sp.GetRequiredService<ILogger<SagaItemStreamNamespaceConflictWarning>>(), processWide, opts.PerItemStreamNamespace).Report();
        }
      }
      // The host's saga metrics reach every saga service given these options; a host with no metrics counts nothing.
      opts.Metrics = sp.GetService<WhizbangMetrics>() is null ? null : sp.GetRequiredService<SagaMetrics>();
      _applyReclaimRetryBackoff(sp, opts);
      // The lock engine a saga's [HoldsLock] declarations use (#1390); a host without one fails a locking saga, stated.
      opts.Locks = sp.GetService<Whizbang.Core.Locks.NamedLocks>();
      // The timeframes this host declared for its hand-written saga services, wherever AddSagaService was called.
      foreach (var declaration in sp.GetServices<SagaAbandonDeclaration>()) {
        opts.DeclareAbandonAfter(declaration.SagaName, declaration.AbandonAfter);
      }
      return _bindFromConfiguration(sp.GetService<IConfiguration>(), opts);
    });
    services.AddSingleton<SagaMetrics>(sp => new SagaMetrics(sp.GetRequiredService<WhizbangMetrics>()));
    // A saga's [HoldsLock] declarations need the lock engine (#1390); AddWhizbang registers it too, and both are TryAdds.
    Whizbang.Core.Locks.LockServiceCollectionExtensions.AddWhizbangLocks(services);
    // Derives under the options this container serves, so the deriver and the saga services agree on the namespace.
    services.TryAddSingleton<ISagaItemStreamIdDeriver>(sp => new SagaItemStreamIdDeriver(sp.GetRequiredService<SagaOptions>()));
    // The default: a consumer that registered its own emitter first keeps it.
    services.TryAddScoped<ISagaEventEmitter>(_dispatcherEmitterOrNone);

    // Every saga started through BaseSagaService arms a completion watchdog tick and an abandon deadline. A saga
    // declared with [Saga] gets generated receivers for them; a hand-written one relies on these routers, which route
    // each by saga name to the services registered with AddSagaService. What the routers receive is declared consumed
    // by AddSagaService, not here: a service that runs no saga does not subscribe to the shared saga topic (#3078).
    services.AddHostedService<SagaWatchdogTickRouterRegistrar>();
    // A cancel sent by another service reaches this one only if its inbox subscribes to the command (#2694).
    services.AddRuntimeCommandSubscription<CancelSagaCommand>();
    // Every registered saga service must have an abandon timeframe; the host refuses to start naming any that has none.
    services.AddHostedService<SagaAbandonDeclarationCheck>();

    // A lost tick ends a saga's watchdog chain for good. The maintenance cycle re-arms sagas whose
    // chain has ended.
    services.TryAddEnumerable(ServiceDescriptor.Scoped<Whizbang.Core.Workers.IMaintenanceStep, StrandedSagaSweepStep>());
    // The sweep's closed-run scan reads one window of closed claims per pass and resumes where the last ended (#2762).
    services.TryAddSingleton<ClosedRunScanCursor>();
    // The claims a saga spends as it runs are pruned once past their retention; the stall and closed claims, records,
    // are kept.
    services.TryAddEnumerable(ServiceDescriptor.Scoped<Whizbang.Core.Workers.IMaintenanceStep, SagaClaimPruneStep>());
    // The general expiry prune leaves the saga claims to that step, so a completion claim lives out its
    // retention and a stall claim is never pruned (#999).
    foreach (var prefix in SagaClaimPruneStep.GetOwnedClaimPrefixes()) {
      services.AddRetainedClaimKeyPrefix(prefix);
    }
    return infrastructure;
  }

  /// <summary>
  /// The default emitter, or none in a host with no dispatcher: it has nothing to publish through there, and code that
  /// asks whether the host has an emitter (the stranded-saga sweep) must be told no rather than fail (#3441). Asked when
  /// the emitter resolves, so the dispatcher may be registered before the sagas or after.
  /// </summary>
  /// <docs>fundamentals/sagas/whizbang-sagas#registering-a-saga</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/SagaServiceCollectionExtensionsTests.cs:AddWhizbangSagas_NoDispatcher_HasNoEmitter_AndOneRegisteredLaterBringsItAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/Services/StrandedSagaSweepStepTests.cs:Step_SagasRegisteredAndNoDispatcher_SweepsWithNothingLoggedAsync</tests>
  private static ISagaEventEmitter _dispatcherEmitterOrNone(IServiceProvider services) =>
    services.GetService<IDispatcher>() is { } dispatcher
      ? new DispatcherSagaEventEmitter(dispatcher, services.GetService<IClaimedEmissionStore>(), services.GetService<IClosedRunReclaimer>())
      : null!;   // the container answers GetService with null, as it does for a service nobody registered

  /// <summary>
  /// Registers a hand-written saga service, with how long a run of it may go without an outcome before it is
  /// abandoned, so its watchdog ticks and abandon deadlines reach it.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Registers <typeparamref name="TService"/> scoped, and exposes the same scoped instance as an
  /// <see cref="ISagaWatchdogParticipant"/> for the framework's router. Without the second registration a hand-written
  /// saga still arms its watchdog and its deadline, but they are delivered to nothing and discarded.
  /// </para>
  /// <para>
  /// <paramref name="abandonAfter"/> is the abandon timeframe a <c>[Saga]</c> declares as <c>AbandonAfter</c>: required,
  /// with no default, because how long a run may take is a property of the domain. The host refuses to start when a
  /// registered saga service's name has no timeframe, naming the saga.
  /// </para>
  /// <para>
  /// It registers the stream every run of the saga opens as a run stream (#2772), as a <c>[Saga]</c>'s generated code does:
  /// <typeparamref name="TService"/> names it (<see cref="ISagaRunStreamOwner"/>; <c>BaseSagaService</c> names its
  /// <c>TInit</c>), so an archived run restores for the run's own events and an open run is never archived for being
  /// quiet, with nothing configured. Sagas sharing one initiated event share its stream type, each with its own closed
  /// claim.
  /// </para>
  /// <para>
  /// It also registers the saga infrastructure when the container does not have it yet (<see cref="TryAddWhizbangSagas"/>),
  /// so this is all a hand-written saga needs; <see cref="AddWhizbangSagas"/> customizes it, before or after. A saga
  /// declared with <c>[Saga]</c> already has generated receivers and must not also be registered here, or every tick
  /// would be handled, and re-armed, twice.
  /// </para>
  /// </remarks>
  /// <typeparam name="TService">The saga service: a <c>BaseSagaService</c>, or another participant that names its run stream.</typeparam>
  /// <param name="services">The service collection.</param>
  /// <param name="sagaName">The saga's name: the name the service publishes its events under.</param>
  /// <param name="abandonAfter">How long a run may go without an outcome before it is abandoned. Greater than zero.</param>
  /// <returns>The same service collection.</returns>
  /// <exception cref="ArgumentException"><paramref name="sagaName"/> is blank.</exception>
  /// <exception cref="ArgumentOutOfRangeException"><paramref name="abandonAfter"/> is zero or negative.</exception>
  /// <docs>fundamentals/sagas/closing-the-books#abandon-timeframe</docs>
  /// <tests>tests/Whizbang.Sagas.Component.Tests/Services/SagaWatchdogTickRoutingTests.cs:AddSagaService_RegistersTheServiceAndItsWatchdogParticipationAsOneInstanceAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Component.Tests/SagaAbandonDeclarationTests.cs:AddSagaService_ParticipantWithoutAbandonAfter_FailsHostStartAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Component.Tests/SagaAbandonDeclarationTests.cs:AddSagaService_DeclaredTimeframe_IsTheHostsAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/HandWrittenSagaRunStreamTests.cs:AddSagaService_RegistersTheRunStreamOfTheServicesInitiatedEvent_WithTheSagasClosedClaimAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Tests/HandWrittenSagaRunStreamTests.cs:TheHostsLifecycleOptions_ResolvedAfterAddSagaService_MakeEverySharedRunStreamARunStreamAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Component.Tests/Services/SagaWatchdogTickRoutingTests.cs:AddSagaService_DeclaresTheTickAsConsumed_OnceHoweverOftenItIsCalledAsync</tests>
  /// <tests>tests/Whizbang.Sagas.Component.Tests/Services/SagaFrameworkEventRoutingTests.cs:AServiceWithNoSaga_SubscribesToNoSagaFrameworkEventAsync</tests>
  // DynamicallyAccessedMembers keeps TService's public constructors through trimming so the container
  // can build it under native AOT — the same annotation AddScoped<TService> itself declares.
  public static IServiceCollection AddSagaService<
      [System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(
        System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicConstructors)] TService>(
      this IServiceCollection services, string sagaName, TimeSpan abandonAfter)
      where TService : class, ISagaWatchdogParticipant, ISagaRunStreamOwner {
    ArgumentNullException.ThrowIfNull(services);
    ArgumentException.ThrowIfNullOrWhiteSpace(sagaName);
    ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(abandonAfter, TimeSpan.Zero);
    _ensureInfrastructure(services);
    services.AddScoped<TService>();
    services.AddScoped<ISagaWatchdogParticipant>(sp => sp.GetRequiredService<TService>());
    services.AddSingleton(new SagaAbandonDeclaration(sagaName, abandonAfter));
    // The routers are registered at startup, so the compile-time subscription discovery that finds generated receptors
    // cannot see them. Declare what they receive as consumed so the transport subscribes to its topic as it would for a
    // generated receiver; a host that also has one subscribes once. Only a host that runs a saga declares them (#3078).
    services.AddRuntimeEventSubscription<SagaCompletionWatchdogTickEvent>();
    services.AddRuntimeEventSubscription<SagaAbandonDeadlineEvent>();
    services.AddRuntimeEventSubscription<SagaReclaimDueEvent>();
    // The stream each run opens is a run stream (#2772), as a [Saga]'s is: registered now, before the host builds, so the
    // lifecycle options the host resolves make it AutoRestore and wait for the run's closed claim.
    TService.RegisterRunStream(sagaName);
    return services;
  }

  /// <summary>
  /// Applies <c>Whizbang:Sagas</c> to <paramref name="options"/>. The keys bind into a section of their
  /// own and are copied across only when present, so an absent key leaves the code value alone. The
  /// per-item stream namespace has no key: it is stream identity, applied process-wide at registration,
  /// and a key that changed it here would disagree with every stream derived before.
  /// </summary>
  /// <summary>
  /// A reclaim a guard of the removal deferred retries on the maintenance worker's destruction backoff (#2695), when the
  /// host registers the maintenance worker's options.
  /// </summary>
  private static void _applyReclaimRetryBackoff(IServiceProvider services, SagaOptions options) {
    if (services.GetService<Microsoft.Extensions.Options.IOptions<Whizbang.Core.Workers.MaintenanceWorkerOptions>>() is { } maintenance) {
      options.ReclaimRetryBackoff = TimeSpan.FromSeconds(maintenance.Value.DestructionRetryBackoffSeconds);
    }
  }

  private static SagaOptions _bindFromConfiguration(IConfiguration? configuration, SagaOptions options) {
    if (configuration is not null) {
      var section = new SagaConfigurationSection();
#pragma warning disable IL2026, IL3050 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
      configuration.GetSection("Whizbang:Sagas").Bind(section);
#pragma warning restore IL2026, IL3050
      section.ApplyTo(options);
    }
    return options;
  }
}

/// <summary>
/// The keys of <c>Whizbang:Sagas</c>. Each is nullable so an absent key leaves the value code set alone.
/// </summary>
internal sealed class SagaConfigurationSection {
  public TimeSpan? MinWatchdogDelay { get; set; }
  public TimeSpan? MaxWatchdogDelay { get; set; }
  public TimeSpan? WatchdogSafetyMargin { get; set; }
  public int? MaxConsecutiveStalls { get; set; }
  public double? StallBackoffMultiplier { get; set; }
  public TimeSpan? StrandedSagaIdleGuard { get; set; }
  public TimeSpan? StrandedSagaRearmInterval { get; set; }
  public TimeSpan? ClaimRetention { get; set; }
  public int? ClosingSummaryFailureLimit { get; set; }
  public TimeSpan? RunStateCacheTtl { get; set; }
  public TimeSpan? CanceledRunQuietPeriod { get; set; }
  public TimeSpan? ClosedRunReclaimGrace { get; set; }
  public int? ReclaimBatchSize { get; set; }
  public TimeSpan? ClosedRunReclaimMaxDuration { get; set; }
  public Dictionary<string, SagaTypeConfigurationSection>? Types { get; set; }

  public void ApplyTo(SagaOptions options) {
    options.MinWatchdogDelay = MinWatchdogDelay ?? options.MinWatchdogDelay;
    options.MaxWatchdogDelay = MaxWatchdogDelay ?? options.MaxWatchdogDelay;
    options.WatchdogSafetyMargin = WatchdogSafetyMargin ?? options.WatchdogSafetyMargin;
    options.MaxConsecutiveStalls = MaxConsecutiveStalls ?? options.MaxConsecutiveStalls;
    options.StallBackoffMultiplier = StallBackoffMultiplier ?? options.StallBackoffMultiplier;
    options.StrandedSagaIdleGuard = StrandedSagaIdleGuard ?? options.StrandedSagaIdleGuard;
    options.StrandedSagaRearmInterval = StrandedSagaRearmInterval ?? options.StrandedSagaRearmInterval;
    options.ClaimRetention = ClaimRetention ?? options.ClaimRetention;
    options.ClosingSummaryFailureLimit = ClosingSummaryFailureLimit ?? options.ClosingSummaryFailureLimit;
    options.RunStateCacheTtl = RunStateCacheTtl ?? options.RunStateCacheTtl;
    options.CanceledRunQuietPeriod = CanceledRunQuietPeriod ?? options.CanceledRunQuietPeriod;
    options.ClosedRunReclaimGrace = ClosedRunReclaimGrace ?? options.ClosedRunReclaimGrace;
    options.ReclaimBatchSize = ReclaimBatchSize ?? options.ReclaimBatchSize;
    options.ClosedRunReclaimMaxDuration = ClosedRunReclaimMaxDuration ?? options.ClosedRunReclaimMaxDuration;
    foreach (var (sagaName, type) in Types ?? []) {
      type.ApplyTo(options, sagaName);
    }
  }
}

/// <summary>The keys of <c>Whizbang:Sagas:Types:&lt;SagaName&gt;</c>: one saga's settings.</summary>
internal sealed class SagaTypeConfigurationSection {
  public TimeSpan? AbandonAfter { get; set; }
  public TimeSpan? ReclaimGrace { get; set; }
  public SagaProgressDisposition? ProgressDisposition { get; set; }

  /// <summary>Applies the keys this saga's section sets to its settings in <paramref name="options"/>.</summary>
  public void ApplyTo(SagaOptions options, string sagaName) {
    if (AbandonAfter is { } abandonAfter) {
      options.ConfigureAbandonAfter(sagaName, abandonAfter);
    }
    if (ReclaimGrace is { } reclaimGrace) {
      options.ConfigureReclaimGrace(sagaName, reclaimGrace);
    }
    if (ProgressDisposition is { } disposition) {
      options.ConfigureProgressDisposition(sagaName, disposition);
    }
  }
}

/// <summary>
/// The marker that a container's saga infrastructure is registered, holding the one <see cref="SagaOptions"/> instance
/// every registration and customization of that container shares.
/// </summary>
/// <param name="options">The container's saga options.</param>
internal sealed class SagaInfrastructure(SagaOptions options) {
  public SagaOptions Options { get; } = options;

  /// <summary>Whether this container's per-item stream namespace has been applied process-wide.</summary>
  public bool NamespaceApplied { get; set; }
}

/// <summary>The abandon timeframe a host declared for a hand-written saga service, through <c>AddSagaService</c>.</summary>
/// <param name="SagaName">The saga's name.</param>
/// <param name="AbandonAfter">How long a run may go without an outcome.</param>
internal sealed record SagaAbandonDeclaration(string SagaName, TimeSpan AbandonAfter);

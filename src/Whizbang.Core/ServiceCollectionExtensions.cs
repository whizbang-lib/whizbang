// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Whizbang.Core.Configuration;
using Whizbang.Core.DependencyInjection;
using Whizbang.Core.Diagnostics;
using Whizbang.Core.Lenses;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives.Sync;
using Whizbang.Core.Security;
using Whizbang.Core.Tags;
using Whizbang.Core.Tracing;
using Whizbang.Core.Workers;

namespace Whizbang.Core;

/// <summary>
/// Extension methods for registering Whizbang services with dependency injection.
/// Provides the unified AddWhizbang() API.
/// </summary>
/// <tests>tests/Whizbang.Core.Tests/ServiceCollectionExtensionsTests.cs</tests>
public static class ServiceCollectionExtensions {
  /// <summary>
  /// Registers Whizbang core infrastructure services and returns a builder for storage configuration.
  /// This is the unified entry point for configuring Whizbang.
  /// </summary>
  /// <param name="services">The service collection.</param>
  /// <returns>A WhizbangBuilder for configuring storage providers.</returns>
  /// <remarks>
  /// <para>
  /// Use this method to register all Whizbang core services in one call.
  /// This includes message security services (IScopeContextAccessor, IMessageSecurityContextProvider)
  /// which enable security context propagation from message envelopes to receptors.
  /// After calling AddWhizbang(), chain storage configuration methods like:
  /// </para>
  /// <para>
  /// <strong>EF Core with Postgres:</strong>
  /// <code>
  /// services
  ///     .AddWhizbang()
  ///     .WithEFCore&lt;MyDbContext&gt;()
  ///     .WithDriver.Postgres;
  /// </code>
  /// </para>
  /// <para>
  /// <strong>EF Core with InMemory (testing):</strong>
  /// <code>
  /// services
  ///     .AddWhizbang()
  ///     .WithEFCore&lt;MyDbContext&gt;()
  ///     .WithDriver.InMemory;
  /// </code>
  /// </para>
  /// </remarks>
  /// <tests>tests/Whizbang.Core.Tests/ServiceCollectionExtensionsTests.cs:AddWhizbang_WithValidServices_ReturnsWhizbangBuilderAsync</tests>
  /// <tests>tests/Whizbang.Core.Tests/ServiceCollectionExtensionsTests.cs:AddWhizbang_RegistersCoreServices_SuccessfullyAsync</tests>
  public static WhizbangBuilder AddWhizbang(this IServiceCollection services)
      => AddWhizbang(services, configure: null);

  /// <summary>
  /// Registers Whizbang core infrastructure services with configuration options.
  /// </summary>
  /// <param name="services">The service collection.</param>
  /// <param name="configure">Optional configuration action for Whizbang options.</param>
  /// <returns>A WhizbangBuilder for configuring storage providers.</returns>
  /// <remarks>
  /// <para>
  /// Use this method to configure Whizbang behavior including tag processing.
  /// This method can be called multiple times safely - hook registrations from
  /// all calls are merged together. This enables different parts of your startup
  /// code to register different hooks independently.
  /// </para>
  /// <example>
  /// <code>
  /// // First call registers notification hooks
  /// services.AddWhizbang(options => {
  ///     options.Tags.UseHook&lt;SignalTagAttribute, SignalRNotificationHook&gt;();
  /// });
  ///
  /// // Second call registers telemetry (hooks are merged)
  /// services.AddWhizbang(options => {
  ///     options.Tags.UseHook&lt;TelemetryTagAttribute, OpenTelemetryHook&gt;();
  /// });
  /// </code>
  /// </example>
  /// </remarks>
  /// <docs>operations/dependency-injection/registration-validation#multiple-addwhizbang-calls</docs>
  /// <tests>tests/Whizbang.Core.Tests/ServiceCollectionExtensionsTests.cs:AddWhizbang_CalledMultipleTimes_PreservesHooksFromFirstCall_Async</tests>
  /// <tests>tests/Whizbang.Core.Tests/ServiceCollectionExtensionsTests.cs:AddWhizbang_CalledMultipleTimes_MergesHooksFromBothCalls_Async</tests>
  /// <tests>tests/Whizbang.Core.Tests/ServiceCollectionExtensionsTests.cs:AddWhizbang_ServiceDescriptor_HasImplementationInstance_Async</tests>
  /// <tests>tests/Whizbang.Core.Tests/ServiceCollectionExtensionsTests.cs:AddWhizbang_CalledMultipleTimes_ImplementationInstancePreserved_Async</tests>
  public static WhizbangBuilder AddWhizbang(
      this IServiceCollection services,
      Action<WhizbangCoreOptions>? configure) {
    // Logging is a dependency of the framework, not an optional extra. Every component that logs
    // resolves its logger with GetService<ILogger...>() and falls back to NullLogger, so a
    // container that never registered logging produced a framework that ran correctly and said
    // nothing — no error at registration, none at construction, none at the first log call. The
    // only symptom was absent logs, which is expensive to diagnose precisely because nothing
    // failed. A generic host calls AddLogging itself; a bare ServiceCollection does not, and that
    // is the case this closes.
    //
    // AddLogging is TryAdd-based internally, so it never overrides a host's own logging
    // configuration — it only guarantees ILoggerFactory and ILogger<T> resolve.
    //
    // Deliberately NOT paired with converting those GetService calls to GetRequiredService: a
    // component must keep working when constructed against a minimal provider that never saw
    // AddWhizbang, which is a property the test suite relies on in over a thousand places.
    // Registration is guaranteed here; resolution stays tolerant.
    services.AddLogging();

    // Register startup logger (logs Whizbang version via ILogger on first call only)
    if (!services.Any(s => s.ServiceType == typeof(WhizbangCoreOptions))) {
      // It warns about the .NET runtime the process runs on (#3391); a registered JitRuntime stands in for it in a test.
      services.AddSingleton<IHostedService, WhizbangStartupLogger>(sp => new WhizbangStartupLogger(
        sp.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>(),
        sp.GetRequiredService<Observability.IServiceInstanceProvider>(),
        sp.GetRequiredService<WhizbangCoreOptions>()) {
        Runtime = sp.GetService<Diagnostics.JitRuntime>() ?? Diagnostics.JitRuntime.Current,
      });
    }

    // Create and configure options
    var coreOptions = new WhizbangCoreOptions();
    configure?.Invoke(coreOptions);

    // Register WhizbangCoreOptions as singleton (only if not already registered)
    // This allows AddWhizbang() to be called multiple times - first call wins for options.
    // #1014: Whizbang:Core (and Whizbang:ShowBanner) bind over the lambda's values when it first resolves.
    services.TryAddSingleton(sp => ProcessWideOptionsBinding.BindCore(sp, coreOptions));

    // Merge tag hooks into existing TagOptions if already registered
    // This allows hooks registered in separate AddWhizbang() calls to be combined
    var existingTagOptions = services.FirstOrDefault(s => s.ServiceType == typeof(TagOptions));
    if (existingTagOptions?.ImplementationInstance is TagOptions existing) {
      _mergeTagOptions(existing, coreOptions.Tags);
    } else {
      // First registration - add TagOptions
      services.TryAddSingleton(coreOptions.Tags);
    }
    // The consumer-side classification rules (priority step 2); the first registration's instance is kept.
    services.TryAddSingleton(coreOptions.Priority);

    // Tag-policy startup validation: the reserved sys- tag prefix and coalesce-binding
    // ambiguity are checked when the host starts (a hosted service so every assembly's
    // [ModuleInitializer] has populated MessageTagRegistry by then); a violation aborts
    // host.RunAsync() instead of shipping under a policy nobody declared.
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, TagPolicyStartupValidator>());

    // #1490: .NET binding ignores a key no options class reads, so a removed or misspelled Whizbang:* key
    // left its setting at the default without a word. At host start every configured Whizbang:* key is
    // checked against the embedded configuration key manifest; each one nothing reads is logged once at
    // Warning (naming the replacement of a removed key), or fails start under
    // Whizbang:Configuration:UnknownKeys = Throw.
    services.AddOptions<ConfigurationCheckOptions>();
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfigureOptions<ConfigurationCheckOptions>, ConfigureConfigurationCheckOptions>(
      sp => new ConfigureConfigurationCheckOptions(sp.GetService<IConfiguration>())));
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, UnknownConfigurationKeyStartupValidator>(
      sp => new UnknownConfigurationKeyStartupValidator(
        sp.GetRequiredService<IOptions<ConfigurationCheckOptions>>(),
        sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<UnknownConfigurationKeyStartupValidator>>(),
        sp.GetService<IConfiguration>())));

    // #2201: items two assemblies both register (a perspective, a receptor, a model) are reported at host start,
    // naming the item and both assemblies; Whizbang:Startup:RegistrationCollisions = Fail stops the start instead.
    // Every per-assembly registration adds the check too; registering it here gives every host its setting.
    services.AddRegistrationCollisionCheck();

    // #2251: once the service is running, every setting it reads is logged with its value and where it came from.
    services.AddWhizbangStartupSettingsReport();

    // #2712: the application's operating state (Whizbang:OperatingMode; missing means Normal), which every transport
    // registration and every Whizbang seam that reaches outside obeys.
    OperatingMode.OperatingModeServiceCollectionExtensions.AddWhizbangOperatingState(services);

    // #1390: named locks (Whizbang:Locks): in process until a database driver registers its engine.
    Locks.LockServiceCollectionExtensions.AddWhizbangLocks(services);

    // #3241: storage change events (Whizbang:StorageChanges): nothing is read until a watch names a source a storage
    // provider package registers; a watch its source cannot serve refuses the start.
    StorageChanges.StorageChangeServiceCollectionExtensions.AddWhizbangStorageChanges(services);

    // #2285: the service-wide defaults for streaming events into composites, with a byte limit derived from the transport
    // and the body-offload threshold.
    Whizbang.Core.Minting.CompositeBatchServiceCollectionExtensions.AddWhizbangCompositeBatches(services);

    // Inert-concurrency report: ParallelizeStreams defaults to false on BOTH WorkCoordinatorOptions
    // and OrderedStreamProcessorOptions, while the width options default to 16 and 8 — so the
    // shipped default advertises concurrency the runtime will not use, and every deployment
    // inherits that silently. Warning, never a boot failure: serial is slow, not incorrect, and a
    // host that starts today must keep starting after an upgrade.
    services.TryAddEnumerable(
      ServiceDescriptor.Singleton<IHostedService, Whizbang.Core.Diagnostics.InertConcurrencyStartupReporter>());

    // #587: runtime re-emission cascade diagnostic — fires at the dispatcher's publish seam.
    // Nullable dependencies throughout: a host without the registry or metrics stays inert.
    services.TryAddSingleton(sp => new Whizbang.Core.Observability.ReEmissionDiagnostic(
      sp.GetService<Whizbang.Core.Messaging.IReceptorRegistryQuery>(),
      sp.GetService<Microsoft.Extensions.Logging.ILogger<Whizbang.Core.Observability.ReEmissionDiagnostic>>(),
      sp.GetService<Whizbang.Core.Observability.DispatcherMetrics>()));

    // Coalesce-group resolver: the AOT tag lookup the outbox mint seams consult to stamp
    // tag-bound coalesce groups + max-delay floors. Singleton — it caches per-type-name
    // resolution over the (post-startup immutable) tag registry and bindings. Resolution-time
    // is where the built-in audit binding (EnableAudit's knobs -> Coalesce(SystemTags.AUDIT))
    // is applied: all registration ordering has settled by then, and add-if-absent semantics
    // keep any host binding for the tag in charge.
    services.TryAddSingleton(sp => {
      var tagOptions = sp.GetRequiredService<TagOptions>();
      SystemEvents.SystemEventCoalesceDefaults.Apply(
        tagOptions,
        sp.GetOptionsValue<SystemEvents.SystemEventOptions>());
      // Whizbang:Tags:Coalesce:<tag> overrides the code policies (#1012).
      TagCoalesceConfigurationBinder.Apply(tagOptions, sp.GetService<IConfiguration>());
      return new CoalesceGroupResolver(tagOptions, sp.GetService<TimeProvider>());
    });

    // TransportNamespace resolver (topology arc phase 8): the AOT tag lookup the transport
    // boundary consults to map a message type to its broker namespace. Singleton for the same
    // reason as CoalesceGroupResolver — it caches per-type-name resolution over the
    // (post-startup immutable) registry and bindings. The configuration binder is applied at
    // resolution time so `Whizbang:Tags:RouteNamespace:<tag>` wins over the code callback and
    // an operator can re-class traffic without a redeploy.
    services.TryAddSingleton(sp => {
      var tagOptions = sp.GetRequiredService<TagOptions>();
      TagRouteNamespaceConfigurationBinder.Apply(tagOptions, sp.GetService<IConfiguration>());
      return new TransportNamespaceResolver(tagOptions);
    });

    // Control-class resolver (topology arc phase 9): the sibling lookup the RECEIVE boundary
    // consults, answering "is this type-name in the sys-control class?" so the non-durable path is
    // taken for it and for nothing else. Singleton for the same caching reason as above.
    services.TryAddSingleton(_ => new ControlClassResolver());

    // Register TracingOptions with IOptions pattern
    _configureTracingOptions(services, coreOptions);

    // Register IConfiguration binding as PostConfigure (IConfiguration is optional)
    // Use TryAdd to avoid duplicate registrations when AddWhizbang() is called multiple times
    services.TryAddSingleton<IPostConfigureOptions<TracingOptions>>(sp =>
      new TracingOptionsPostConfigure(sp.GetRequiredService<IConfiguration>()));

    // Register hooks with DI (scoped lifetime for access to DbContext, etc.)
    _registerTagHooks(services, coreOptions);

    // Register MessageTagProcessor as Singleton (only if not already registered)
    services.TryAddSingleton<IMessageTagProcessor>(sp => {
      var tagOptions = sp.GetRequiredService<TagOptions>();
      // Payload-size thresholds bound from configuration (Whizbang:Tags:PayloadSize...) win over
      // the code defaults, so an operator can raise the line for a wide-by-design tag without a
      // redeploy. Idempotent; the startup validator applies the same binder, whichever runs first.
      TagPayloadSizeConfigurationBinder.Apply(tagOptions, sp.GetService<IConfiguration>());
      var scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();
      return new MessageTagProcessor(tagOptions, scopeFactory);
    });

    // Register core infrastructure services
    _registerCoreServices(services);

    // Register perspective synchronization services
    _registerPerspectiveSyncServices(services);

    // Register the Phase C work-pump pipeline (heartbeat, claim, inbox-handler,
    // and the four batched flush workers + their channel surfaces).
    // Driver-specific extensions (.WithDriver.Postgres()) wire IWorkCoordinator
    // and may replace IWorkNotificationListener with a real Postgres LISTEN impl.
    // Idempotent: TryAdd / AddOptions inside AddWhizbangWorkers handle repeat calls.
    services.AddWhizbangWorkers();

    // Auto-invoke generated service registration callbacks
    // These are set by source-generated module initializers in consumer assemblies. Only the host's own service's
    // are replayed (#2243): the scope, and the startup report that names it.
    services.AddServiceAssemblyScope();
    ServiceRegistrationCallbacks.InvokeAll(services, coreOptions.Services);

    // Turnkey: if the ASP.NET hosting assembly is loaded, its [ModuleInitializer] set
    // HostingIntegration; fold AddWhizbangAspNet() in automatically (health checks + the
    // schema-availability gate). Opt out via AutoRegisterAspNetHosting = false and call it yourself.
    if (coreOptions.AutoRegisterAspNetHosting) {
      ServiceRegistrationCallbacks.HostingIntegration?.Invoke(services);
    }

    // Turnkey (#2502): every loaded storage provider package (Whizbang.Storage.AzureBlob) registers itself; each of its
    // features activates when its configuration names an account. Opt out via AutoRegisterStorageProviders = false. The
    // startup report names the provider each feature uses, and warns when configuration names an account for a package
    // that is not loaded.
    if (coreOptions.AutoRegisterStorageProviders) {
      ServiceRegistrationCallbacks.InvokeStorageProviders(services);
    }
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, Configuration.StorageProviderStartupReport>(
      sp => new Configuration.StorageProviderStartupReport(sp)));

    // Auto-invoke WhizbangId provider DI callbacks if any were registered
    WhizbangIdProviderRegistry.InvokeDICallbacks(services);

    // Registration validation runs at STARTUP, not here. Storage and transport drivers register
    // their services afterwards on the builder chain, so checking now would report every
    // driver-supplied service as missing. A guard that fails on correct compositions gets
    // switched off, and takes the real failures with it.
    if (coreOptions.ValidateRegistrations) {
      services.AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(
        new DependencyInjection.RegistrationValidationStartup(
          services,
          DependencyInjection.WhizbangServiceRequirements.All,
          enabled: true));
    }

    return new WhizbangBuilder(services);
  }

  /// <summary>
  /// Folds a later <c>AddWhizbang</c> call's tag options into the registered instance: hooks not yet registered are
  /// added; coalesce bindings, transport-namespace route bindings and priority declarations are last-wins per tag,
  /// the same rule each has inside a single call.
  /// </summary>
  private static void _mergeTagOptions(TagOptions existing, TagOptions incoming) {
    // S3267: Loop has side effects (registering hooks via UseHookRegistration) — LINQ not appropriate
#pragma warning disable S3267
    foreach (var hook in incoming.HookRegistrations) {
      if (!existing.HookRegistrations.Any(h => h.AttributeType == hook.AttributeType && h.HookType == hook.HookType)) {
        existing.UseHookRegistration(hook);
      }
    }
#pragma warning restore S3267
    foreach (var binding in incoming.CoalesceBindings) {
      existing.UseCoalesceBinding(binding.Key, binding.Value);
    }
    foreach (var binding in incoming.RouteNamespaceBindings) {
      existing.UseRouteNamespaceBinding(binding.Key, binding.Value);
    }
    foreach (var declaration in incoming.PriorityDeclarations) {
      existing.UsePriorityDeclaration(declaration.Key, declaration.Value);
    }
    foreach (var threshold in incoming.PayloadSizeWarningThresholdBytesByTag) {
      existing.SetPayloadSizeWarningThreshold(threshold.Key, threshold.Value);
    }
    foreach (var threshold in incoming.PayloadSizeErrorThresholdBytesByTag) {
      existing.SetPayloadSizeErrorThreshold(threshold.Key, threshold.Value);
    }
  }

  /// <summary>
  /// Configures TracingOptions with programmatic defaults.
  /// </summary>
  private static void _configureTracingOptions(IServiceCollection services, WhizbangCoreOptions coreOptions) {
    services.AddOptions<TracingOptions>()
      .Configure(tracingOptions => {
        tracingOptions.Verbosity = coreOptions.Tracing.Verbosity;
        tracingOptions.Components = coreOptions.Tracing.Components;
        tracingOptions.EnableOpenTelemetry = coreOptions.Tracing.EnableOpenTelemetry;
        tracingOptions.EnableStructuredLogging = coreOptions.Tracing.EnableStructuredLogging;

        foreach (var kvp in coreOptions.Tracing.TracedHandlers) {
          tracingOptions.TracedHandlers[kvp.Key] = kvp.Value;
        }

        foreach (var kvp in coreOptions.Tracing.TracedMessages) {
          tracingOptions.TracedMessages[kvp.Key] = kvp.Value;
        }
      });
  }

  /// <summary>
  /// Registers tag hooks with DI.
  /// </summary>
  private static void _registerTagHooks(IServiceCollection services, WhizbangCoreOptions coreOptions) {
    foreach (var registration in coreOptions.Tags.HookRegistrations) {
      services.TryAddScoped(registration.HookType);
    }
  }

  /// <summary>
  /// Registers core infrastructure services.
  /// </summary>
  private static void _registerCoreServices(IServiceCollection services) {
    services.AddSingleton<ITimeProvider, SystemTimeProvider>();
    // No ITraceStore by default (#1601): a host opts in with AddWhizbangInMemoryTraceStore or its own store,
    // and with none the dispatcher does no trace work
    services.AddSingleton<Policies.IPolicyEngine, Policies.PolicyEngine>();
    services.TryAddScoped<Messaging.ILifecycleContextAccessor, Messaging.AsyncLocalLifecycleContextAccessor>();
    services.TryAddSingleton<ILifecycleCoordinator, LifecycleCoordinator>();

    // Deferred outbox channel for events published outside transaction context
    // Events queued here are drained by the work coordinator in the next lifecycle loop

    // Inbox channel for routing claimed inbox work to the publisher worker

    services.TryAddWhizbangDefaults();

    // Shared completion counter. The claim loop sizes its outstanding budget from this; the
    // dispatch and publish workers feed it. Registered unconditionally because a MISSING meter
    // silently disables the bound rather than failing loudly — see ClaimWorker, which declines to
    // engage the budget at all without measurement rather than throttle on a rate it cannot read.
    services.TryAddSingleton<Workers.WorkCompletionMeter>();

    // Shared re-claim churn seam. The claim loop sizes its window from re-claim churn, but on the
    // stream-id path the claim returns stream ids and never sees a row's attempt count — only the
    // inbox drain, which fetches the rows, does. Without this seam the window observes zero churn
    // for the life of the process and never adapts: a deployment using stream parallelism logged
    // not one window resize while rows in the same inboxes reached attempt twenty-one.
    //
    // Registered unconditionally and consumed as OPTIONAL by both workers, so a host that
    // constructs them directly still starts — it simply falls back to the unmeasured behavior
    // rather than failing.
    services.TryAddSingleton<Workers.ClaimChurnFeedback>();

    // Housekeeping arbitration. The heavy maintenance sweep runs on a fixed timer and takes locks
    // the completion path also needs, so a sweep landing mid-drain queues every worker's commit
    // behind it — throughput collapses until it finishes, then recovers in a burst. This gates the
    // sweep on SERVICE-wide settledness and keeps it from overlapping integrity work.
    //
    // Registered unconditionally and consumed as OPTIONAL, so a host that constructs the worker
    // directly still starts — it simply keeps the ungated behavior it has today.
    Workers.WorkerPipelineExtensions.AddHousekeepingCoordinatorCore(services);

    // Register IWorkFlusher - resolves to the same strategy instance for manual flush support
    // IWorkCoordinatorStrategy is registered later by the storage provider (EFCore/Dapper),
    // but the factory lambda resolves at runtime so ordering is fine.
    services.TryAddScoped<Messaging.IWorkFlusher>(sp =>
      (Messaging.IWorkFlusher)sp.GetRequiredService<Messaging.IWorkCoordinatorStrategy>());

    services.AddSingleton<Messaging.ILifecycleMessageDeserializer>(sp => {
      var jsonOptions = sp.GetService<System.Text.Json.JsonSerializerOptions>();
      return new Messaging.JsonLifecycleMessageDeserializer(jsonOptions, sp.GetService<DataProtection.ProtectedPayloadLeases>());
    });

    services.AddSingleton<Messaging.IEnvelopeSerializer>(sp => {
      var jsonOptions = sp.GetService<System.Text.Json.JsonSerializerOptions>();
      return new Messaging.EnvelopeSerializer(jsonOptions, sp.GetService<DataProtection.ProtectedPayloadLeases>());
    });

    services.TryAddSingleton<IServiceInstanceProvider>(sp => {
      var configuration = sp.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
      return new ServiceInstanceProvider(configuration);
    });

    // #2027: the application version every instance records beside its library version.
    Versioning.ApplicationVersionRegistration.TryAddWhizbangApplicationVersion(services);

    services.AddWhizbangMessageSecurity();

    // The event mint (topology arc phase 4): the composite splitter + the family facade.
    // Turnkey in the core pipeline — never a per-assembly generated registration, which
    // multi-assembly hosts can strip (the silent worker-never-starts signature). TryAdd keeps
    // repeat AddWhizbang() calls idempotent and lets a host substitute its own families first.
    services.TryAddSingleton<Minting.ICompositeFactory, Minting.CompositeFactory>();
    services.TryAddSingleton<Minting.ICollectiveMint, Minting.CollectiveMint>();
    // The checkpoint family reads the control-class options for its TTL derivation (phase 9) —
    // register them here too so `AddWhizbang()` alone still yields a mint that derives correctly.
    services.AddOptions<Routing.ControlClassOptions>();
    services.TryAddSingleton<Minting.ICheckpointMint, Minting.CheckpointMint>();
    services.TryAddSingleton<Minting.IEventMint, Minting.EventMint>();

    // Register lens infrastructure
    services.TryAddSingleton<LensOptions>();
    // The real emitter wherever an event store is registered, decided at first resolution so a driver
    // registering its store after this call still counts; the null emitter where none is (#1621).
    // TryAdd, so a host's own emitter registered first wins.
    SystemEvents.DefaultSystemEventEmitter.TryAdd(services);
    services.TryAddScoped<IScopedLensFactory, ScopedLensFactory>();

    // Register observability metrics (near-zero cost when no OTEL exporter is attached)
    services.TryAddSingleton<WhizbangMetrics>();
    services.TryAddSingleton<WorkCoordinatorMetrics>();
    services.TryAddSingleton<DispatcherMetrics>();
    services.TryAddSingleton<TransportMetrics>();
    services.TryAddSingleton<PerspectiveMetrics>();
    services.TryAddSingleton<LifecycleMetrics>();
    services.TryAddSingleton<InboxMetrics>();
    services.TryAddSingleton<LifecycleCoordinatorMetrics>();
    // Liveness (heartbeat watchdog beats, death announcements and retractions) and probe cadence
    // (idle footprint per periodic worker): both passive, every series present at zero.
    services.TryAddSingleton<InstanceLivenessMetrics>();
    services.TryAddSingleton<CompositeMetrics>();
    // #2528: the time-ordering check every event and message id entry point runs, with the configured severity and
    // the counters for what it accepts below Error.
    services.TryAddSingleton<GuidOrderingMetrics>();
    services.TryAddSingleton(static sp => new Whizbang.Core.Validation.GuidOrderingValidator(
      sp.GetService<Microsoft.Extensions.Options.IOptions<Whizbang.Core.Configuration.WhizbangOptions>>()?.Value
        ?? new Whizbang.Core.Configuration.WhizbangOptions(),
      sp.GetService<Microsoft.Extensions.Logging.ILogger<Whizbang.Core.Validation.GuidOrderingValidator>>()
        ?? (Microsoft.Extensions.Logging.ILogger)Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
      sp.GetService<GuidOrderingMetrics>()));
    services.AddWhizbangPriority();
    services.TryAddSingleton<ProbeCadenceMetrics>();
    // Turn-key: registered here so a governor's decisions and the evidence behind them reach
    // OpenTelemetry with no consumer wiring. A component that silently changes concurrency and
    // cannot be observed doing it is undebuggable in production, so the observable path must be
    // the DEFAULT rather than something a host remembers to opt into.
    services.TryAddSingleton<GovernorMetrics>();
    services.TryAddSingleton<EventCategoryMetrics>();
    services.TryAddSingleton<TypeRegistryMetrics>();
    // #2250: the ephemeral blocker report's gauge, and the once-per-process startup summary it remembers.
    services.TryAddSingleton<EphemeralBlockerMetrics>();

    // Cross-worker dedup: prevents same message+stage from firing twice
    services.TryAddSingleton<Messaging.LifecycleStageTracker>();

    // Register IPerspectiveRebuilder so callers (PerspectiveMigrationWorker, the
    // RebuildPerspectiveCommand receptor) can resolve it. The rebuilder itself only depends
    // on IServiceScopeFactory + ILogger — Core-level services — so registration lives here.
    // Cursor persistence is routed through IPerspectiveCheckpointCompleter, which is
    // registered by the storage driver extension (.WithDriver.Postgres or AddWhizbangPostgres).
    services.TryAddSingleton<Perspectives.IPerspectiveRebuilder, Perspectives.PerspectiveRebuilder>();
    // The operator's repair for events lost in transport: ask an origin to republish named streams (#1028).
    services.TryAddSingleton<Messaging.IStreamRedeliveryRequester, Messaging.StreamRedeliveryRequester>();
  }

  /// <summary>
  /// Registers perspective synchronization services.
  /// </summary>
  private static void _registerPerspectiveSyncServices(IServiceCollection services) {
    // Built from the bound options (Whizbang:DebuggerAwareClock, #1014); defaults when nothing binds them.
    services.TryAddSingleton<IDebuggerAwareClock>(sp =>
      new DebuggerAwareClock(
        sp.GetRequiredService<IOptions<DebuggerAwareClockOptions>>().Value,
        sp.GetService<Microsoft.Extensions.Logging.ILogger<DebuggerAwareClock>>()));
    services.TryAddSingleton<ITracer, Tracer>();
    services.TryAddSingleton<IPerspectiveSyncSignaler, LocalSyncSignaler>();

    services.TryAddScoped<IScopedEventTracker>(_ => {
      var tracker = new ScopedEventTracker();
      ScopedEventTrackerAccessor.CurrentTracker = tracker;
      return tracker;
    });

    services.TryAddScoped<IPerspectiveSyncAwaiter, PerspectiveSyncAwaiter>();
    services.TryAddSingleton<ISyncEventTracker, SyncEventTracker>();
    services.TryAddSingleton<IEventCompletionAwaiter, EventCompletionAwaiter>();
    services.TryAddSingleton<ITrackedEventTypeRegistry, TrackedEventTypeRegistry>();
    // Temporal engine (F2): the home-grown recurrence next-fire factory. TryAdd so a developer's
    // own IRecurrenceRuleFactory (the override hook — e.g. a different cron parser) takes precedence.
    services.TryAddSingleton<Temporal.IRecurrenceRuleFactory, Temporal.DefaultRecurrenceRuleFactory>();
  }

  /// <summary>
  /// PostConfigure implementation for TracingOptions that binds from IConfiguration.
  /// Extracted to reduce cognitive complexity of AddWhizbang.
  /// </summary>
  private sealed class TracingOptionsPostConfigure(IConfiguration config) : IPostConfigureOptions<TracingOptions> {
    private readonly IConfiguration _config = config;

    /// <inheritdoc/>
    public void PostConfigure(string? name, TracingOptions options) {
      // No null guard: AddWhizbang registers an empty configuration root before this
      // (ConfigurationDefaults.TryAddEmptyConfiguration), so a host that supplies none still
      // resolves one and every Whizbang:* key simply reads as absent.
      var section = _config.GetSection("Whizbang:Tracing");
      if (!section.Exists()) {
        return;
      }

      _bindVerbosity(section, options);
      _bindComponents(section, options);
      _bindBooleans(section, options);
      _bindTracedHandlers(section, options);
      _bindTracedMessages(section, options);
    }

    private static void _bindVerbosity(IConfigurationSection section, TracingOptions options) {
      var value = section["Verbosity"];
      if (!string.IsNullOrEmpty(value) &&
          Enum.TryParse<TraceVerbosity>(value, ignoreCase: true, out var verbosity)) {
        options.Verbosity = verbosity;
      }
    }

    private static void _bindComponents(IConfigurationSection section, TracingOptions options) {
      var value = section["Components"];
      if (!string.IsNullOrEmpty(value) &&
          Enum.TryParse<TraceComponents>(value, ignoreCase: true, out var components)) {
        options.Components = components;
      }
    }

    private static void _bindBooleans(IConfigurationSection section, TracingOptions options) {
      var enableOtelValue = section["EnableOpenTelemetry"];
      if (!string.IsNullOrEmpty(enableOtelValue) && bool.TryParse(enableOtelValue, out var enableOtel)) {
        options.EnableOpenTelemetry = enableOtel;
      }

      var enableLoggingValue = section["EnableStructuredLogging"];
      if (!string.IsNullOrEmpty(enableLoggingValue) && bool.TryParse(enableLoggingValue, out var enableLogging)) {
        options.EnableStructuredLogging = enableLogging;
      }

      if (bool.TryParse(section["EnableWorkerBatchSpans"], out var workerBatchSpans)) {
        options.EnableWorkerBatchSpans = workerBatchSpans;
      }

      if (bool.TryParse(section["EnablePerspectiveEventSpans"], out var perspectiveEventSpans)) {
        options.EnablePerspectiveEventSpans = perspectiveEventSpans;
      }
    }

    private static void _bindTracedHandlers(IConfigurationSection section, TracingOptions options) {
      var handlersSection = section.GetSection("TracedHandlers");
      if (!handlersSection.Exists()) {
        return;
      }

      foreach (var child in handlersSection.GetChildren()) {
        if (!string.IsNullOrEmpty(child.Value) &&
            Enum.TryParse<TraceVerbosity>(child.Value, ignoreCase: true, out var handlerVerbosity)) {
          options.TracedHandlers[child.Key] = handlerVerbosity;
        }
      }
    }

    private static void _bindTracedMessages(IConfigurationSection section, TracingOptions options) {
      var messagesSection = section.GetSection("TracedMessages");
      if (!messagesSection.Exists()) {
        return;
      }

      foreach (var child in messagesSection.GetChildren()) {
        if (!string.IsNullOrEmpty(child.Value) &&
            Enum.TryParse<TraceVerbosity>(child.Value, ignoreCase: true, out var messageVerbosity)) {
          options.TracedMessages[child.Key] = messageVerbosity;
        }
      }
    }
  }

  /// <summary>
  /// Layer -1, innermost (#1738): the archive seam, when an archive store is registered. Reads from the start of a stream
  /// read archived events back through its gap, and an append under AutoRestore restores the stream and retries once.
  /// Innermost so the upcasters and every other decorator see archived events exactly as they see hot ones. A host with
  /// no archive store gets the driver's store as it was. The archive options are always there:
  /// <see cref="DecorateEventStoreWithSyncTracking"/> registers them with the factory that calls this.
  /// </summary>
  /// <docs>fundamentals/events/archive-store#read-through</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Archival/ArchiveReadThroughRegistrationTests.cs</tests>
  private static Messaging.IEventStore _withArchive(Messaging.IEventStore store, IServiceProvider sp) =>
    sp.GetService<Whizbang.Core.Archival.IArchiveStore>() is { } archive
      ? new Whizbang.Core.Archival.ArchiveAwareEventStoreDecorator(
          store, archive, sp.GetRequiredService<IOptions<Whizbang.Core.Archival.ArchiveOptions>>().Value.ReadThrough)
      : store;

  /// <summary>
  /// Decorates an existing <see cref="IEventStore"/> registration with Whizbang decorators.
  /// </summary>
  /// <param name="services">The service collection.</param>
  /// <returns>The service collection for chaining.</returns>
  /// <remarks>
  /// <para>
  /// This method uses the decorator pattern to wrap an existing IEventStore with:
  /// <list type="number">
  /// <item><see cref="Messaging.SyncTrackingEventStoreDecorator"/> - tracks events for sync, innermost, so it tracks
  /// the id of the envelope the store writes (#1465)</item>
  /// <item><see cref="Messaging.SecurityContextEventStoreDecorator"/> - turns a message into an envelope carrying the
  /// ambient security context</item>
  /// <item><see cref="Messaging.AppendAndWaitEventStoreDecorator"/> - enables AppendAndWaitAsync</item>
  /// </list>
  /// </para>
  /// <para>
  /// Call this method AFTER registering your IEventStore implementation.
  /// This is typically called automatically by the data provider (EF Core, Dapper).
  /// </para>
  /// </remarks>
  /// <tests>tests/Whizbang.Core.Tests/ServiceCollectionExtensionsTests.cs</tests>
  [SuppressMessage("Major Code Smell", "S3776:Cognitive Complexity of methods should not be too high", Justification = "Re-registers the event store behind three decorators, and a service descriptor can carry an implementation factory, an implementation type or an instance, at either of two lifetimes. The branches enumerate the descriptor shapes the container allows.")]
  public static IServiceCollection DecorateEventStoreWithSyncTracking(
      this IServiceCollection services) {
    // Find existing IEventStore registration
    var descriptor = services.FirstOrDefault(d => d.ServiceType == typeof(Messaging.IEventStore));
    if (descriptor == null) {
      // No IEventStore registered yet - skip decoration silently
      // This supports scenarios where decoration is called before the event store is registered
      return services;
    }

    // The decorators resolve the sync-tracking services and the envelope registry; a data provider
    // may decorate before AddWhizbang() has run, so the registrations are made here as well.
    services.TryAddWhizbangDefaults();
    _registerPerspectiveSyncServices(services);
    // #1738: Whizbang:Archive:ReadThrough, read by the archive seam below.
    Whizbang.Core.Archival.ArchiveOptionsBinder.AddWhizbangArchiveOptions(services);

    // Remove existing registration
    services.Remove(descriptor);

    // Re-register with the decorator wrapping the original
    // Use the same lifetime as the original registration (typically Scoped for EF Core)
    if (descriptor.Lifetime == ServiceLifetime.Scoped) {
      // Register the inner store factory
      if (descriptor.ImplementationFactory != null) {
        services.AddScoped<InnerEventStoreHolder>(sp =>
            new InnerEventStoreHolder(descriptor.ImplementationFactory(sp)));
      } else if (descriptor.ImplementationType != null) {
        // Thrown at registration, not deferred into the factory: the mistake is in the
        // composition, so it should surface where it was made rather than at first resolution.
        throw new InvalidOperationException(
                "IEventStore is registered by implementation type, which this framework cannot "
                + "construct without reflection. Register it with a factory instead: "
                + "services.AddScoped<IEventStore>(sp => new YourEventStore(...)). The decoration "
                + "path has to rebuild the inner store in order to wrap it, and a type-based "
                + "registration leaves it no reflection-free way to do so.");
      }

      // Register the decorator stack
      services.AddScoped<Messaging.IEventStore>(sp => {
        var holder = sp.GetRequiredService<InnerEventStoreHolder>();

        // Layer 0: Upcasting (innermost - transforms stored events to their current shape on
        // read, so every outer decorator and consumer sees upcasted events). Only wrapped when
        // upcasters are registered, so non-upcasting consumers pay nothing.
        var upcasterPipeline = sp.GetService<Messaging.EventUpcasterPipeline>();
        var archivedStore = _withArchive((Messaging.IEventStore)holder.Instance, sp);
        var innerStore = upcasterPipeline is { HasAny: true }
            ? new Messaging.UpcastingEventStoreDecorator(archivedStore, upcasterPipeline, sp.GetService<IStreamIdExtractor>())
            : archivedStore;

        // Layer 1: SyncTracking (tracks events for perspective sync). Inside SecurityContext, so it sees
        // the envelope SecurityContext builds for a message and tracks the id the store writes (#1465)
        var scopedTracker = sp.GetRequiredService<IScopedEventTracker>();
        var envelopeRegistry = sp.GetRequiredService<Observability.IEnvelopeRegistry>();
        var syncEventTracker = sp.GetRequiredService<ISyncEventTracker>();
        var typeRegistry = sp.GetRequiredService<ITrackedEventTypeRegistry>();
        var withSyncTracking = new Messaging.SyncTrackingEventStoreDecorator(
            innerStore,
            scopedTracker,
            envelopeRegistry,
            syncEventTracker,
            typeRegistry);

        // Layer 2: SecurityContext (turns a message into an envelope carrying the ambient security context)
        var withSecurityContext = new Messaging.SecurityContextEventStoreDecorator(withSyncTracking);

        // Layer 3: AppendAndWait (outermost - enables AppendAndWaitAsync)
        var syncAwaiter = sp.GetRequiredService<IPerspectiveSyncAwaiter>();
        var eventCompletionAwaiter = sp.GetRequiredService<IEventCompletionAwaiter>();
        return new Messaging.AppendAndWaitEventStoreDecorator(
            withSecurityContext,
            syncAwaiter,
            eventCompletionAwaiter,
            scopedTracker);
      });
    } else {
      // Singleton lifetime
      if (descriptor.ImplementationInstance != null) {
        services.AddSingleton(new InnerEventStoreHolder(descriptor.ImplementationInstance));
      } else if (descriptor.ImplementationFactory != null) {
        services.AddSingleton(sp => new InnerEventStoreHolder(descriptor.ImplementationFactory(sp)));
      } else if (descriptor.ImplementationType != null) {
        throw new InvalidOperationException(
                "IEventStore is registered by implementation type, which this framework cannot "
                + "construct without reflection. Register it with a factory instead: "
                + "services.AddScoped<IEventStore>(sp => new YourEventStore(...)). The decoration "
                + "path has to rebuild the inner store in order to wrap it, and a type-based "
                + "registration leaves it no reflection-free way to do so.");
      }

      // Register the decorator stack
      services.AddSingleton<Messaging.IEventStore>(sp => {
        var holder = sp.GetRequiredService<InnerEventStoreHolder>();

        // Layer 0: Upcasting (innermost - transforms stored events to their current shape on
        // read, so every outer decorator and consumer sees upcasted events). Only wrapped when
        // upcasters are registered, so non-upcasting consumers pay nothing.
        var upcasterPipeline = sp.GetService<Messaging.EventUpcasterPipeline>();
        var archivedStore = _withArchive((Messaging.IEventStore)holder.Instance, sp);
        var innerStore = upcasterPipeline is { HasAny: true }
            ? new Messaging.UpcastingEventStoreDecorator(archivedStore, upcasterPipeline, sp.GetService<IStreamIdExtractor>())
            : archivedStore;

        // Layer 1: SyncTracking (tracks events for perspective sync). Inside SecurityContext, so it sees
        // the envelope SecurityContext builds for a message and tracks the id the store writes (#1465)
        var syncEventTracker = sp.GetRequiredService<ISyncEventTracker>();
        var typeRegistry = sp.GetRequiredService<ITrackedEventTypeRegistry>();
        var withSyncTracking = new Messaging.SyncTrackingEventStoreDecorator(
            innerStore,
            tracker: NullScopedEventTracker.Instance, // a singleton store cannot hold a request-scoped tracker
            sp.GetRequiredService<Observability.IEnvelopeRegistry>(),
            syncEventTracker,
            typeRegistry);

        // Layer 2: SecurityContext (turns a message into an envelope carrying the ambient security context)
        var withSecurityContext = new Messaging.SecurityContextEventStoreDecorator(withSyncTracking);

        // Layer 3: AppendAndWait (outermost - enables AppendAndWaitAsync)
        var syncAwaiter = sp.GetRequiredService<IPerspectiveSyncAwaiter>();
        var eventCompletionAwaiter = sp.GetRequiredService<IEventCompletionAwaiter>();
        return new Messaging.AppendAndWaitEventStoreDecorator(
            withSecurityContext,
            syncAwaiter,
            eventCompletionAwaiter,
            scopedEventTracker: AmbientScopedEventTracker.Instance); // waits on the caller's ambient scope, when one exists
      });
    }

    return services;
  }

  /// <summary>
  /// Holder for the inner event store instance to enable decoration.
  /// </summary>
  private sealed class InnerEventStoreHolder(object instance) {
    public object Instance { get; } = instance;
  }

  /// <summary>
  /// Registers the priority hook chain and the framework's default producer and receive hooks
  /// (<see cref="Whizbang.Core.Priority.ContextPriorityProducerHook"/>, <see cref="Whizbang.Core.Priority.AcceptDeclaredPriorityReceiveHook"/>)
  /// with TryAddEnumerable, so a host's own hooks add to the chain and a repeated call is a no-op.
  /// </summary>
  /// <docs>fundamentals/messaging/message-priority#hooks</docs>
  public static IServiceCollection AddWhizbangPriority(this IServiceCollection services) {
    ArgumentNullException.ThrowIfNull(services);
    // The sugar hooks read the tag declarations and the classification rules; an empty instance of each is the
    // fallback so a host that never called AddWhizbang still resolves the chain.
    services.TryAddSingleton<TagOptions>();
    services.TryAddSingleton<Whizbang.Core.Priority.PriorityOptions>();
    services.TryAddEnumerable(ServiceDescriptor.Singleton<Whizbang.Core.Priority.IPriorityProducerHook, Whizbang.Core.Priority.TagDeclaredPriorityProducerHook>());
    services.TryAddEnumerable(ServiceDescriptor.Singleton<Whizbang.Core.Priority.IPriorityReceiveHook, Whizbang.Core.Priority.PriorityClassificationReceiveHook>());
    services.TryAddEnumerable(ServiceDescriptor.Singleton<Whizbang.Core.Priority.IPriorityProducerHook, Whizbang.Core.Priority.ContextPriorityProducerHook>());
    services.TryAddEnumerable(ServiceDescriptor.Singleton<Whizbang.Core.Priority.IPriorityReceiveHook, Whizbang.Core.Priority.AcceptDeclaredPriorityReceiveHook>());
    services.TryAddSingleton<Whizbang.Core.Priority.PriorityHookChain>();
    return services;
  }
}

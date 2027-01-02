// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.Diagnostics;
using Whizbang.Core.Health;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Resilience;
using Whizbang.Core.RunControl;
using Whizbang.Core.Security;
using Whizbang.Core.Startup;
using Whizbang.Core.SystemEvents;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Configuration;

/// <summary>
/// Binds the process-wide options classes from configuration (#1014), so an operator can change them
/// at deploy time without a code change.
/// </summary>
/// <remarks>
/// <para>Every binding names its concrete type at the call site. The configuration binder source
/// generator intercepts <see cref="ConfigurationBinder.Bind(IConfiguration, object?)"/> only when it
/// can see the type there; a generic helper taking <c>TOptions</c> falls back to the reflection
/// overload, which is an AOT break (IL3050). The repetition is deliberate.</para>
/// <para>Precedence is the one the rest of the framework uses. A key that is present overrides the
/// value code set; a key that is absent leaves the code value (or the class default) alone. For the
/// <c>IOptions&lt;T&gt;</c> classes the binding runs where the worker pipeline registers it, so a
/// <c>services.Configure&lt;T&gt;</c> call made after <c>AddWhizbang()</c> still has the last word.</para>
/// </remarks>
/// <docs>operations/configuration/configuration-reference</docs>
/// <tests>tests/Whizbang.Core.Tests/Configuration/ProcessWideOptionsBindingTests.cs</tests>
internal static class ProcessWideOptionsBinding {

  /// <summary>An empty configuration, bound when the host registered no <see cref="IConfiguration"/>.</summary>
  private static readonly IConfiguration _empty = new ConfigurationBuilder().Build();

  /// <summary>
  /// The named section of the host's configuration, or an empty one when the host registered none,
  /// so binding degrades to the code defaults instead of failing to resolve.
  /// </summary>
  internal static IConfiguration Section(IServiceProvider services, string key)
    => services.GetService<IConfiguration>()?.GetSection(key) ?? _empty;

  /// <summary>
  /// Registers the <c>IOptions&lt;T&gt;</c> bindings for the process-wide classes the worker pipeline
  /// consumes. A repeat call binds the same keys again, which is harmless: none of these classes
  /// carries a collection the binder would append to.
  /// </summary>
  internal static void AddProcessWideOptionsBinding(IServiceCollection services) {
    services.AddOptions<SystemEventOptions>();
    services.AddSingleton<IConfigureOptions<SystemEventOptions>>(sp =>
      new ConfigureOptions<SystemEventOptions>(options => BindSystemEvents(sp, options)));

    services.AddOptions<RedeliveryPumpOptions>();
    services.AddSingleton<IConfigureOptions<RedeliveryPumpOptions>>(sp =>
      new ConfigureOptions<RedeliveryPumpOptions>(options => {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
        Section(sp, "Whizbang:Redelivery").Bind(options);
#pragma warning restore IL2026
      }));
    // The re-delivery receptor resolves the plain instance; hand it the bound one.
    services.TryAddSingleton(sp => sp.GetRequiredService<IOptions<RedeliveryPumpOptions>>().Value);

    services.AddOptions<ThrottleRetryOptions>();
    services.AddSingleton<IConfigureOptions<ThrottleRetryOptions>>(sp =>
      new ConfigureOptions<ThrottleRetryOptions>(options => {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
        Section(sp, "Whizbang:ThrottleRetry").Bind(options);
#pragma warning restore IL2026
      }));

    services.AddOptions<StreamRateLimiterOptions>();
    services.AddSingleton<IConfigureOptions<StreamRateLimiterOptions>>(sp =>
      new ConfigureOptions<StreamRateLimiterOptions>(options => {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
        Section(sp, "Whizbang:StreamRateLimiter").Bind(options);
#pragma warning restore IL2026
      }));
    // The limiter is keyed by stream, so one per process is the meaningful shape; an application
    // that injects it gets the bound settings. One constructed by hand uses what it is given.
    services.TryAddSingleton(sp => new StreamRateLimiter(
      sp.GetRequiredService<IOptions<StreamRateLimiterOptions>>().Value,
      sp.GetRequiredService<ILogger<StreamRateLimiter>>()));

    services.AddOptions<DebuggerAwareClockOptions>();
    services.AddSingleton<IConfigureOptions<DebuggerAwareClockOptions>>(sp =>
      new ConfigureOptions<DebuggerAwareClockOptions>(options => {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
        Section(sp, "Whizbang:DebuggerAwareClock").Bind(options);
#pragma warning restore IL2026
      }));

    services.AddOptions<StandbyWatcherOptions>();
    services.AddSingleton<IConfigureOptions<StandbyWatcherOptions>>(sp =>
      new ConfigureOptions<StandbyWatcherOptions>(options => {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
        Section(sp, "Whizbang:StandbyWatcher").Bind(options);
#pragma warning restore IL2026
      }));
    // The watcher and the handshake take the plain instance. TryAdd keeps a host's own registration.
    services.TryAddSingleton(sp => sp.GetRequiredService<IOptions<StandbyWatcherOptions>>().Value);

    services.AddOptions<PerspectiveSnapshotOptions>();
    services.AddSingleton<IConfigureOptions<PerspectiveSnapshotOptions>>(sp =>
      new ConfigureOptions<PerspectiveSnapshotOptions>(options => {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
        Section(sp, "Whizbang:Perspectives:Snapshots").Bind(options);
#pragma warning restore IL2026
      }));

    services.AddOptions<PerspectiveRewindOptions>();
    services.AddSingleton<IConfigureOptions<PerspectiveRewindOptions>>(sp =>
      new ConfigureOptions<PerspectiveRewindOptions>(options => {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
        Section(sp, "Whizbang:Perspectives:Rewind").Bind(options);
#pragma warning restore IL2026
      }));

    services.AddOptions<PerspectiveSoftDeleteOptions>();
    services.AddSingleton<IConfigureOptions<PerspectiveSoftDeleteOptions>>(sp =>
      new ConfigureOptions<PerspectiveSoftDeleteOptions>(options => {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
        Section(sp, "Whizbang:Perspectives:SoftDelete").Bind(options);
#pragma warning restore IL2026
      }));

    services.AddOptions<PerspectiveRebuildOptions>();
    services.AddSingleton<IConfigureOptions<PerspectiveRebuildOptions>>(sp =>
      new ConfigureOptions<PerspectiveRebuildOptions>(options => {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
        Section(sp, "Whizbang:Perspectives:Rebuild").Bind(options);
#pragma warning restore IL2026
      }));

    services.AddOptions<PerspectiveStreamLockOptions>();
    services.AddSingleton<IConfigureOptions<PerspectiveStreamLockOptions>>(sp =>
      new ConfigureOptions<PerspectiveStreamLockOptions>(options => {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
        Section(sp, "Whizbang:Perspectives:StreamLock").Bind(options);
#pragma warning restore IL2026
      }));

    services.AddOptions<PerspectiveStreamAffinityOptions>();
    services.AddSingleton<IConfigureOptions<PerspectiveStreamAffinityOptions>>(sp =>
      new ConfigureOptions<PerspectiveStreamAffinityOptions>(options => {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
        Section(sp, "Whizbang:Workers:PerspectiveAffinity").Bind(options);
#pragma warning restore IL2026
      }));

    AddDeadLetterLogging(services);
    AddDatabaseFailureEscalation(services);
    AddEventStoreMetadata(services);
    AddRetiredEventTypes(services);

    // #3028 addendum A.3: the consumer's collective defaults, layer 2. A key present in Whizbang:Collectives overrides what
    // code set before AddWhizbang(); a Configure<CollectiveDefaults> after it has the last word. Enums bind by name.
    // Validated when the host starts, so a bad Whizbang:Collectives fails fast rather than at the first collective apply.
    services.AddOptions<CollectiveDefaults>().ValidateOnStart();
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<CollectiveDefaults>, CollectiveDefaultsValidator>());
    services.AddSingleton<IConfigureOptions<CollectiveDefaults>>(sp =>
      new ConfigureOptions<CollectiveDefaults>(options => {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
        Section(sp, CollectiveDefaults.SECTION).Bind(options);
#pragma warning restore IL2026
      }));

    services.AddOptions<SupersedingOptions>();
    services.AddSingleton<IConfigureOptions<SupersedingOptions>>(sp =>
      new ConfigureOptions<SupersedingOptions>(options => {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
        Section(sp, SupersedingOptions.SECTION).Bind(options);
#pragma warning restore IL2026
      }));

    AddSupersedingLayouts(services);

    // The IOptions<WhizbangCoreOptions> view (read by the EF Core lens queries and work coordinator)
    // is a separate object from the singleton AddWhizbang registers; both read the same section.
    services.AddOptions<WhizbangCoreOptions>();
    services.AddSingleton<IConfigureOptions<WhizbangCoreOptions>>(sp =>
      new ConfigureOptions<WhizbangCoreOptions>(options => BindCore(sp, options)));
  }

  /// <summary>
  /// Registers <see cref="DeadLetterLoggingOptions"/>, bound from <c>Whizbang:DeadLetterLogging</c> and validated when
  /// the host starts (#1901). Idempotent: the worker pipeline and the transport consumer both call it, since a host can
  /// register the consumer without the pipeline, and each dead-letter path reads the same bound value.
  /// </summary>
  /// <docs>operations/configuration/configuration-reference#dead-letter-logging</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/DeadLetterLoggingOptionsTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/DeadLetterLoggingWiringTests.cs</tests>
  internal static void AddDeadLetterLogging(IServiceCollection services) {
    services.AddOptions<DeadLetterLoggingOptions>().ValidateOnStart();
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<DeadLetterLoggingOptions>, DeadLetterLoggingOptionsValidator>());
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfigureOptions<DeadLetterLoggingOptions>, DeadLetterLoggingBinding>());
    // The dead-letter paths take the bound, validated instance itself, not IOptions<T>: an optional interface
    // parameter is what WHIZ501 reports, and the plain instance resolves here for every type-activated worker.
    services.TryAddSingleton(sp => sp.GetRequiredService<IOptions<DeadLetterLoggingOptions>>().Value);
  }

  /// <summary>
  /// Registers <see cref="EventStoreMetadataOptions"/>, bound from <c>Whizbang:EventStore:Metadata</c> and validated when
  /// the host starts (#1725). Idempotent: the binding and the validator are each registered once however often this
  /// runs, so <see cref="EventStoreMetadataOptions.FullFor"/>, a list the binder appends to, is bound once.
  /// </summary>
  /// <docs>data/event-store#stored-metadata</docs>
  /// <tests>tests/Whizbang.Core.Tests/Configuration/ProcessWideOptionsBindingTests.cs:EventStoreMetadata_BindsFromItsSectionAsync</tests>
  /// <tests>tests/Whizbang.Core.Tests/Configuration/ProcessWideOptionsBindingTests.cs:EventStoreMetadata_RegisteredTwice_BindsTheListOnceAsync</tests>
  internal static void AddEventStoreMetadata(IServiceCollection services) {
    services.AddOptions<EventStoreMetadataOptions>().ValidateOnStart();
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<EventStoreMetadataOptions>, EventStoreMetadataOptionsValidator>());
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfigureOptions<EventStoreMetadataOptions>, EventStoreMetadataBinding>());
  }

  /// <summary>
  /// Registers <see cref="RetiredEventTypesOptions"/>, bound from <c>Whizbang:EventStore:RetiredTypes</c> and validated
  /// when the host starts (#2329). Idempotent: the binding and the validator are each registered once however often this
  /// runs, so <see cref="RetiredEventTypesOptions.Names"/>, a list the binder appends to, is bound once.
  /// </summary>
  /// <docs>fundamentals/events/retired-event-types#declaring-a-retired-type</docs>
  /// <tests>tests/Whizbang.Core.Tests/Configuration/ProcessWideOptionsBindingTests.cs:RetiredEventTypes_BindFromTheirSection_AndValidateAtStartupAsync</tests>
  internal static void AddRetiredEventTypes(IServiceCollection services) {
    services.AddOptions<RetiredEventTypesOptions>().ValidateOnStart();
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<RetiredEventTypesOptions>, RetiredEventTypesOptionsValidator>());
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfigureOptions<RetiredEventTypesOptions>, RetiredEventTypesBinding>());
  }

  /// <summary>
  /// Registers <see cref="SupersedingLayoutOptions"/>, bound from <c>Whizbang:EventStore:Superseding</c> and validated when
  /// the host starts (#2435), the layouts resolved from it (<see cref="Lifecycle.SupersedeLayouts"/>) and the startup
  /// report that names them. Idempotent: the binding, the validator and the report are each registered once however often
  /// this runs, so <see cref="SupersedingLayoutOptions.Types"/>, a dictionary the binder adds to, is bound once.
  /// </summary>
  /// <docs>fundamentals/events/superseding-events#layouts</docs>
  /// <tests>tests/Whizbang.Core.Tests/Configuration/ProcessWideOptionsBindingTests.cs:SupersedingLayouts_BindPerType_AndALayoutThatIsNotBuiltStopsTheHostNamingTheSettingAsync</tests>
  internal static void AddSupersedingLayouts(IServiceCollection services) {
    services.AddOptions<SupersedingLayoutOptions>().ValidateOnStart();
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<SupersedingLayoutOptions>, Lifecycle.SupersedingLayoutOptionsValidator>());
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfigureOptions<SupersedingLayoutOptions>, SupersedingLayoutBinding>());
    services.TryAddSingleton(sp => Lifecycle.SupersedeLayouts.Resolve(sp.GetRequiredService<IOptions<SupersedingLayoutOptions>>().Value));
    services.TryAddEnumerable(ServiceDescriptor.Singleton<Microsoft.Extensions.Hosting.IHostedService, Lifecycle.SupersedeLayoutStartupReport>(
      sp => new Lifecycle.SupersedeLayoutStartupReport(sp)));
  }

  /// <summary>Applies <c>Whizbang:EventStore:Superseding</c> to <see cref="SupersedingLayoutOptions"/>.</summary>
  /// <param name="services">The provider the host's configuration is read from.</param>
  private sealed class SupersedingLayoutBinding(IServiceProvider services) : IConfigureOptions<SupersedingLayoutOptions> {
    public void Configure(SupersedingLayoutOptions options) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
      Section(services, SupersedingLayoutOptions.SECTION).Bind(options);
#pragma warning restore IL2026
    }
  }

  /// <summary>Applies <c>Whizbang:EventStore:RetiredTypes</c> to <see cref="RetiredEventTypesOptions"/>.</summary>
  /// <param name="services">The provider the host's configuration is read from.</param>
  private sealed class RetiredEventTypesBinding(IServiceProvider services) : IConfigureOptions<RetiredEventTypesOptions> {
    public void Configure(RetiredEventTypesOptions options) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
      Section(services, RetiredEventTypesOptions.SECTION).Bind(options);
#pragma warning restore IL2026
    }
  }

  /// <summary>Applies <c>Whizbang:EventStore:Metadata</c> to <see cref="EventStoreMetadataOptions"/>.</summary>
  /// <param name="services">The provider the host's configuration is read from.</param>
  private sealed class EventStoreMetadataBinding(IServiceProvider services) : IConfigureOptions<EventStoreMetadataOptions> {
    public void Configure(EventStoreMetadataOptions options) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
      Section(services, "Whizbang:EventStore:Metadata").Bind(options);
#pragma warning restore IL2026
    }
  }

  /// <summary>Applies <c>Whizbang:DeadLetterLogging</c> to <see cref="DeadLetterLoggingOptions"/>.</summary>
  /// <param name="services">The provider the host's configuration is read from.</param>
  private sealed class DeadLetterLoggingBinding(IServiceProvider services) : IConfigureOptions<DeadLetterLoggingOptions> {
    public void Configure(DeadLetterLoggingOptions options) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
      Section(services, DeadLetterLoggingOptions.SECTION).Bind(options);
#pragma warning restore IL2026
    }
  }

  /// <summary>
  /// Registers <see cref="DatabaseFailureEscalationOptions"/>, bound from <c>Whizbang:DatabaseFailureEscalation</c> and
  /// validated when the host starts (#1986). Idempotent, and the plain bound instance is registered too, so every
  /// type-activated worker loop that reports a transient database failure takes the configured threshold.
  /// </summary>
  /// <docs>fundamentals/workers/transient-database-failures#when-the-database-keeps-failing</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/DatabaseFailureEscalationOptionsTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/DatabaseFailureEscalationWiringTests.cs</tests>
  internal static void AddDatabaseFailureEscalation(IServiceCollection services) {
    services.AddOptions<DatabaseFailureEscalationOptions>().ValidateOnStart();
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<DatabaseFailureEscalationOptions>, DatabaseFailureEscalationOptionsValidator>());
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfigureOptions<DatabaseFailureEscalationOptions>, DatabaseFailureEscalationBinding>());
    // The workers take the bound, validated instance itself, not IOptions<T>: an optional interface parameter is what
    // WHIZ501 reports, and the plain instance resolves here for every type-activated worker.
    services.TryAddSingleton(sp => sp.GetRequiredService<IOptions<DatabaseFailureEscalationOptions>>().Value);
  }

  /// <summary>
  /// Registers the instance's shared <see cref="IDatabaseAvailability"/> and its <see cref="DatabaseAvailabilityOptions"/>,
  /// bound from <c>Whizbang:DatabaseAvailability</c> and validated when first read (#2915). Idempotent; a host's own
  /// state is left in place.
  /// </summary>
  /// <docs>fundamentals/workers/transient-database-failures#database-unavailable</docs>
  /// <tests>tests/Whizbang.Core.Tests/Notifications/DatabaseAvailabilityWiringTests.cs</tests>
  internal static void AddDatabaseAvailability(IServiceCollection services) {
    services.AddOptions<DatabaseAvailabilityOptions>();
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<DatabaseAvailabilityOptions>, DatabaseAvailabilityOptionsValidator>());
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfigureOptions<DatabaseAvailabilityOptions>, DatabaseAvailabilityBinding>());
    services.TryAddSingleton<IDatabaseAvailability>(sp => new DatabaseAvailability(
      sp.GetRequiredService<IOptions<DatabaseAvailabilityOptions>>().Value, sp.GetService<TimeProvider>() ?? TimeProvider.System));
  }

  /// <summary>Applies <c>Whizbang:DatabaseAvailability</c> to <see cref="DatabaseAvailabilityOptions"/>.</summary>
  /// <param name="services">The provider the host's configuration is read from.</param>
  private sealed class DatabaseAvailabilityBinding(IServiceProvider services) : IConfigureOptions<DatabaseAvailabilityOptions> {
    public void Configure(DatabaseAvailabilityOptions options) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
      Section(services, DatabaseAvailabilityOptions.SECTION).Bind(options);
#pragma warning restore IL2026
    }
  }

  /// <summary>Applies <c>Whizbang:DatabaseFailureEscalation</c> to <see cref="DatabaseFailureEscalationOptions"/>.</summary>
  /// <param name="services">The provider the host's configuration is read from.</param>
  private sealed class DatabaseFailureEscalationBinding(IServiceProvider services) : IConfigureOptions<DatabaseFailureEscalationOptions> {
    public void Configure(DatabaseFailureEscalationOptions options) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
      Section(services, DatabaseFailureEscalationOptions.SECTION).Bind(options);
#pragma warning restore IL2026
    }
  }

  /// <summary>Applies <c>Whizbang:SystemEvents</c> to <paramref name="options"/>.</summary>
  internal static void BindSystemEvents(IServiceProvider services, SystemEventOptions options) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
    Section(services, "Whizbang:SystemEvents").Bind(options);
#pragma warning restore IL2026
  }

  /// <summary>Applies <c>Whizbang:MessageSecurity</c> to <paramref name="options"/>.</summary>
  internal static MessageSecurityOptions BindMessageSecurity(IServiceProvider services, MessageSecurityOptions options) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
    Section(services, "Whizbang:MessageSecurity").Bind(options);
#pragma warning restore IL2026
    return options;
  }

  /// <summary>Applies <c>Whizbang:Lifecycle</c> to <paramref name="options"/>.</summary>
  internal static WhizbangLifecycleOptions BindLifecycle(IServiceProvider services, WhizbangLifecycleOptions options) {
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
    Section(services, "Whizbang:Lifecycle").Bind(options);
#pragma warning restore IL2026
    return options;
  }

  /// <summary>
  /// Applies <c>Whizbang:Health</c> to <paramref name="options"/>. A policy is named rather than
  /// bound (<see cref="HealthPolicy"/> is a mapping, not a settings bag): <c>Lenient</c> or
  /// <c>Strict</c>, for the default and per component.
  /// </summary>
  internal static WhizbangHealthOptions BindHealth(IServiceProvider services, WhizbangHealthOptions options) {
    var section = new HealthConfigurationSection();
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
    Section(services, "Whizbang:Health").Bind(section);
#pragma warning restore IL2026
    if (section.Default is { } defaultPolicy) {
      options.Default = _healthPolicy(defaultPolicy, "Whizbang:Health:Default");
    }
    if (section.SourceTimeout is { } timeout) {
      options.SourceTimeout = timeout;
    }
    if (section.FaultAfter is { } faultAfter) {
      options.FaultAfter = faultAfter;
    }
    foreach (var (component, policy) in section.Components) {
      options.Components[component] = _healthPolicy(policy, $"Whizbang:Health:Components:{component}");
    }
    return options;
  }

  private static HealthPolicy _healthPolicy(string name, string key) {
    if (string.Equals(name, "Lenient", StringComparison.OrdinalIgnoreCase)) {
      return HealthPolicy.Lenient;
    }
    if (string.Equals(name, "Strict", StringComparison.OrdinalIgnoreCase)) {
      return HealthPolicy.Strict;
    }
    throw new InvalidOperationException(
      $"{key} is '{name}', which is not a health policy. Use Lenient or Strict.");
  }

  /// <summary>
  /// Applies <c>Whizbang:Core</c> and <c>Whizbang:ShowBanner</c> to <paramref name="options"/>. Only
  /// the keys read at run time bind; the ones read while services are being registered
  /// (<see cref="WhizbangCoreOptions.AutoRegisterAspNetHosting"/>,
  /// <see cref="WhizbangCoreOptions.ValidateRegistrations"/>, <see cref="WhizbangCoreOptions.Services"/>)
  /// are decided before configuration can be read, so binding them would publish a key that does nothing.
  /// </summary>
  internal static WhizbangCoreOptions BindCore(IServiceProvider services, WhizbangCoreOptions options) {
    var section = new CoreConfigurationSection();
#pragma warning disable IL2026 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
    Section(services, "Whizbang:Core").Bind(section);
#pragma warning restore IL2026
    section.ApplyTo(options);

    // One banner key, the one the startup log has always honored. Whizbang:Core:ShowBanner is not
    // a second spelling of it.
    var banner = services.GetService<IConfiguration>()?["Whizbang:ShowBanner"];
    if (bool.TryParse(banner, out var showBanner)) {
      options.ShowBanner = showBanner;
    }
    return options;
  }
}

/// <summary>
/// The run-time keys of <c>Whizbang:Core</c>. Each is nullable so an absent key leaves the value code
/// set alone, rather than resetting it to a default.
/// </summary>
internal sealed class CoreConfigurationSection {
  public TimeSpan? ShutdownDeregistrationTimeout { get; set; }
  public bool? EnableTagProcessing { get; set; }
  public TagProcessingMode? TagProcessingMode { get; set; }
  public Lenses.QueryScope? DefaultQueryScope { get; set; }
  public Querying.QueryEngine? QueryEngine { get; set; }
  public EmptyStreamIdPolicy? EmptyStreamIdPolicy { get; set; }
  public long? MaxMessagePayloadBytes { get; set; }
  public double? MessagePayloadWarningRatio { get; set; }
  public Messaging.SequenceIntegrity? SequenceIntegrity { get; set; }
  public TimeSpan? SequenceHoldTime { get; set; }
  public TimeSpan? SequenceHoldWarningAge { get; set; }
  public TimeSpan? SequenceHoldSampleInterval { get; set; }
  public TimeSpan? SequenceGapWait { get; set; }

  public void ApplyTo(WhizbangCoreOptions options) {
    options.ShutdownDeregistrationTimeout = ShutdownDeregistrationTimeout ?? options.ShutdownDeregistrationTimeout;
    options.EnableTagProcessing = EnableTagProcessing ?? options.EnableTagProcessing;
    options.TagProcessingMode = TagProcessingMode ?? options.TagProcessingMode;
    options.DefaultQueryScope = DefaultQueryScope ?? options.DefaultQueryScope;
    options.QueryEngine = QueryEngine ?? options.QueryEngine;
    options.EmptyStreamIdPolicy = EmptyStreamIdPolicy ?? options.EmptyStreamIdPolicy;
    options.MaxMessagePayloadBytes = MaxMessagePayloadBytes ?? options.MaxMessagePayloadBytes;
    options.MessagePayloadWarningRatio = MessagePayloadWarningRatio ?? options.MessagePayloadWarningRatio;
    options.SequenceIntegrity = SequenceIntegrity ?? options.SequenceIntegrity;
    options.SequenceHoldTime = SequenceHoldTime ?? options.SequenceHoldTime;
    options.SequenceHoldWarningAge = SequenceHoldWarningAge ?? options.SequenceHoldWarningAge;
    options.SequenceHoldSampleInterval = SequenceHoldSampleInterval ?? options.SequenceHoldSampleInterval;
    options.SequenceGapWait = SequenceGapWait ?? options.SequenceGapWait;
  }
}

/// <summary>The keys of <c>Whizbang:Health</c>, with policies by name.</summary>
internal sealed class HealthConfigurationSection {
  public string? Default { get; set; }
  public TimeSpan? SourceTimeout { get; set; }
  public TimeSpan? FaultAfter { get; set; }
  public Dictionary<string, string> Components { get; } = new(StringComparer.Ordinal);
}

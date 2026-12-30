// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Whizbang.Core.DataProtection;

/// <summary>Registers a subject key store and everything the pipeline resolves keys through.</summary>
/// <docs>fundamentals/security/subject-data-protection#registration</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/DataProtectionServiceCollectionExtensionsTests.cs</tests>
public static class DataProtectionServiceCollectionExtensions {
  /// <summary>
  /// Registers <paramref name="store"/> as the service's subject key store: the key cache over it, the
  /// <see cref="ISubjectKeyStore"/> applications erase through (a destroy also drops the keys from this instance's cache at
  /// once), the field cipher and the pipeline's <see cref="ProtectedPayloadLeases"/>. A provider package calls this from its
  /// own turnkey registration (for example <c>AddWhizbangSubjectKeyDatabase</c>); applications rarely call it directly.
  /// </summary>
  /// <param name="services">The service collection.</param>
  /// <param name="store">Creates the provider's store.</param>
  /// <returns>The service collection.</returns>
  public static IServiceCollection AddWhizbangSubjectKeyStore(this IServiceCollection services, Func<IServiceProvider, ISubjectKeyStore> store) {
    ArgumentNullException.ThrowIfNull(services);
    ArgumentNullException.ThrowIfNull(store);
    services.AddSingleton(sp => new SubjectKeyStoreBacking(store(sp)));
    services.TryAddSingleton(sp => Options.Create(_cacheOptions(sp.GetService<IConfiguration>())));
    _addMetrics(services);
    services.AddSingleton<ISubjectKeyCache>(sp => {
      var cache = new SubjectKeyCache(
        sp.GetRequiredService<SubjectKeyStoreBacking>().Store,
        sp.GetRequiredService<IOptions<SubjectKeyCacheOptions>>(),
        sp.GetService<TimeProvider>() ?? TimeProvider.System);
      sp.GetRequiredService<SubjectDataProtectionMetrics>().ObserveKeyCache(() => (cache.Hits, cache.Misses));
      return cache;
    });
    services.AddSingleton<ISubjectKeyStore>(sp => new LocallyRevokingSubjectKeyStore(
      sp.GetRequiredService<SubjectKeyStoreBacking>().Store, sp.GetRequiredService<ISubjectKeyCache>()));
    AddProtectedPayloadDefaults(services);
    // The defaults may already hold leases built with no key store; these are the service's leases now.
    services.Replace(ServiceDescriptor.Singleton(sp => {
      var leases = new ProtectedPayloadLeases(sp.GetRequiredService<ISubjectKeyCache>(), sp.GetRequiredService<IFieldCipher>()) {
        DefaultProjectionStorage = sp.GetRequiredService<IOptions<DataProtectionOptions>>().Value.DefaultProjectionStorage,
        KeyFetchTimeout = sp.GetRequiredService<IOptions<DataProtectionOptions>>().Value.KeyFetchTimeout,
        IndexKeyStore = sp.GetRequiredService<SubjectKeyStoreBacking>().Store,
        Conversions = sp.GetRequiredService<ProtectedStorageConversions>(),
      };
      sp.GetRequiredService<SubjectDataProtectionMetrics>().ObserveKeyFetchWaits(() => leases.BlockingFetches);
      return leases;
    }));
    _addErasure(services);
    _addRotation(services);
    _addScheduling(services);
    _addRetention(services);
    return services;
  }

  /// <summary>
  /// Adds retention policies in code (#3009), beside any bound from <c>Whizbang:DataProtection:Retention</c>: the keys of
  /// each policy's data class and purpose are erased once they are older than its period. The sweep itself is registered
  /// with the key store; this only says what it sweeps.
  /// </summary>
  /// <param name="services">The service collection.</param>
  /// <param name="configure">Adds policies, or changes the sweep interval or batch size; applied after configuration.</param>
  /// <returns>The service collection.</returns>
  /// <docs>fundamentals/security/subject-data-protection#retention</docs>
  /// <tests>tests/Whizbang.Core.Tests/DataProtection/DataProtectionServiceCollectionExtensionsTests.cs</tests>
  public static IServiceCollection AddWhizbangSubjectRetention(this IServiceCollection services, Action<SubjectRetentionOptions> configure) {
    ArgumentNullException.ThrowIfNull(services);
    ArgumentNullException.ThrowIfNull(configure);
    services.AddSingleton(new SubjectRetentionConfiguration(configure));
    return services;
  }

  // #3018: what the provider needs done before the follower first asks for the feed, or nothing to wait for.
  private static Func<CancellationToken, Task>? _prerequisitesOf(IServiceProvider services) {
    List<SubjectErasureFollowerPrerequisite> prerequisites = [.. services.GetServices<SubjectErasureFollowerPrerequisite>()];
    return prerequisites.Count == 0
      ? null
      : async cancellationToken => {
        foreach (var prerequisite in prerequisites) {
          await prerequisite.WhenReady(cancellationToken).ConfigureAwait(false);
        }
      };
  }

  // #3009: the service's meters. AddMetrics is idempotent; a provider registered without AddWhizbang still gets a factory.
  private static void _addMetrics(IServiceCollection services) {
    services.AddMetrics();
    services.TryAddSingleton(sp => new SubjectDataProtectionMetrics(
      sp.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>(), sp.GetService<TimeProvider>()));
  }

  // #3089: key rotation and eager re-encryption, over the storage driver's documents when one is registered.
  private static void _addRotation(IServiceCollection services) =>
    services.TryAddSingleton<ISubjectKeyRotator>(sp => new SubjectKeyRotator(
      sp.GetRequiredService<ISubjectKeyStore>(), sp.GetRequiredService<IFieldCipher>(),
      sp.GetRequiredService<IOptions<SubjectKeyCacheOptions>>().Value.MaxAge,
      sp.GetService<ISubjectKeyReencryptionStore>(), sp.GetRequiredService<IServiceScopeFactory>(),
      sp.GetRequiredService<SubjectDataProtectionMetrics>(), sp.GetService<TimeProvider>()) {
      Logger = sp.GetService<Microsoft.Extensions.Logging.ILogger<SubjectKeyRotator>>() ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<SubjectKeyRotator>.Instance,
    });

  // #3009: scheduled erasure, over the temporal engine a storage driver registers. Without one the scheduler says so.
  private static void _addScheduling(IServiceCollection services) =>
    services.TryAddSingleton<ISubjectErasureScheduler>(sp => new SubjectErasureScheduler(
      sp.GetService<Temporal.IScheduleManager>(), sp.GetService<IPendingSubjectErasureCatalog>(), sp.GetService<TimeProvider>()));

  // #3009: the retention sweep and the worker that runs it on an interval; with no policy the worker ends at once.
  private static void _addRetention(IServiceCollection services) {
    services.TryAddSingleton(sp => {
      var options = SubjectRetentionOptions.Read(sp.GetService<IConfiguration>());
      foreach (var configuration in sp.GetServices<SubjectRetentionConfiguration>()) {
        configuration.Configure(options);
      }
      return Options.Create(options.Validate());
    });
    Locks.LockServiceCollectionExtensions.AddWhizbangLocks(services);
    services.TryAddSingleton<ISubjectRetentionSweeper>(sp => new SubjectRetentionSweeper(
      sp.GetRequiredService<ISubjectKeyStore>(), sp.GetRequiredService<ISubjectEraser>(), sp.GetRequiredService<Locks.ILocks>(),
      sp.GetRequiredService<IOptions<SubjectRetentionOptions>>(), sp.GetService<TimeProvider>(),
      sp.GetService<Microsoft.Extensions.Logging.ILogger<SubjectRetentionSweeper>>()));
    services.TryAddSingleton(sp => new SubjectRetentionWorker(
      sp.GetRequiredService<ISubjectRetentionSweeper>(), sp.GetRequiredService<IOptions<SubjectRetentionOptions>>(),
      sp.GetService<TimeProvider>(), sp.GetService<Microsoft.Extensions.Logging.ILogger<SubjectRetentionWorker>>()));
    Startup.WhizbangWorkerServiceCollectionExtensions.AddWhizbangWorker(
      services, Startup.StartupStage.AcceptingCommands, static sp => sp.GetRequiredService<SubjectRetentionWorker>());
    // #3290: one sweep on demand, by name. The sweeper's lock keeps it to one instance at a time, as on its schedule.
    RunRequests.RunRequestServiceCollectionExtensions.AddRunNowAction(services,
      RunRequests.RunRequestKinds.WORKER, RunRequests.RunNowActionNames.SUBJECT_RETENTION, static async c => {
        var result = await c.Services.GetRequiredService<ISubjectRetentionSweeper>().SweepAsync(cancellationToken: c.CancellationToken)
          .ConfigureAwait(false);
        return result.HeldElsewhere
          ? RunRequests.RunNowActionResult.Skipped("another instance was sweeping")
          : RunRequests.RunNowActionResult.Ran();
      });
  }

  // #2980: the erase API, and the follower of the key store's erasure feed every instance runs. With a storage driver's
  // ledger, locator and rows registered, the follower also cascades each erasure in this service's database.
  private static void _addErasure(IServiceCollection services) {
    services.TryAddSingleton(sp => Options.Create(SubjectErasureFollowerOptions.Read(sp.GetService<IConfiguration>())));
    services.TryAddSingleton<ISubjectEraser>(sp => new SubjectEraser(
      sp.GetRequiredService<ISubjectKeyStore>(), sp.GetService<ISubjectStreamLocator>(), sp.GetService<Signals.ISignalBus>(),
      sp.GetRequiredService<SubjectDataProtectionMetrics>()) {
      // #3066: the central service registers one, so an erasure it makes in process reaches every service at once.
      Announcer = sp.GetService<ISubjectErasureAnnouncer>(),
    });
    services.TryAddSingleton<ISubjectErasureCascade>(sp => new SubjectErasureCascade(
      sp.GetRequiredService<ISubjectStreamLocator>(), sp.GetRequiredService<ISubjectErasureRows>(),
      sp.GetRequiredService<IServiceScopeFactory>(),
      sp.GetRequiredService<IOptions<DataProtectionOptions>>().Value.DefaultProjectionStorage,
      sp.GetService<Microsoft.Extensions.Logging.ILogger<SubjectErasureCascade>>(),
      sp.GetService<ProtectedStorageConversions>()));
    services.TryAddSingleton(sp => {
      var metrics = sp.GetRequiredService<SubjectDataProtectionMetrics>();
      var follower = new SubjectErasureFollower(
        sp.GetRequiredService<ISubjectKeyStore>(), sp.GetRequiredService<ISubjectKeyCache>(),
        sp.GetRequiredService<IOptions<SubjectErasureFollowerOptions>>(),
        sp.GetService<ISubjectErasureLedger>(),
        sp.GetService<ISubjectErasureRows>() is null || sp.GetService<ISubjectStreamLocator>() is null
          ? null
          // #3009: whichever cascade is registered, what it clears is counted, and a failing one shows as stalled.
          : new MeteredSubjectErasureCascade(sp.GetRequiredService<ISubjectErasureCascade>(), metrics),
        sp.GetService<Signals.ISignalBus>(), sp.GetService<TimeProvider>(),
        sp.GetService<Microsoft.Extensions.Logging.ILogger<SubjectErasureFollower>>()) {
        BeforeFirstPoll = _prerequisitesOf(sp),
      };
      follower.Polled += metrics.RecordPoll;
      return follower;
    });
    // A stalled cascade, or a feed it cannot read, shows in the service's health as degraded.
    services.TryAddEnumerable(ServiceDescriptor.Singleton<Health.IWhizbangHealthSource, SubjectErasureHealthSource>(
      static sp => new SubjectErasureHealthSource(sp.GetRequiredService<SubjectErasureFollower>())));
    // Coordinate: a service that was down catches up on the erasures it missed before it accepts commands.
    Startup.WhizbangWorkerServiceCollectionExtensions.AddWhizbangWorker(services, Startup.StartupStage.Coordinate, static sp => sp.GetRequiredService<SubjectErasureFollower>());
  }

  /// <summary>
  /// The defaults every service gets (from <c>AddWhizbang</c>): the built-in field cipher, leases over whatever key cache is
  /// registered (none: a protected payload fails), and the startup step that fails start when a protected type this service
  /// reads, consumes or writes has no key store (#2900). TryAdd throughout, so a host's own registration wins.
  /// </summary>
  internal static void AddProtectedPayloadDefaults(IServiceCollection services) {
    services.TryAddSingleton<IFieldCipher, AesGcmFieldCipher>();
    services.TryAddSingleton(sp => Options.Create(DataProtectionOptions.Read(sp.GetService<IConfiguration>())));
    // #3186: the members not settled in the form this service writes, one set for the service, filled by the drivers.
    services.TryAddSingleton(static _ => new ProtectedStorageConversions());
    services.TryAddSingleton(sp => new ProtectedPayloadLeases(sp.GetService<ISubjectKeyCache>(), sp.GetRequiredService<IFieldCipher>()) {
      DefaultProjectionStorage = sp.GetRequiredService<IOptions<DataProtectionOptions>>().Value.DefaultProjectionStorage,
      KeyFetchTimeout = sp.GetRequiredService<IOptions<DataProtectionOptions>>().Value.KeyFetchTimeout,
      Conversions = sp.GetRequiredService<ProtectedStorageConversions>(),
    });
    services.TryAddEnumerable(ServiceDescriptor.Singleton<Startup.IStartupStep, SubjectKeyStoreStartupStep>(
      sp => new SubjectKeyStoreStartupStep(
        sp.GetService<ISubjectKeyStore>(), sp.GetService<Messaging.IEventTypeProvider>() ?? Messaging.NullEventTypeProvider.Instance,
        sp.GetService<Messaging.IConsumerRegistry>(), sp.GetService<Messaging.IAuthorRegistry>()) {
        Leases = sp.GetRequiredService<ProtectedPayloadLeases>(),
      }));
  }

  // Whizbang:DataProtection:KeyCache:Ttl, read as a time span; the default when absent.
  private static SubjectKeyCacheOptions _cacheOptions(IConfiguration? configuration) {
    var options = new SubjectKeyCacheOptions();
    if (configuration?[$"{SubjectKeyCacheOptions.SECTION}:Ttl"] is { } ttl) {
      options.Ttl = TimeSpan.Parse(ttl, System.Globalization.CultureInfo.InvariantCulture);
    }
    if (configuration?[$"{SubjectKeyCacheOptions.SECTION}:MaxAge"] is { } maxAge) {
      options.MaxAge = TimeSpan.Parse(maxAge, System.Globalization.CultureInfo.InvariantCulture);
    }
    return options;
  }

  /// <summary>The provider's own store, which the cache reads through; applications see the revoking one.</summary>
  private sealed record SubjectKeyStoreBacking(ISubjectKeyStore Store);

  /// <summary>One <c>AddWhizbangSubjectRetention</c> callback, applied to the options after configuration.</summary>
  private sealed record SubjectRetentionConfiguration(Action<SubjectRetentionOptions> Configure);
}

/// <summary>
/// The <see cref="ISubjectKeyStore"/> a service resolves: the provider's store, with a destroy also revoking the destroyed
/// keys from this instance's cache at once. Other instances drop them when their idle expiry passes.
/// </summary>
internal sealed class LocallyRevokingSubjectKeyStore(ISubjectKeyStore inner, ISubjectKeyCache cache) : ISubjectKeyStore {
  public bool SupportsCreatedBefore => inner.SupportsCreatedBefore;

  public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetOrCreateManyAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) =>
    inner.GetOrCreateManyAsync(refs, cancellationToken);

  public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) =>
    inner.GetManyAsync(refs, cancellationToken);

  public ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> GetManyAsync(SubjectKeySelector selector, CancellationToken cancellationToken = default) =>
    inner.GetManyAsync(_honored(selector), cancellationToken);

  public ValueTask<IReadOnlyList<SubjectKeyRef>> DescribeAsync(SubjectKeySelector selector, CancellationToken cancellationToken = default) =>
    inner.DescribeAsync(_honored(selector), cancellationToken);

  // #3009: an age bound the provider does not apply is refused here, before the provider is asked, so it is never
  // dropped: a dropped bound would match every key of the class and purpose, whatever its age.
  private SubjectKeySelector _honored(SubjectKeySelector selector) {
    ArgumentNullException.ThrowIfNull(selector);
    return selector.CreatedBefore is null || inner.SupportsCreatedBefore
      ? selector
      : throw new NotSupportedException(SubjectKeyStoreAgeBound.Refusal(inner));
  }

  public ValueTask<long> GetErasureSequenceAsync(CancellationToken cancellationToken = default) =>
    inner.GetErasureSequenceAsync(cancellationToken);

  public ValueTask<IReadOnlyList<SubjectErasure>> ReadErasuresAsync(long afterSequence, int max, CancellationToken cancellationToken = default) =>
    inner.ReadErasuresAsync(afterSequence, max, cancellationToken);

  public ValueTask<IReadOnlyDictionary<ProtectedIndexSlice, SubjectKey>> GetOrCreateIndexKeysAsync(
      IReadOnlyCollection<ProtectedIndexSlice> slices, CancellationToken cancellationToken = default) =>
    inner.GetOrCreateIndexKeysAsync(slices, cancellationToken);

  public ValueTask<IReadOnlyDictionary<SubjectKeyRef, IReadOnlyList<SubjectKey>>> GetKeyVersionsAsync(
      IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) =>
    inner.GetKeyVersionsAsync(refs, cancellationToken);

  // #3089: the next write in this instance seals under the new version at once; other instances within the cache's MaxAge.
  public async ValueTask<IReadOnlyDictionary<SubjectKeyRef, SubjectKey>> RotateManyAsync(
      IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) {
    var rotated = await inner.RotateManyAsync(refs, cancellationToken).ConfigureAwait(false);
    cache.Forget([.. rotated.Keys]);
    return rotated;
  }

  // #3089: a retired version is dropped from this instance's cache at once, as a destroyed key is.
  public async ValueTask<IReadOnlyList<SubjectKeyVersion>> RetireVersionsAsync(
      IReadOnlyCollection<SubjectKeyVersion> versions, bool dryRun = false, CancellationToken cancellationToken = default) {
    var retired = await inner.RetireVersionsAsync(versions, dryRun, cancellationToken).ConfigureAwait(false);
    if (!dryRun) {
      cache.RevokeVersions(retired);
    }
    return retired;
  }

  public async ValueTask<IReadOnlyList<SubjectKeyRef>> DestroyManyAsync(SubjectKeySelector selector, bool dryRun = false, CancellationToken cancellationToken = default) {
    var removed = await inner.DestroyManyAsync(_honored(selector), dryRun, cancellationToken).ConfigureAwait(false);
    if (!dryRun) {
      cache.Revoke(removed);
    }
    return removed;
  }
}

/// <summary>What is said when a key store provider cannot apply a selector's age bound (#3009).</summary>
internal static class SubjectKeyStoreAgeBound {
  /// <summary>The refusal naming <paramref name="provider"/>.</summary>
  /// <param name="provider">The provider.</param>
  /// <returns>The message.</returns>
  internal static string Refusal(ISubjectKeyStore provider) =>
    $"{TypeNameFormatter.DisplayName(provider.GetType())} does not apply a key selector's age bound (CreatedBefore), which a "
    + "retention sweep selects by. Nothing was read or erased: dropping the bound would match every key of the class and "
    + "purpose, whatever its age. Use a key store that supports it (ISubjectKeyStore.SupportsCreatedBefore).";
}

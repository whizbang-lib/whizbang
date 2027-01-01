// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;

namespace Whizbang.Core.Serialization;

/// <summary>
/// <tests>tests/Whizbang.Core.Tests/JsonContextRegistryTests.cs:RegisterConverter_WithConverterInstance_AddsToConverterCollectionAsync</tests>
/// <tests>tests/Whizbang.Core.Tests/JsonContextRegistryTests.cs:RegisterConverter_WithNull_ThrowsArgumentNullExceptionAsync</tests>
/// <tests>tests/Whizbang.Core.Tests/JsonContextRegistryTests.cs:CreateCombinedOptions_WithRegisteredConverters_IncludesConvertersInOptionsAsync</tests>
/// <tests>tests/Whizbang.Core.Tests/JsonContextRegistryTests.cs:CreateCombinedOptions_HasATypeInfoResolverAsync</tests>
/// <tests>tests/Whizbang.Core.Tests/JsonContextRegistryTests.cs:RegisteredConverters_AreInstantiatedAtCompileTime_NotRuntimeAsync</tests>
/// Registry for automatically collecting JsonSerializerContext instances from all loaded assemblies.
/// Uses ModuleInitializer pattern to allow libraries to self-register their contexts.
/// AOT-compatible - no reflection, all contexts are source-generated and registered at module load time.
/// </summary>
/// <remarks>
/// Each library (Whizbang.Core, ECommerce.Contracts, etc.) uses [ModuleInitializer] to register
/// its source-generated JsonSerializerContext classes. This ensures infrastructure types
/// (MessageHop, MessageEnvelope) from Core take precedence over application types.
/// </remarks>
public static class JsonContextRegistry {
  /// <summary>Monotonic registration sequence — breaks priority ties in registration order (FIFO).</summary>
  private static long _registrationSeq;

  /// <summary>
  /// Registrations made visible so far: what <see cref="Generation"/> reports. Advanced only after the
  /// entry is in its queue, never when its sequence number is taken, so a build that reads a
  /// generation can never miss a registration that generation counts (#1900).
  /// </summary>
  private static long _publishedRegistrations;

  /// <summary>
  /// Runs on the registering thread after a registration takes its sequence number and before the
  /// registration is visible. Set only by tests, through <see cref="AfterSequenceAllocatedForTests"/>.
  /// </summary>
  [ThreadStatic]
  private static Action? _afterSequenceAllocatedForTests;

  /// <summary>
  /// Runs <paramref name="callback"/> inside every registration this thread makes until the returned
  /// scope is disposed, at the point after the registration takes its sequence number and before it is
  /// visible.
  /// </summary>
  /// <param name="callback">What to run at that point, typically a build of options from the registry.</param>
  /// <returns>A scope that restores the previous callback when disposed.</returns>
  /// <remarks>
  /// A registration racing a build on another thread opens a window too narrow to hit on purpose. This
  /// puts the build inside the window on one thread, so a test can show what a build there records
  /// without depending on how two threads happen to interleave. Thread-static, so a registration on any
  /// other thread is untouched.
  /// </remarks>
  /// <tests>tests/Whizbang.Core.Tests/Serialization/JsonContextRegistryPublicationTests.cs</tests>
  internal static IDisposable AfterSequenceAllocatedForTests(Action callback) {
    var previous = _afterSequenceAllocatedForTests;
    _setAfterSequenceAllocated(callback);
    return new AfterSequenceAllocatedScope(previous);
  }

  private static void _setAfterSequenceAllocated(Action? callback) => _afterSequenceAllocatedForTests = callback;

  private sealed class AfterSequenceAllocatedScope(Action? previous) : IDisposable {
    private readonly Action? _previous = previous;

    public void Dispose() => _setAfterSequenceAllocated(_previous);
  }

  /// <summary>Takes the next sequence number, which orders a registration among those of equal priority.</summary>
  private static long _allocateSequence() {
    var seq = Interlocked.Increment(ref _registrationSeq);
    _afterSequenceAllocatedForTests?.Invoke();
    return seq;
  }

  /// <summary>Counts a registration in <see cref="Generation"/>; called only once its entry is visible.</summary>
  private static void _publish() => Interlocked.Increment(ref _publishedRegistrations);

  /// <summary>
  /// A registered type-info provider with its ranking metadata. <paramref name="Profile"/> of
  /// <c>null</c> means the provider applies to every <see cref="SerializationProfile"/>; a specific value
  /// scopes it to that profile only. Higher <paramref name="Priority"/> is consulted first; equal
  /// priorities preserve registration order via <paramref name="Seq"/>.
  /// </summary>
  internal readonly record struct ResolverEntry(IJsonTypeInfoResolver Resolver, int Priority, SerializationProfile? Profile, long Seq);

  private readonly record struct ConverterEntry(JsonConverter Converter, int Priority, SerializationProfile? Profile, long Seq);

  /// <summary>
  /// Thread-safe collection of registered resolvers with priority + profile.
  /// Populated via [ModuleInitializer] methods in each assembly.
  /// </summary>
  private static readonly ConcurrentQueue<ResolverEntry> _resolvers = new();

  /// <summary>A per-type metadata customization and the profile it applies to.</summary>
  /// <remarks>
  /// A plain class rather than a record because nothing ever compares one. An entry is enqueued and
  /// later read; there is no equality, no hashing and no deconstruction, so a record's synthesized
  /// members would be unreachable by construction rather than merely untested.
  /// </remarks>
  private sealed class ModifierEntry(Action<JsonTypeInfo> modifier, SerializationProfile? profile, long seq) {
    public Action<JsonTypeInfo> Modifier { get; } = modifier;
    public SerializationProfile? Profile { get; } = profile;
    public long Seq { get; } = seq;
  }

  /// <summary>
  /// Thread-safe collection of converter instances to add to JsonSerializerOptions.
  /// Populated via [ModuleInitializer] methods in each assembly.
  /// Needed for WhizbangId converters due to STJ source generation limitations.
  /// Converters are instantiated at compile-time by source generators for AOT compatibility.
  /// </summary>
  private static readonly ConcurrentQueue<ConverterEntry> _converters = new();

  /// <summary>
  /// Per-type customizations applied to the resolved metadata, scoped by profile.
  /// </summary>
  /// <remarks>
  /// A converter registered on the options applies to every occurrence of its type, everywhere. That
  /// is right for a value object, whose representation is a property of the type itself, and wrong
  /// for a representation chosen per property: the perspective's canonical temporal form applies to
  /// a model's own dates and must not reach a date on a framework document that is mapped and read
  /// by something else entirely. A modifier can say which properties of which type it applies to,
  /// which is the precision that requires.
  /// </remarks>
  private static readonly ConcurrentQueue<ModifierEntry> _modifiers = new();

  private static bool _appliesTo(SerializationProfile? entryProfile, SerializationProfile requested)
    => entryProfile is null || entryProfile.Value == requested;

  /// <summary>
  /// Thread-safe dictionary mapping normalized type names to (Type, Resolver) tuples.
  /// Populated via [ModuleInitializer] methods in each assembly.
  /// Supports fuzzy matching on "TypeName, AssemblyName" portion (strips Version/Culture/PublicKeyToken).
  /// This allows cross-assembly type resolution without reflection.
  /// </summary>
  private static readonly ConcurrentDictionary<string, (Type type, IJsonTypeInfoResolver resolver)> _typeNameMappings = new();

  // What GetTypeInfoByName reads on every deserialization: a frozen copy of _typeNameMappings, about three times
  // faster to look up. Registration stays open (a module initializer runs when its assembly first loads), so every
  // registration drops the copy under _typeNameGate and the next lookup rebuilds it (#1756).
  private static FrozenDictionary<string, (Type type, IJsonTypeInfoResolver resolver)>? _typeNameSnapshot;
  private static readonly Lock _typeNameGate = new();

  // The same registrations keyed by the type's full name alone (the name with its assembly part cut off), for the
  // type binder's assembly-rename pass (#3137). A full name two different types share maps to null: ambiguous.
  // Dropped with _typeNameSnapshot on every registration and rebuilt on the next lookup.
  private static FrozenDictionary<string, Type?>? _fullNameSnapshot;

  // The registered name behind each full name as a "$type" discriminator writes it (nested types joined with '.'), or
  // null where two registered names share one. Built on the first discriminator no derived type claims.
  private static FrozenDictionary<string, string?>? _displayNameSnapshot;

  /// <summary>
  /// Registers a JsonSerializerContext resolver.
  /// Called from [ModuleInitializer] methods - runs before Main().
  /// </summary>
  /// <param name="resolver">Source-generated JsonSerializerContext to register</param>
  public static void RegisterContext(IJsonTypeInfoResolver resolver) =>
    RegisterContext(resolver, priority: 0, profile: null);

  /// <summary>
  /// Registers a JsonSerializerContext resolver with an explicit priority and optional profile scope.
  /// Higher-priority resolvers are consulted first when <see cref="CreateCombinedOptions(SerializationProfile)"/>
  /// builds the combined chain, so the winning <c>JsonTypeInfo</c> for a type is deterministic and
  /// independent of assembly-load order. A <paramref name="profile"/> of <c>null</c> applies to every profile.
  /// </summary>
  /// <param name="resolver">Source-generated JsonSerializerContext to register.</param>
  /// <param name="priority">Higher is consulted first; ties break in registration order.</param>
  /// <param name="profile">Profile to scope this resolver to, or <c>null</c> for all profiles.</param>
  public static void RegisterContext(IJsonTypeInfoResolver resolver, int priority, SerializationProfile? profile = null) {
    ArgumentNullException.ThrowIfNull(resolver);

    _resolvers.Enqueue(new ResolverEntry(resolver, priority, profile, _allocateSequence()));
    _publish();
  }

  /// <summary>
  /// Registers a JsonConverter instance to be added to JsonSerializerOptions.
  /// Called from [ModuleInitializer] methods for WhizbangId converters.
  /// This is needed because STJ source generation has trouble finding custom converters
  /// for value types in nested properties without them being in options.Converters.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Tests/JsonContextRegistryTests.cs:RegisterConverter_WithConverterInstance_AddsToConverterCollectionAsync</tests>
  /// <tests>tests/Whizbang.Core.Tests/JsonContextRegistryTests.cs:RegisterConverter_WithNull_ThrowsArgumentNullExceptionAsync</tests>
  /// <param name="converter">The JsonConverter instance to register (instantiated at compile-time by source generators for AOT compatibility)</param>
  public static void RegisterConverter(JsonConverter converter) =>
    RegisterConverter(converter, priority: 0, profile: null);

  /// <summary>
  /// Registers a JsonConverter with an explicit priority and optional profile scope. A
  /// <paramref name="profile"/> of <c>null</c> applies to every profile; scoping a converter to
  /// <see cref="SerializationProfile.Default"/> keeps it out of the Persistence options (e.g. the scalar
  /// WhizbangId converters, which the persistence profile replaces with object-mode resolvers).
  /// </summary>
  /// <param name="converter">The JsonConverter instance (instantiated at compile-time by source generators).</param>
  /// <param name="priority">Higher is added first; ties break in registration order.</param>
  /// <param name="profile">Profile to scope this converter to, or <c>null</c> for all profiles.</param>
  public static void RegisterConverter(JsonConverter converter, int priority, SerializationProfile? profile = null) {
    ArgumentNullException.ThrowIfNull(converter);

    _converters.Enqueue(new ConverterEntry(converter, priority, profile, _allocateSequence()));
    _publish();
  }

  /// <summary>
  /// Registers a per-type customization of the resolved metadata, scoped to a profile.
  /// </summary>
  /// <param name="modifier">Runs for each type the serializer resolves; it should return immediately
  /// for a type it does not apply to.</param>
  /// <param name="profile">Profile to scope this to, or <c>null</c> for every profile.</param>
  /// <remarks>
  /// <para>
  /// Use this where a representation belongs to a property rather than to a type. A converter
  /// registered on the options applies to every occurrence of its type everywhere, which is correct
  /// for a value object and wrong for a choice made per property: the perspective's canonical
  /// temporal form applies to a model's own dates, and applying it to every date in every document
  /// reaches framework documents that are mapped and read by something else, where it is not merely
  /// unnecessary but unreadable.
  /// </para>
  /// <para>
  /// No reflection: a modifier inspects the source-generated metadata it is handed and compares a
  /// type it names, so this stays ahead-of-time safe.
  /// </para>
  /// </remarks>
  public static void RegisterTypeInfoModifier(
      Action<JsonTypeInfo> modifier, SerializationProfile? profile = null) {
    ArgumentNullException.ThrowIfNull(modifier);

    _modifiers.Enqueue(new ModifierEntry(modifier, profile, _allocateSequence()));
    _publish();
  }
  /// <summary>
  /// Removes a modifier a test registered, keeping every other registration in its original order.
  /// </summary>
  /// <param name="modifier">The exact delegate instance that was registered.</param>
  /// <remarks>
  /// There is deliberately no public unregister: a host registers its modifiers once at startup and
  /// they apply for the life of the process. A test is the one caller that needs to take one back,
  /// because a modifier left registered changes how every later type info in the process is built --
  /// including the trial configure the polymorphic builder runs on its own thread, which depends on
  /// the scratch resolver being reference-unequal to the real one. A test that registers a modifier
  /// therefore runs alone and removes it in a finally.
  /// </remarks>
  internal static void RemoveTypeInfoModifierForTests(Action<JsonTypeInfo> modifier) {
    ArgumentNullException.ThrowIfNull(modifier);

    var kept = new List<ModifierEntry>();
    while (_modifiers.TryDequeue(out var entry)) {
      // Delegate equality, not reference equality: two conversions of the same method over the same
      // captured state are equal but not the same instance, and a caller should not have to hold one.
      if (entry.Modifier != modifier) {
        kept.Add(entry);
      }
    }
    foreach (var entry in kept.OrderBy(e => e.Seq)) {
      _modifiers.Enqueue(entry);
    }
  }


  /// <summary>
  /// Wraps a resolver so the registered per-type customizations run over whatever it resolves.
  /// </summary>
  /// <param name="resolver">The resolver to wrap.</param>
  /// <param name="profile">The profile whose modifiers apply.</param>
  /// <returns>The resolver with the profile's modifiers attached.</returns>
  /// <remarks>
  /// <para>
  /// Exposed because attaching modifiers to the union alone is not enough. A caller that combines
  /// another resolver <em>after</em> the union produces metadata the modifiers never see, since they
  /// were attached to the inner resolver rather than the outer one. Every type that outer resolver is
  /// the first to answer for would then be serialized unconverted.
  /// </para>
  /// <para>
  /// That matters here more than it would elsewhere: a missed conversion is not a formatting
  /// difference but a row the reader cannot parse. So a caller that builds its own resolver chain
  /// wraps the finished chain with this rather than relying on the union it started from.
  /// </para>
  /// </remarks>
  public static IJsonTypeInfoResolver WithRegisteredModifiers(
      IJsonTypeInfoResolver resolver, SerializationProfile profile) {
    ArgumentNullException.ThrowIfNull(resolver);

    // Registration order, so a later modifier sees what an earlier one did.
    foreach (var entry in _modifiers.Where(e => _appliesTo(e.Profile, profile)).OrderBy(e => e.Seq)) {
      resolver = resolver.WithAddedModifier(entry.Modifier);
    }

    return resolver;
  }

  /// <summary>
  /// Creates JsonSerializerOptions combining all registered contexts.
  /// Contexts are combined in registration order - Core contexts should register first
  /// to ensure infrastructure types (MessageHop, MessageId) take precedence.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Tests/JsonContextRegistryTests.cs:CreateCombinedOptions_WithRegisteredConverters_IncludesConvertersInOptionsAsync</tests>
  /// <tests>tests/Whizbang.Core.Tests/JsonContextRegistryTests.cs:CreateCombinedOptions_HasATypeInfoResolverAsync</tests>
  /// <tests>tests/Whizbang.NativeAot.Integration.Tests/Json/CombinedJsonOptionsTests.cs:CombinedOptions_RoundTripAMessageOfThisAssembly_WithoutReflectionAsync</tests>
  /// <tests>tests/Whizbang.Core.Tests/JsonContextRegistryTests.cs:RegisteredConverters_AreInstantiatedAtCompileTime_NotRuntimeAsync</tests>
  /// <returns>JsonSerializerOptions with all registered contexts</returns>
  public static JsonSerializerOptions CreateCombinedOptions() =>
    CreateCombinedOptions(SerializationProfile.Default);

  /// <summary>
  /// Creates JsonSerializerOptions for a specific <see cref="SerializationProfile"/>. Providers registered
  /// for that profile (or for all profiles) are included, ordered by priority (highest first) so the winning
  /// <c>JsonTypeInfo</c> for any type is deterministic and independent of assembly-load order. The
  /// <see cref="SerializationProfile.Persistence"/> profile excludes Default-scoped providers (e.g. the
  /// scalar WhizbangId converters), letting object-mode persistence resolvers win.
  ///
  /// <para>The returned options set <see cref="JsonSerializerOptions.AllowOutOfOrderMetadataProperties"/>
  /// so polymorphic payloads survive a PostgreSQL <c>jsonb</c> round-trip, which reorders object keys and
  /// would otherwise push the <c>$type</c> discriminator out of the first position STJ requires.</para>
  ///
  /// <para>They also set <see cref="JsonSerializerOptions.PropertyNameCaseInsensitive"/>, so a document an
  /// earlier release wrote under a C# name that differs from the declared <c>[JsonPropertyName]</c> only in
  /// case reads its value rather than the member's default. Writing always uses the declared name.</para>
  /// </summary>
  /// <tests>tests/Whizbang.Core.Tests/Serialization/DeclaredNameReadTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/JsonbPolymorphicOrderingTests.cs:CreateCombinedOptions_EnablesOutOfOrderMetadata_DefaultProfileAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/JsonbPolymorphicOrderingTests.cs:CreateCombinedOptions_EnablesOutOfOrderMetadata_PersistenceProfileAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/JsonbPolymorphicOrderingTests.cs:NestedPolymorphic_ShortKey_JsonbReordered_RoundTripsThroughCombinedOptionsAsync</tests>
  public static JsonSerializerOptions CreateCombinedOptions(SerializationProfile profile)
    => CreateCombinedOptions(profile, _resolvers);

  /// <summary>
  /// The body of <see cref="CreateCombinedOptions(SerializationProfile)"/> against a caller-supplied
  /// provider set.
  /// </summary>
  /// <remarks>
  /// Internal with the set as a parameter because the real one is process-global and filled by
  /// module initializers before any code runs. "Nothing registered" is therefore the state a host
  /// is in when the generated contexts were trimmed away or the wrong assemblies were deployed —
  /// a real and badly confusing failure, whose whole diagnosis is the message below — and it
  /// cannot be produced through the public entry point without emptying a queue every other caller
  /// in the process shares.
  /// </remarks>
  internal static JsonSerializerOptions CreateCombinedOptions(
      SerializationProfile profile, IReadOnlyCollection<ResolverEntry> resolvers) {
    if (resolvers.Count == 0) {
      throw new InvalidOperationException(
        "No JsonSerializerContext instances registered. " +
        "Ensure Whizbang.Core and application assemblies are loaded before calling CreateCombinedOptions().");
    }

    // Read before the registry is, so the generation recorded below never counts a registration this
    // build did not see (#1900).
    var generation = Generation;

    // Highest priority first; registration order (Seq) breaks ties. JsonTypeInfoResolver.Combine is
    // first-match-wins, so the ordered list makes the winning provider deterministic.
    var orderedResolvers = resolvers
      .Where(e => _appliesTo(e.Profile, profile))
      .OrderByDescending(e => e.Priority)
      .ThenBy(e => e.Seq)
      .Select(e => e.Resolver)
      .ToArray();

    // The polymorphic-base resolver goes FIRST so nested interface-typed members (e.g. a composite's
    // inner-event IMessage list) resolve to a polymorphic typeinfo. Source-gen contexts never emit a
    // typeinfo for the interface bases themselves, so without this any nested IMessage/IEvent/ICommand
    // member fails to (de)serialize. The base resolvers handle every concrete type.
    var combinedResolver = JsonTypeInfoResolver.Combine(
      [new PolymorphicBaseTypeInfoResolver(), .. orderedResolvers]);

    combinedResolver = WithRegisteredModifiers(combinedResolver, profile);
    var options = new JsonSerializerOptions {
      TypeInfoResolver = combinedResolver,
      DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
      // Postgres jsonb normalizes object key order (by length, then bytewise), so a stored value
      // written with the STJ polymorphic discriminator ("$type") first comes back with "$type" NOT
      // first whenever a nested polymorphic member has a direct sibling key shorter than "$type"
      // (≤4 chars). STJ's polymorphic reader rejects an out-of-position discriminator unless this is
      // set — without it, every read path that eagerly deserializes such a payload from a jsonb
      // column throws NotSupportedException (silently swallowed on the drain path → 0 typed events →
      // perspective completion stalls). This is the single choke point every consumer's options flow
      // through, so enabling it here fixes the event store, perspective persistence, and every Dapper/
      // EF Core read path at once.
      AllowOutOfOrderMetadataProperties = true,
      // A property is written under its declared [JsonPropertyName], and releases before that was honored wrote
      // it under its C# name. Where the two differ only in case ("X" for a declared "x"), a case-sensitive reader
      // finds no key and silently leaves the member at its default: an event stored by such a release replays as
      // zeros. Events are history and are never rewritten, so the reader accepts the other case instead. An exact
      // match is still preferred, and writing is unchanged (#1874).
      PropertyNameCaseInsensitive = true
    };

    // Register WhizbangId converters as runtime converters in addition to resolvers.
    // This allows InfrastructureJsonContext's TryGetTypeInfoForRuntimeCustomConverter
    // to find them when deserializing MessageHop properties (MessageId?, CorrelationId?).
    // Without this, STJ falls back to treating MessageId as an empty object {}.
    //
    // Converters are instantiated at compile-time by source generators (no reflection!)
    // and registered via RegisterConverter() from [ModuleInitializer] methods.
    // This includes ProductId, OrderId, CustomerId, etc. from all application assemblies.
    // Profile-scoped: the Persistence profile omits Default-only (scalar WhizbangId) converters so the
    // object-mode resolvers win.
    foreach (var entry in _converters
        .Where(e => _appliesTo(e.Profile, profile))
        .OrderByDescending(e => e.Priority)
        .ThenBy(e => e.Seq)) {
      options.Converters.Add(entry.Converter);
    }

    _completeChains.AddOrUpdate(options, new CompletedChain(generation, options));
    return options;
  }

  /// <summary>
  /// Options built by this registry, or completed from a host's options, keyed by the options they
  /// answer for. A registry-built set maps to itself.
  /// </summary>
  private static readonly ConditionalWeakTable<JsonSerializerOptions, CompletedChain> _completeChains = [];

  /// <summary>The complete chain answering for one host options instance, and the registry generation it was built at.</summary>
  private sealed class CompletedChain(long generation, JsonSerializerOptions options) {
    public long BuiltAtGeneration { get; } = generation;
    public JsonSerializerOptions Options { get; } = options;
  }

  private static CompletedChain? _completedForNoHostOptions;

  /// <summary>
  /// Options that keep <paramref name="hostOptions"/>'s settings, resolver and converters, fall back to
  /// every registered context behind that resolver, and accept a polymorphic discriminator out of first
  /// position.
  /// </summary>
  /// <param name="hostOptions">The options the host registered, or <see langword="null"/> for the registry alone.</param>
  /// <returns><paramref name="hostOptions"/> itself when this registry built it; otherwise the completed
  /// options, reused for that instance until the registry changes.</returns>
  /// <remarks>
  /// <para>
  /// The framework reads and writes a consumer's stored messages with whatever options the host
  /// registered, while the transport reads the same messages inline with the full registry
  /// (<see cref="CreateCombinedOptions()"/>). A host that registered its generated facade's
  /// <c>WhizbangJsonContext.CreateOptions()</c> has four fixed contexts: no context of a shared
  /// contracts assembly, and no out-of-order metadata. Two failures followed from that difference. An
  /// offloaded body was unreadable where the same body inline was fine, because a polymorphic member's
  /// derived type lived in the contracts assembly's context (#939). And an inbox row read back from a
  /// <c>jsonb</c> column, which orders keys by length, had an inner element's <c>$type</c> pushed behind a
  /// short key, which options without out-of-order metadata refuse (#938).
  /// </para>
  /// <para>
  /// Host first, registry second: a type the host's resolver describes reads exactly as it did before,
  /// under the host's own settings, so nothing a host configured on purpose changes. Only a type the
  /// host's chain cannot describe, which used to throw, now resolves through the registry, as it does
  /// on the transport. The registry's converters are added behind the host's, skipping any type the
  /// host already converts.
  /// </para>
  /// <para>
  /// Public because the generated facade calls it. Completing the chain on the framework's read paths
  /// left a host that uses <c>WhizbangJsonContext.CreateOptions()</c> directly with the four fixed
  /// contexts and no out-of-order metadata -- the same two failures, reachable through the options the
  /// generator hands out. The generated <c>CreateOptions()</c> returns its options through here, so one
  /// implementation answers for both routes rather than two that can drift.
  /// </para>
  /// </remarks>
  /// <docs>messaging/transports/transport-consumer#unreadable-messages</docs>
  /// <tests>tests/Whizbang.Core.Tests/Serialization/JsonContextRegistryCompleteChainTests.cs</tests>
  public static JsonSerializerOptions WithCompleteChain(JsonSerializerOptions? hostOptions) {
    var generation = Generation;
    if (hostOptions is null) {
      var cached = Volatile.Read(ref _completedForNoHostOptions);
      if (cached is not null && cached.BuiltAtGeneration == generation) {
        return cached.Options;
      }
      var built = CreateCombinedOptions();
      Volatile.Write(ref _completedForNoHostOptions, new CompletedChain(generation, built));
      return built;
    }

    if (_completeChains.TryGetValue(hostOptions, out var entry)
        && (ReferenceEquals(entry.Options, hostOptions) || entry.BuiltAtGeneration == generation)) {
      return entry.Options;
    }

    var completed = _complete(hostOptions, generation);
    _completeChains.AddOrUpdate(hostOptions, new CompletedChain(generation, completed));
    return completed;
  }

  private static JsonSerializerOptions _complete(JsonSerializerOptions hostOptions, long generation) {
    var registry = CreateCombinedOptions();
    // The host's settings (naming policy, ignore conditions) and converters are kept as they are.
    var completed = new JsonSerializerOptions(hostOptions) {
      AllowOutOfOrderMetadataProperties = true,
      TypeInfoResolver = hostOptions.TypeInfoResolver is { } hostResolver
        ? JsonTypeInfoResolver.Combine(hostResolver, registry.TypeInfoResolver!)
        : registry.TypeInfoResolver,
    };
    // Evaluated lazily on purpose: each check sees the converters already added, so a type the
    // registry lists twice is still added once.
    foreach (var converter in registry.Converters
        .Where(candidate => !completed.Converters.Any(existing => existing.GetType() == candidate.GetType()))) {
      completed.Converters.Add(converter);
    }
    // Already complete: completing it again returns it unchanged.
    _completeChains.AddOrUpdate(completed, new CompletedChain(generation, completed));
    return completed;
  }

  /// <summary>
  /// Registers a type name mapping for AOT-safe type resolution by string name.
  /// Called from [ModuleInitializer] methods - runs before Main().
  /// Uses compile-time typeof() for AOT compatibility (no reflection).
  /// Normalizes type name to support fuzzy matching (strips Version/Culture/PublicKeyToken).
  /// </summary>
  /// <param name="assemblyQualifiedName">Assembly-qualified type name (e.g., "MyApp.Commands.CreateOrder, MyApp.Contracts")</param>
  /// <param name="type">The Type object (obtained via typeof() at compile-time)</param>
  /// <param name="resolver">The resolver that can provide JsonTypeInfo for this type</param>
  public static void RegisterTypeName(string assemblyQualifiedName, Type type, IJsonTypeInfoResolver resolver) {
    ArgumentNullException.ThrowIfNull(assemblyQualifiedName);
    ArgumentNullException.ThrowIfNull(type);
    ArgumentNullException.ThrowIfNull(resolver);

    // Use centralized type name normalization from EventTypeMatchingHelper
    var normalizedName = Messaging.EventTypeMatchingHelper.NormalizeTypeName(assemblyQualifiedName);
    lock (_typeNameGate) {
      _typeNameMappings[normalizedName] = (type, resolver);
      Volatile.Write(ref _typeNameSnapshot, null);
      Volatile.Write(ref _fullNameSnapshot, null);
      Volatile.Write(ref _displayNameSnapshot, null);
    }
  }

  // Rebuilt under the gate so it holds every registration completed before it; one completed after it drops it again
  private static FrozenDictionary<string, (Type type, IJsonTypeInfoResolver resolver)> _freezeTypeNames() {
    lock (_typeNameGate) {
      var snapshot = _typeNameMappings.ToFrozenDictionary();
      Volatile.Write(ref _typeNameSnapshot, snapshot);
      return snapshot;
    }
  }

  /// <summary>
  /// Gets JsonTypeInfo for a type by its assembly-qualified name.
  /// Supports fuzzy matching on "TypeName, AssemblyName" portion (strips Version/Culture/PublicKeyToken).
  /// This allows short-form names to match full AssemblyQualifiedNames.
  /// </summary>
  /// <param name="assemblyQualifiedName">Assembly-qualified type name (can be short or full form)</param>
  /// <param name="options">JsonSerializerOptions to use for creating JsonTypeInfo</param>
  /// <returns>JsonTypeInfo for the type, or null if not registered</returns>
  public static JsonTypeInfo? GetTypeInfoByName(string assemblyQualifiedName, JsonSerializerOptions options) {
    if (string.IsNullOrEmpty(assemblyQualifiedName)) {
      return null;
    }

    if (options == null) {
      return null;
    }

    // Use centralized type name normalization from EventTypeMatchingHelper
    var normalizedName = Messaging.EventTypeMatchingHelper.NormalizeTypeName(assemblyQualifiedName);

    var mappings = Volatile.Read(ref _typeNameSnapshot) ?? _freezeTypeNames();
    if (mappings.TryGetValue(normalizedName, out var entry)) {
      return entry.resolver.GetTypeInfo(entry.type, options);
    }

    return null;
  }

  /// <summary>
  /// The type a stored name (<c>Namespace.Type, Assembly</c>, short or full form) was registered under by a generated
  /// JSON context: the same lookup <see cref="GetTypeInfoByName"/> makes, without building metadata. No reflection.
  /// </summary>
  /// <param name="assemblyQualifiedName">The stored type name.</param>
  /// <param name="type">The registered type, or null when the name is empty or not registered.</param>
  /// <returns>True when the name is registered.</returns>
  /// <tests>tests/Whizbang.Core.Tests/Validation/GuidOrderingStreamIdByNameTests.cs:TheRegistry_ResolvesAStoredNameToItsTypeAsync</tests>
  /// <tests>tests/Whizbang.Core.Tests/Validation/GuidOrderingStreamIdByNameTests.cs:TheRegistry_DoesNotResolveAnEmptyOrUnknownNameAsync</tests>
  internal static bool TryGetTypeByName(string assemblyQualifiedName, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Type? type) {
    type = null;
    if (string.IsNullOrEmpty(assemblyQualifiedName)) {
      return false;
    }
    var mappings = Volatile.Read(ref _typeNameSnapshot) ?? _freezeTypeNames();
    if (!mappings.TryGetValue(Messaging.EventTypeMatchingHelper.NormalizeTypeName(assemblyQualifiedName), out var entry)) {
      return false;
    }
    type = entry.type;
    return true;
  }

  /// <summary>
  /// The one registered type whose name, with its assembly part cut off, is <paramref name="fullName"/>: what the type
  /// binder looks up when a sender's assembly name matches no registration (an assembly rename). No reflection: only
  /// names a generated JSON context registered are searched.
  /// </summary>
  /// <param name="fullName">A type's full name with no assembly part (<c>Namespace.Type</c>, generic arguments kept).</param>
  /// <param name="type">The registered type, or null when none, or more than one different type, has that full name.</param>
  /// <returns>True when exactly one type is registered under that full name.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/MultiPassMessageTypeBinderTests.cs:Bind_AssemblyNameWrong_HitsPass3Async</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/MultiPassMessageTypeBinderTests.cs:Bind_AFullNameTwoRegisteredTypesShare_IsAMissAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/MultiPassMessageTypeBinderTests.cs:Bind_ANameRegisteredAfterAnEarlierLookup_IsFoundByPass3Async</tests>
  internal static bool TryGetTypeByFullName(string fullName, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Type? type) {
    var index = Volatile.Read(ref _fullNameSnapshot) ?? _freezeFullNames();
    index.TryGetValue(fullName, out type);
    return type is not null;
  }

  /// <summary>
  /// The registered name (<c>Namespace.Type, Assembly</c>) a <c>$type</c> discriminator stands for. A discriminator is a
  /// full name without its assembly, nested types joined with <c>.</c>, so a former name is found by it too.
  /// </summary>
  /// <param name="discriminator">The discriminator as written.</param>
  /// <param name="registeredName">The registered name, or null when none, or more than one, has that full name.</param>
  /// <returns>True when exactly one name is registered under the discriminator.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/StoredTypeResolverTests.cs:ADiscriminator_FindsTheOneRegisteredNameItStandsForAsync</tests>
  internal static bool TryGetNameByDiscriminator(string discriminator, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? registeredName) {
    var index = Volatile.Read(ref _displayNameSnapshot) ?? _freezeDisplayNames();
    index.TryGetValue(discriminator, out registeredName);
    return registeredName is not null;
  }

  private static FrozenDictionary<string, string?> _freezeDisplayNames() {
    lock (_typeNameGate) {
      var byDisplayName = new Dictionary<string, string?>(StringComparer.Ordinal);
      foreach (var name in _typeNameMappings.Keys) {
        var displayName = Messaging.EventTypeMatchingHelper.ExtractTypeFullName(name).Replace('+', '.');
        byDisplayName[displayName] = byDisplayName.ContainsKey(displayName) ? null : name;
      }
      var snapshot = byDisplayName.ToFrozenDictionary(StringComparer.Ordinal);
      Volatile.Write(ref _displayNameSnapshot, snapshot);
      return snapshot;
    }
  }

  // Rebuilt under the gate, as _freezeTypeNames is, so it holds every registration completed before it
  private static FrozenDictionary<string, Type?> _freezeFullNames() {
    lock (_typeNameGate) {
      var byFullName = new Dictionary<string, Type?>(StringComparer.Ordinal);
      foreach (var (name, entry) in _typeNameMappings) {
        var fullName = Messaging.EventTypeMatchingHelper.ExtractTypeFullName(name);
        byFullName[fullName] = byFullName.TryGetValue(fullName, out var seen) && seen != entry.type ? null : entry.type;
      }
      var snapshot = byFullName.ToFrozenDictionary(StringComparer.Ordinal);
      Volatile.Write(ref _fullNameSnapshot, snapshot);
      return snapshot;
    }
  }

  /// <summary>
  /// Gets the count of registered resolvers (for diagnostics/testing).
  /// </summary>
  /// <tests>tests/Whizbang.Core.Tests/JsonContextRegistryTests.cs:RegisterConverter_WithConverterInstance_AddsToConverterCollectionAsync</tests>
  public static int RegisteredCount => _resolvers.Count;

  /// <summary>
  /// A number that advances on every registration of a context, a converter or a modifier, and
  /// holds still otherwise.
  /// </summary>
  /// <remarks>
  /// What lets a caller reuse a set of options built from this registry without either rebuilding
  /// per call, which throws the serializer's metadata cache away every time, or caching forever,
  /// which cannot resolve a type from an assembly whose contexts registered after the cache was
  /// built. Read it before building and compare it to that value later; a difference means rebuild.
  /// <para>
  /// A registration is counted only once it is visible. A build that reads the generation first and then
  /// reads the registry therefore includes every registration that generation counts; one it misses
  /// advances the generation when it lands, so options recorded against the earlier value are rebuilt
  /// rather than reused (#1900).
  /// </para>
  /// </remarks>
  /// <docs>extending/internals/json-serialization-customizations</docs>
  /// <tests>tests/Whizbang.Core.Tests/JsonContextRegistryGenerationTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Tests/Serialization/JsonContextRegistryPublicationTests.cs</tests>
  public static long Generation => Interlocked.Read(ref _publishedRegistrations);

  /// <summary>
  /// Gets the count of registered type name mappings (for diagnostics/testing).
  /// </summary>
  public static int RegisteredTypeNameCount => _typeNameMappings.Count;

  // ===========================
  // Polymorphic Interface Support
  // ===========================

  /// <summary>
  /// Thread-safe collection mapping base types to their derived types and discriminators.
  /// Populated via [ModuleInitializer] methods in each assembly.
  /// Used to build polymorphic JsonTypeInfo at runtime for interface types (IEvent, ICommand, IMessage).
  /// </summary>
  private static readonly ConcurrentDictionary<Type, ConcurrentBag<(Type derivedType, string discriminator)>> _derivedTypes = new();

  /// <summary>
  /// The polymorphic metadata built for each set of options. Held by the options themselves, so it is collected with
  /// them (#3253): a type info references its options and every type resolved through them, and keeping it by the options'
  /// hash code kept every set of options a process ever used, and let two sets with one hash code share an entry.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Component.Tests/Serialization/JsonContextRegistryRetentionTests.cs:OptionsNoOneHolds_AreCollected_WithEveryPolymorphicTypeInfoReadThroughThemAsync</tests>
  private static readonly ConditionalWeakTable<JsonSerializerOptions, PolymorphicTypeInfos> _polymorphicTypeInfos = [];

  private static PolymorphicTypeInfos _polymorphicTypeInfosOf(JsonSerializerOptions options) =>
    _polymorphicTypeInfos.GetValue(options, static _ => new PolymorphicTypeInfos());

  /// <summary>What the registry built for one set of options, each by the type it describes.</summary>
  private sealed class PolymorphicTypeInfos {
    /// <summary>The eager type infos the explicit <c>GetPolymorphic*TypeInfo</c> helpers build.</summary>
    public ConcurrentDictionary<Type, JsonTypeInfo> Eager { get; } = new();

    /// <summary>
    /// The resolver-supplied (lazy, cycle-safe) type infos. Kept apart from <see cref="Eager"/> because the resolver path
    /// must NOT force derived-type resolution; see <see cref="_createPolymorphicTypeInfoLazy{TBase}"/>.
    /// </summary>
    public ConcurrentDictionary<Type, JsonTypeInfo> Resolver { get; } = new();

    /// <summary>
    /// The top-level (envelope payload) counterpart of <see cref="Resolver"/>: the same lazy type infos, minus the
    /// <see cref="UnresolvedMessage"/> fallback for an unresolvable element.
    /// </summary>
    public ConcurrentDictionary<Type, JsonTypeInfo> StrictResolver { get; } = new();

    /// <summary>Whether each derived type's trial configure succeeded through these options.</summary>
    public ConcurrentDictionary<Type, bool> TrialResults { get; } = new();
  }

  /// <summary>
  /// Registers a derived type for polymorphic serialization.
  /// Called from [ModuleInitializer] methods in each assembly to register concrete types
  /// that implement IEvent, ICommand, or IMessage interfaces.
  /// </summary>
  /// <typeparam name="TBase">The base interface type (e.g., IEvent, ICommand)</typeparam>
  /// <typeparam name="TDerived">The concrete derived type implementing TBase</typeparam>
  /// <param name="discriminator">Optional type discriminator for JSON serialization. Defaults to type name.</param>
  public static void RegisterDerivedType<TBase, TDerived>(string? discriminator = null)
    where TDerived : TBase {
    var bag = _derivedTypes.GetOrAdd(typeof(TBase), _ => []);
    var actualDiscriminator = discriminator ?? TypeNameFormatter.SimpleName(typeof(TDerived));

    // Avoid duplicate registrations
    if (!bag.Any(x => x.derivedType == typeof(TDerived))) {
      bag.Add((typeof(TDerived), actualDiscriminator));
    }
  }

  /// <summary>
  /// Gets all registered derived types for a base type.
  /// Used for testing and diagnostics.
  /// </summary>
  /// <typeparam name="TBase">The base interface type (e.g., IEvent, ICommand)</typeparam>
  /// <returns>Collection of registered derived types</returns>
  public static IEnumerable<Type> GetRegisteredDerivedTypes<TBase>() {
    if (_derivedTypes.TryGetValue(typeof(TBase), out var bag)) {
      return [.. bag.Select(x => x.derivedType)];
    }
    return [];
  }

  /// <summary>
  /// Gets the discriminator for a specific derived type.
  /// Used for testing and diagnostics.
  /// </summary>
  /// <typeparam name="TBase">The base interface type</typeparam>
  /// <typeparam name="TDerived">The concrete derived type</typeparam>
  /// <returns>The discriminator string, or null if not registered</returns>
  public static string? GetDiscriminator<TBase, TDerived>()
    where TDerived : TBase {
    if (_derivedTypes.TryGetValue(typeof(TBase), out var bag)) {
      var (_, discriminator) = bag.FirstOrDefault(x => x.derivedType == typeof(TDerived));
      return discriminator;
    }
    return null;
  }

  /// <summary>
  /// Gets or creates a polymorphic JsonTypeInfo for an interface type at runtime.
  /// Aggregates all derived types registered from all assemblies.
  /// </summary>
  /// <typeparam name="TBase">The base interface type (e.g., IEvent, ICommand)</typeparam>
  /// <param name="options">JsonSerializerOptions to use for creating the type info</param>
  /// <returns>Polymorphic JsonTypeInfo for the interface, or null if no derived types are registered</returns>
  public static JsonTypeInfo<TBase>? GetPolymorphicTypeInfo<TBase>(JsonSerializerOptions options)
    where TBase : notnull {
    ArgumentNullException.ThrowIfNull(options);

    if (!_derivedTypes.TryGetValue(typeof(TBase), out var bag) || bag.IsEmpty) {
      return null;
    }

    var cached = _polymorphicTypeInfosOf(options).Eager.GetOrAdd(typeof(TBase), _ => _createPolymorphicTypeInfo<TBase>(options, bag));
    return (JsonTypeInfo<TBase>)cached;
  }

  /// <summary>
  /// Gets or creates a polymorphic JsonTypeInfo for List&lt;T&gt; where T is an interface type.
  /// </summary>
  /// <typeparam name="TBase">The base interface type (e.g., IEvent, ICommand)</typeparam>
  /// <param name="options">JsonSerializerOptions to use for creating the type info</param>
  /// <returns>JsonTypeInfo for List&lt;TBase&gt; with polymorphic element handling</returns>
  public static JsonTypeInfo<List<TBase>>? GetPolymorphicListTypeInfo<TBase>(JsonSerializerOptions options)
    where TBase : notnull {
    ArgumentNullException.ThrowIfNull(options);

    var elementTypeInfo = GetPolymorphicTypeInfo<TBase>(options);
    if (elementTypeInfo == null) {
      return null;
    }

    var cached = _polymorphicTypeInfosOf(options).Eager.GetOrAdd(typeof(List<TBase>), _ =>
      JsonMetadataServices.CreateListInfo<List<TBase>, TBase>(
        options,
        collectionInfo: new JsonCollectionInfoValues<List<TBase>> {
          ObjectCreator = () => [],
          ElementInfo = elementTypeInfo
        }));
    return (JsonTypeInfo<List<TBase>>)cached;
  }

  /// <summary>
  /// Gets or creates a polymorphic JsonTypeInfo for MessageEnvelope&lt;T&gt; where T is an interface type.
  /// </summary>
  /// <typeparam name="TBase">The base interface type (e.g., IEvent, ICommand)</typeparam>
  /// <param name="options">JsonSerializerOptions to use for creating the type info</param>
  /// <returns>JsonTypeInfo for MessageEnvelope&lt;TBase&gt; with polymorphic payload handling</returns>
  public static JsonTypeInfo<MessageEnvelope<TBase>>? GetPolymorphicEnvelopeTypeInfo<TBase>(JsonSerializerOptions options)
    where TBase : class {
    ArgumentNullException.ThrowIfNull(options);

    var payloadTypeInfo = GetPolymorphicTypeInfo<TBase>(options);
    if (payloadTypeInfo == null) {
      return null;
    }

    var cached = _polymorphicTypeInfosOf(options).Eager.GetOrAdd(typeof(MessageEnvelope<TBase>), _ =>
      _createPolymorphicEnvelopeTypeInfo<TBase>(options, payloadTypeInfo));
    return (JsonTypeInfo<MessageEnvelope<TBase>>)cached;
  }

  /// <summary>
  /// Creates a polymorphic JsonTypeInfo for an interface type with all registered derived types.
  /// Types that cannot be resolved (e.g., have unsupported property types) are skipped.
  /// </summary>
  private static JsonTypeInfo<TBase> _createPolymorphicTypeInfo<TBase>(
    JsonSerializerOptions _options,
    ConcurrentBag<(Type derivedType, string discriminator)> _derivedTypes)
    where TBase : notnull {
    // Create object info for interface (can't be instantiated directly)
    var objectInfo = new JsonObjectInfoValues<TBase> {
      ObjectCreator = null,
      ObjectWithParameterizedConstructorCreator = null,
      PropertyMetadataInitializer = _ => [],
      SerializeHandler = null
    };

    var jsonTypeInfo = JsonMetadataServices.CreateObjectInfo<TBase>(_options, objectInfo);

    // Configure polymorphism after creation
    jsonTypeInfo.PolymorphismOptions = new JsonPolymorphismOptions {
      TypeDiscriminatorPropertyName = "$type",
      UnknownDerivedTypeHandling = JsonUnknownDerivedTypeHandling.FallBackToNearestAncestor,
      IgnoreUnrecognizedTypeDiscriminators = true
    };

    // Filter out duplicate discriminators - keep only the first registration for each discriminator
    var seenDiscriminators = new HashSet<string>(StringComparer.Ordinal);

    foreach (var (derivedType, discriminator) in _derivedTypes.Distinct()) {
      // Skip duplicate discriminators to avoid "type discriminator is already specified" errors
      if (!seenDiscriminators.Add(discriminator)) {
        continue;
      }

      // Try to verify the type can be fully resolved and configured, skip if not
      try {
        // Get the type info and force full configuration by:
        // 1. Getting the type info
        // 2. Making it read-only (which triggers initial configuration)
        // 3. Accessing Properties to force property metadata resolution
        // This ensures any errors (e.g., unsupported property types like IReadOnlySet<string>)
        // are caught here rather than later when the polymorphism options are processed
        var derivedTypeInfo = _options.GetTypeInfo(derivedType);
        if (!derivedTypeInfo.IsReadOnly) {
          derivedTypeInfo.MakeReadOnly();
        }
        // Force property metadata resolution - this will throw if any property type can't be resolved
        _ = derivedTypeInfo.Properties;
        jsonTypeInfo.PolymorphismOptions.DerivedTypes.Add(new JsonDerivedType(derivedType, discriminator));
      } catch {
        // Skip types that can't be resolved (e.g., have unsupported property types)
        // This is expected in test assemblies where not all types have complete metadata
      }
    }

    return jsonTypeInfo;
  }

  /// <summary>
  /// Resolver that supplies a polymorphic <see cref="JsonTypeInfo"/> for the registered base
  /// interfaces (<c>IMessage</c>, <c>IEvent</c>, <c>ICommand</c>) through the options' resolver chain,
  /// so that NESTED interface-typed members round-trip — e.g. a composite event's inner-event
  /// <c>IMessage</c> list (<c>InnerEvents</c>), not only the explicit envelope payload handled by
  /// <see cref="GetPolymorphicEnvelopeTypeInfo{TBase}"/>.
  ///
  /// <para>Cycle-safe: the typeinfo is built WITHOUT forcing derived-type resolution
  /// (<see cref="_createPolymorphicTypeInfoLazy{TBase}"/>). The eager/forcing builder recurses on
  /// composites — a composite is itself an <c>IMessage</c> that contains <c>IMessage</c>, so forcing
  /// the composite's properties re-enters base resolution before the base typeinfo finishes building.
  /// The lazy builder adds derived types as <see cref="JsonDerivedType"/> without resolving them; STJ
  /// resolves each lazily at serialize time against the already-cached base typeinfo.</para>
  /// </summary>
  /// <tests>tests/Whizbang.Core.Tests/JsonContextRegistryTests.cs:MessageEnvelope_CompositePayload_RoundTripsWithInnerEventsIntactAsync</tests>
  private sealed class PolymorphicBaseTypeInfoResolver : IJsonTypeInfoResolver {
    public JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options) {
      // Explicit generic dispatch over the three known polymorphic base interfaces keeps this
      // AOT-safe (no MakeGenericMethod / reflection).
      if (type == typeof(global::Whizbang.Core.IMessage)) {
        return _getLazyPolymorphicTypeInfo<global::Whizbang.Core.IMessage>(options);
      }
      if (type == typeof(global::Whizbang.Core.IEvent)) {
        return _getLazyPolymorphicTypeInfo<global::Whizbang.Core.IEvent>(options);
      }
      if (type == typeof(global::Whizbang.Core.ICommand)) {
        return _getLazyPolymorphicTypeInfo<global::Whizbang.Core.ICommand>(options);
      }
      return null;
    }
  }

  /// <summary>
  /// Gets (cached) the lazy, cycle-safe polymorphic typeinfo for a registered base interface, or null
  /// if nothing is registered for it.
  /// </summary>
  /// <param name="options">The options the typeinfo binds to.</param>
  /// <param name="strict">True for a TOP-LEVEL payload (an envelope's), where an element whose type
  /// cannot be resolved must still fail loudly: the payload names the message itself, and a stand-in
  /// there would be a message nobody could handle. False for a NESTED member, where an unresolvable
  /// <c>IMessage</c> element reads as <see cref="UnresolvedMessage"/> (#915).</param>
  private static JsonTypeInfo? _getLazyPolymorphicTypeInfo<TBase>(JsonSerializerOptions options, bool strict = false)
    where TBase : notnull {
    if (!_derivedTypes.TryGetValue(typeof(TBase), out var bag) || bag.IsEmpty) {
      return null;
    }
    // Trial threads build throwaway placeholders bound to throwaway scratch options — never cache
    // them: a placeholder has no polymorphism, and nothing asks the scratch options again.
    if (_inTrialConfigure) {
      return _createPolymorphicTypeInfoLazy<TBase>(options, bag, strict);
    }
    var built = _polymorphicTypeInfosOf(options);
    var cache = strict ? built.StrictResolver : built.Resolver;
    return cache.GetOrAdd(typeof(TBase), _ => _createPolymorphicTypeInfoLazy<TBase>(options, bag, strict));
  }

  /// <summary>
  /// The object creator an unresolvable nested element falls back to: a <see cref="UnresolvedMessage"/>
  /// for <see cref="IMessage"/>, the base a composite's inner list is declared as, and nothing for the
  /// narrower bases, whose members name a specific kind of message and keep failing loudly.
  /// </summary>
  /// <remarks>
  /// STJ reads an element whose discriminator names no registered derived type as the base type
  /// (<see cref="JsonUnknownDerivedTypeHandling.FallBackToNearestAncestor"/>). An interface has no
  /// constructor, so without a creator that read throws for the WHOLE containing message.
  /// </remarks>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/CompositeUnresolvedInnerMessageTests.cs:Deserialize_InnerDiscriminatorUnresolvable_KeepsResolvableInnerEventsAsync</tests>
  private static Func<TBase>? _unresolvedElementCreator<TBase>(bool strict) where TBase : notnull =>
    !strict && typeof(TBase) == typeof(global::Whizbang.Core.IMessage)
      ? (Func<TBase>)(object)_createUnresolvedMessage
      : null;

  private static readonly Func<global::Whizbang.Core.IMessage> _createUnresolvedMessage = static () => new UnresolvedMessage();

  /// <summary>
  /// Gets the cycle-safe LAZY polymorphic typeinfo for a base interface, bound to the GIVEN options.
  /// Generated contexts use this for nested interface-typed members (a composite's inner
  /// <c>IMessage</c> list) so derived types registered by ANY assembly visible to the serializing
  /// options resolve. The context-bound eager properties bind to the owning context's OWN options,
  /// which can only resolve that assembly's types — a composite defined in one assembly carrying
  /// another assembly's events would silently serialize them as empty base objects.
  /// </summary>
  /// <docs>extending/internals/json-serialization-customizations</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/RedeliveryCompositeWireSerializationTests.cs</tests>
  public static JsonTypeInfo<TBase>? GetLazyPolymorphicTypeInfo<TBase>(JsonSerializerOptions options)
    where TBase : notnull {
    ArgumentNullException.ThrowIfNull(options);
    return (JsonTypeInfo<TBase>?)_getLazyPolymorphicTypeInfo<TBase>(options);
  }

  /// <summary>
  /// Lazy counterpart of <see cref="GetPolymorphicListTypeInfo{TBase}"/> bound to the given options —
  /// see <see cref="GetLazyPolymorphicTypeInfo{TBase}"/> for why generated contexts bind nested
  /// interface-typed members to the serializing options rather than their own.
  /// </summary>
  /// <docs>extending/internals/json-serialization-customizations</docs>
  public static JsonTypeInfo<List<TBase>>? GetLazyPolymorphicListTypeInfo<TBase>(JsonSerializerOptions options)
    where TBase : notnull {
    ArgumentNullException.ThrowIfNull(options);
    var elementTypeInfo = (JsonTypeInfo<TBase>?)_getLazyPolymorphicTypeInfo<TBase>(options);
    if (elementTypeInfo is null) {
      return null;
    }
    if (_inTrialConfigure) {
      // Trial threads: never cache scratch-bound typeinfos (see _getLazyPolymorphicTypeInfo).
      return JsonMetadataServices.CreateListInfo<List<TBase>, TBase>(
        options,
        collectionInfo: new JsonCollectionInfoValues<List<TBase>> {
          ObjectCreator = () => [],
          ElementInfo = elementTypeInfo
        });
    }
    var cached = _polymorphicTypeInfosOf(options).Resolver.GetOrAdd(typeof(List<TBase>), _ =>
      JsonMetadataServices.CreateListInfo<List<TBase>, TBase>(
        options,
        collectionInfo: new JsonCollectionInfoValues<List<TBase>> {
          ObjectCreator = () => [],
          ElementInfo = elementTypeInfo
        }));
    return (JsonTypeInfo<List<TBase>>)cached;
  }

  /// <summary>
  /// Lazy counterpart of <see cref="GetPolymorphicEnvelopeTypeInfo{TBase}"/> bound to the given
  /// options — see <see cref="GetLazyPolymorphicTypeInfo{TBase}"/>.
  /// </summary>
  /// <docs>extending/internals/json-serialization-customizations</docs>
  public static JsonTypeInfo<MessageEnvelope<TBase>>? GetLazyPolymorphicEnvelopeTypeInfo<TBase>(JsonSerializerOptions options)
    where TBase : class {
    ArgumentNullException.ThrowIfNull(options);
    // Strict: the payload names the message itself, so an unknown one must not become a stand-in.
    var payloadTypeInfo = (JsonTypeInfo<TBase>?)_getLazyPolymorphicTypeInfo<TBase>(options, strict: true);
    if (payloadTypeInfo is null) {
      return null;
    }
    if (_inTrialConfigure) {
      // Trial threads: never cache scratch-bound typeinfos (see _getLazyPolymorphicTypeInfo).
      return _createPolymorphicEnvelopeTypeInfo<TBase>(options, payloadTypeInfo);
    }
    var cached = _polymorphicTypeInfosOf(options).Resolver.GetOrAdd(typeof(MessageEnvelope<TBase>), _ =>
      _createPolymorphicEnvelopeTypeInfo<TBase>(options, payloadTypeInfo));
    return (JsonTypeInfo<MessageEnvelope<TBase>>)cached;
  }

  /// <summary>
  /// Builds a polymorphic typeinfo for an interface base WITHOUT forcing derived-type resolution.
  /// This is the cycle-safe counterpart to <see cref="_createPolymorphicTypeInfo{TBase}"/>: it does
  /// not call <c>options.GetTypeInfo(derivedType)</c> / <c>MakeReadOnly</c> / <c>Properties</c> during
  /// construction, so building the base typeinfo never re-enters resolution for a nested member of the
  /// same base (the composite-contains-IMessage cycle). STJ resolves each derived type lazily when it
  /// first encounters that discriminator. AOT-safe — pure metadata, no reflection.
  /// </summary>
  private static JsonTypeInfo<TBase> _createPolymorphicTypeInfoLazy<TBase>(
    JsonSerializerOptions options,
    ConcurrentBag<(Type derivedType, string discriminator)> derivedTypes,
    bool strict)
    where TBase : notnull {
    var objectInfo = new JsonObjectInfoValues<TBase> {
      ObjectCreator = _unresolvedElementCreator<TBase>(strict),
      ObjectWithParameterizedConstructorCreator = null,
      PropertyMetadataInitializer = _ => [],
      SerializeHandler = null
    };

    var jsonTypeInfo = JsonMetadataServices.CreateObjectInfo<TBase>(options, objectInfo);

    // On a TRIAL thread, a nested polymorphic base is an INERT PLACEHOLDER — no PolymorphismOptions
    // at all. STJ eagerly configures every derived type when it finalizes a polymorphic base, so a
    // populated nested base would drag every OTHER candidate's property graph into this candidate's
    // trial (a composite carrying an IMessage list would be blamed for a sibling's defect), and STJ
    // rejects an EMPTY PolymorphismOptions outright. A plain zero-property object typeinfo configures
    // cleanly, so the candidate's OWN closure is exactly what the trial validates. The placeholder
    // never escapes: trials run on a dedicated thread (see _survivesTrialConfigure), so thread-static
    // caches that captured it die with the thread.
    if (_inTrialConfigure) {
      return jsonTypeInfo;
    }

    jsonTypeInfo.PolymorphismOptions = new JsonPolymorphismOptions {
      TypeDiscriminatorPropertyName = "$type",
      UnknownDerivedTypeHandling = JsonUnknownDerivedTypeHandling.FallBackToNearestAncestor,
      IgnoreUnrecognizedTypeDiscriminators = true
    };

    var seenDiscriminators = new HashSet<string>(StringComparer.Ordinal);
    foreach (var (derivedType, discriminator) in derivedTypes.Distinct()) {
      if (!seenDiscriminators.Add(discriminator)) {
        continue;
      }
      // Skip derived types that no registered context can provide a JsonTypeInfo for. STJ finalizes a
      // polymorphic typeinfo by resolving ALL its derived types, so an unresolvable one would throw
      // NotSupportedException for the whole base (not just that type). This mirrors the forcing
      // builder's skip — but the check is RESOLUTION-FREE: it asks each source-gen context for the
      // type's pre-built metadata, which does NOT resolve the type's nested members, so it never
      // recurses into a same-base member (the composite-contains-IMessage cycle) and never makes the
      // in-progress base typeinfo read-only.
      if (!_isResolvableByRegisteredContext(derivedType, options)) {
        continue;
      }
      // QUARANTINE (observed live): a derived type can RESOLVE (root metadata exists) yet fail to
      // CONFIGURE — a property whose type no context holds metadata for. STJ configures a
      // polymorphic typeinfo by configuring every derived type's property graph, so one such type
      // fails the first serialize of EVERY message on this options: an entire fleet's repair
      // publishing went dark because one contract event carried a HashSet property. Trial-configure
      // each candidate in isolation and skip (loudly, via QuarantinedDerivedTypes) the ones that
      // cannot configure — one bad contract type degrades that type, never the wire.
      if (!_survivesTrialConfigure(derivedType, typeof(TBase), options)) {
        continue;
      }
      // No forcing here — adding a JsonDerivedType does not resolve the derived type's typeinfo, so
      // this cannot recurse into nested same-base members. STJ resolves it lazily on first use.
      jsonTypeInfo.PolymorphismOptions.DerivedTypes.Add(new JsonDerivedType(derivedType, discriminator));
    }

    return jsonTypeInfo;
  }

  /// <summary>One quarantined polymorphic derived type: registered on <see cref="BaseType"/> but
  /// excluded from serialization because its property graph cannot configure.</summary>
  /// <param name="DerivedType">The excluded concrete type.</param>
  /// <param name="BaseType">The polymorphic base it was registered under.</param>
  /// <param name="Reason">The configure failure, verbatim — it names the missing metadata.</param>
  /// <docs>extending/internals/json-serialization-customizations</docs>
  public sealed record QuarantinedDerivedType(Type DerivedType, Type BaseType, string Reason);

  // By type pair, not by options: the reading names the contract that cannot configure, once, however many options meet it.
  private static readonly ConcurrentDictionary<(Type derivedType, Type baseType), QuarantinedDerivedType> _quarantined = new();

  [ThreadStatic]
  private static bool _inTrialConfigure;

  /// <summary>
  /// Puts the calling thread into trial-configure mode until the returned scope is disposed.
  /// </summary>
  /// <remarks>
  /// The flag is thread-static and production sets it only on the private thread
  /// <see cref="_survivesTrialConfigure"/> spins. That thread configures a candidate and never
  /// serializes anything, so the scratch-bound metadata the trial branches build — including the
  /// list metadata's object creator — is constructed and then thrown away without ever running.
  /// Internal so those branches can be driven directly: a trial that produced metadata which
  /// cannot materialize a list would pass its candidate and fail later, on the wire.
  /// </remarks>
  internal static IDisposable EnterTrialConfigureForTests() {
    var previous = _inTrialConfigure;
    _setTrialConfigure(true);
    return new TrialConfigureScope(previous);
  }

  private static void _setTrialConfigure(bool value) => _inTrialConfigure = value;

  // Equal to no other, whatever it wraps.
  private sealed class TrialResolver(IJsonTypeInfoResolver inner) : IJsonTypeInfoResolver {
    public JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options) => inner.GetTypeInfo(type, options);
  }

  private sealed class TrialConfigureScope(bool previous) : IDisposable {
    private readonly bool _previous = previous;

    public void Dispose() => _setTrialConfigure(_previous);
  }

  /// <summary>
  /// Every derived type currently excluded from polymorphic serialization because its property
  /// graph cannot configure (missing source-generated metadata for a property type). Empty in a
  /// healthy deployment — a non-empty reading names a contract defect precisely, instead of the
  /// whole wire failing with a generic serializer error.
  /// </summary>
  /// <docs>extending/internals/json-serialization-customizations</docs>
  public static IReadOnlyCollection<QuarantinedDerivedType> QuarantinedDerivedTypes => [.. _quarantined.Values];

  /// <summary>
  /// Trial-configures <paramref name="derivedType"/> on SCRATCH options sharing this options'
  /// resolver chain, on a dedicated thread. The trial flag makes nested polymorphic bases build as
  /// inert placeholders (no polymorphism) during the trial, so each candidate's OWN property closure
  /// is what gets validated — a composite carrying an <c>IMessage</c> list neither recurses into
  /// other candidates nor gets blamed for a sibling's defect. The dedicated thread discards the
  /// thread-static typeinfo caches the trial seeds. Results are cached per (type, options).
  /// </summary>
  private static bool _survivesTrialConfigure(Type derivedType, Type baseType, JsonSerializerOptions options) {
    var trialResults = _polymorphicTypeInfosOf(options).TrialResults;
    if (trialResults.TryGetValue(derivedType, out var cached)) {
      return cached;
    }
    // The trial runs on a DEDICATED thread, for isolation, not parallelism. Source-generated
    // contexts memoize resolved typeinfos in [ThreadStatic] caches keyed by TYPE alone — a trial on
    // the caller's thread would seed those caches with typeinfos bound to the throwaway scratch
    // options (including the inert placeholder bases), and the REAL configure on the same thread
    // would then pick them up. On a private thread every such cache dies with the thread, and the
    // trial flag (also [ThreadStatic]) scopes the placeholder behavior to the trial alone.
    Exception? failure = null;
    var trial = new Thread(() => {
      try {
        _inTrialConfigure = true;
        // Read-only is load-bearing: on a MUTABLE options GetTypeInfo takes STJ's resolveIfMutable
        // path, which resolves WITHOUT configuring — the property graph never gets walked and every
        // trial vacuously passes. Only the read-only path runs EnsureConfigured, which is exactly
        // the work STJ does when finalizing the real polymorphic typeinfo.
        var scratch = new JsonSerializerOptions(options);
        // A resolver of its own is ALSO load-bearing: STJ pools caching contexts keyed by options EQUALITY, and a plain copy
        // is equal to its source — the trial would share the REAL options' cache, deadlocking against the in-flight base
        // build on the caller thread (which is Join-ing this one) and publishing trial placeholders into the real cache.
        // Combine is not enough: given one resolver, as a chain with a modifier on it is, it returns that one.
        scratch.TypeInfoResolver = new TrialResolver(scratch.TypeInfoResolver!);
        scratch.MakeReadOnly();
        _ = scratch.GetTypeInfo(derivedType);
      } catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException) {
        failure = ex;
      }
    }) {
      IsBackground = true,
      Name = "whizbang-json-trial-configure"
    };
    trial.Start();
    trial.Join();

    var survives = failure is null;
    if (failure is not null) {
      _quarantined.TryAdd((derivedType, baseType),
        new QuarantinedDerivedType(derivedType, baseType, failure.Message));
    }
    trialResults.TryAdd(derivedType, survives);
    return survives;
  }

  /// <summary>
  /// Returns true if THIS options' resolver chain provides a <see cref="JsonTypeInfo"/> for
  /// <paramref name="type"/>. Checks <c>options.TypeInfoResolver</c> (the snapshot the options was
  /// built with) rather than the live <c>_resolvers</c> queue — they can diverge under concurrent
  /// registration, and a type "resolvable" only in the live queue (but absent from this options'
  /// snapshot) would be added and then throw when STJ finalizes the polymorphic typeinfo.
  ///
  /// <para>Resolution-free with respect to the type's members: for a concrete derived type the base
  /// resolver returns null immediately and the source-gen context returns the pre-built metadata
  /// object without resolving nested property typeinfos — so this never re-enters the polymorphic
  /// base resolver (no recursion) and never finalizes the in-progress base typeinfo (no read-only
  /// races).</para>
  /// </summary>
  private static bool _isResolvableByRegisteredContext(Type type, JsonSerializerOptions options) {
    try {
      return options.TypeInfoResolver?.GetTypeInfo(type, options) is not null;
    } catch (NotSupportedException) {
      return false;
    }
  }

  /// <summary>
  /// Creates a polymorphic JsonTypeInfo for MessageEnvelope&lt;T&gt; with polymorphic payload.
  /// </summary>
  /// <remarks>
  /// This shape names its members by their CLR names (<c>MessageId</c>, <c>Payload</c>, ...), not the wire
  /// names the attribute-honoring envelope writes, so it is not the transport wire; it serves the
  /// interface-typed envelope (<c>MessageEnvelope&lt;IEvent&gt;</c> and kin) wherever a resolver is asked
  /// for one. It names every field the envelope carries, because hand-built metadata silently drops whatever
  /// it does not name on each round trip: the producer's origin and causality (#1029), the version and
  /// dispatch context, the directed target, the state-only and repaired markers and the priority. Fields absent from an
  /// older body bind to their unstamped defaults (version 1, the v1 dispatch context, an empty origin).
  /// </remarks>
  /// <tests>tests/Whizbang.Core.Tests/Serialization/PolymorphicEnvelopeOriginTests.cs</tests>
  private static JsonTypeInfo<MessageEnvelope<TBase>> _createPolymorphicEnvelopeTypeInfo<TBase>(
    JsonSerializerOptions _options,
    JsonTypeInfo<TBase> _payloadTypeInfo)
    where TBase : class {
    var properties = new JsonPropertyInfo[] {
      _createProperty<ValueObjects.MessageId, MessageEnvelope<TBase>>(_options, "MessageId", obj => obj.MessageId, null),
      // CRITICAL: Use the polymorphic type info for the Payload property
      _createPropertyWithTypeInfo(_options, "Payload", (MessageEnvelope<TBase> obj) => obj.Payload, _payloadTypeInfo),
      _createProperty<List<MessageHop>, MessageEnvelope<TBase>>(_options, "Hops", obj => obj.CopyHops(), null),
      // Priority step 1: omitted when zero, like the attribute-honoring shape.
      _createProperty<int, MessageEnvelope<TBase>>(_options, "Priority", obj => obj.Priority, (obj, value) => obj.Priority = value),
      _createProperty<string?, MessageEnvelope<TBase>>(_options, "Target", obj => obj.Target, (obj, value) => obj.Target = value),
      _createProperty<bool, MessageEnvelope<TBase>>(_options, "StateOnly", obj => obj.StateOnly, (obj, value) => obj.StateOnly = value),
      // #2273: a repaired child's receptor restriction, omitted when false like the state-only marker.
      _createProperty<bool, MessageEnvelope<TBase>>(_options, "Repaired", obj => obj.Repaired, (obj, value) => obj.Repaired = value),
      _createProperty<int, MessageEnvelope<TBase>>(_options, "Version", obj => obj.Version, null),
      _createProperty<MessageDispatchContext, MessageEnvelope<TBase>>(_options, "DispatchContext", obj => obj.DispatchContext, null),
      _createProperty<Guid, MessageEnvelope<TBase>>(_options, "SourceServiceId", obj => obj.SourceServiceId, null),
      _createProperty<long, MessageEnvelope<TBase>>(_options, "SourceCommitSequence", obj => obj.SourceCommitSequence, null),
      _createProperty<Guid?, MessageEnvelope<TBase>>(_options, "CausedByServiceId", obj => obj.CausedByServiceId, null),
      _createProperty<long?, MessageEnvelope<TBase>>(_options, "CausedByCommitSequence", obj => obj.CausedByCommitSequence, null),
      // #1627: an order-critical event's predecessor, omitted when null like the attribute-honoring shape.
      _createProperty<long?, MessageEnvelope<TBase>>(_options, "PredecessorCommitSequence", obj => obj.PredecessorCommitSequence, null),
      _createProperty<string?, MessageEnvelope<TBase>>(_options, "PredecessorType", obj => obj.PredecessorType, null),
      // #2800: the event's version at its origin, omitted when null like the attribute-honoring shape.
      _createProperty<long?, MessageEnvelope<TBase>>(_options, "SourceStreamVersion", obj => obj.SourceStreamVersion, null),
      // #2832: the fingerprint of the inputs a derived id came from, omitted when null like the attribute-honoring shape.
      _createProperty<int?, MessageEnvelope<TBase>>(_options, "DerivationFingerprint", obj => obj.DerivationFingerprint, null),
      // #3216: an ordinary composite's child positions by ordinal, omitted when null like the attribute-honoring shape.
      _createProperty<List<long>?, MessageEnvelope<TBase>>(_options, "InnerSourceCommitSequences", obj => obj.InnerSourceCommitSequences, null),
      _createProperty<List<long>?, MessageEnvelope<TBase>>(_options, "InnerSourceStreamVersions", obj => obj.InnerSourceStreamVersions, null),
      // #3372: which version of which message the payload is, omitted when null like the attribute-honoring shape.
      _createProperty<MessageContractStamp?, MessageEnvelope<TBase>>(_options, "Contract", obj => obj.Contract, null),
    };
    properties[3].ShouldSerialize = static (_, value) => value is int priority && priority != 0;
    properties[4].ShouldSerialize = static (_, value) => value is not null;
    properties[5].ShouldSerialize = static (_, value) => value is true;
    properties[6].ShouldSerialize = static (_, value) => value is true;
    properties[13].ShouldSerialize = static (_, value) => value is not null;
    properties[14].ShouldSerialize = static (_, value) => value is not null;
    properties[15].ShouldSerialize = static (_, value) => value is not null;
    properties[16].ShouldSerialize = static (_, value) => value is not null;
    properties[17].ShouldSerialize = static (_, value) => value is not null;
    properties[18].ShouldSerialize = static (_, value) => value is not null;
    properties[19].ShouldSerialize = static (_, value) => value is not null;

    // Constructor parameters for deserialization. Version and DispatchContext bind through the constructor
    // (which supplies the v1 dispatch context when absent); the origin and causality pairs are init-only
    // member initializers of the same call.
    var ctorParams = new JsonParameterInfoValues[] {
      _ctorParam("MessageId", typeof(ValueObjects.MessageId), 0),
      _ctorParam("Payload", typeof(TBase), 1),
      _ctorParam("Hops", typeof(List<MessageHop>), 2),
      new() { Name = "Version", ParameterType = typeof(int), Position = 3, HasDefaultValue = true, DefaultValue = 1 },
      _ctorParam("DispatchContext", typeof(MessageDispatchContext), 4),
      _ctorParam("SourceServiceId", typeof(Guid), 5),
      _ctorParam("SourceCommitSequence", typeof(long), 6),
      _ctorParam("CausedByServiceId", typeof(Guid?), 7),
      _ctorParam("CausedByCommitSequence", typeof(long?), 8),
      _ctorParam("PredecessorCommitSequence", typeof(long?), 9),
      _ctorParam("PredecessorType", typeof(string), 10),
      _ctorParam("SourceStreamVersion", typeof(long?), 11),
      _ctorParam("DerivationFingerprint", typeof(int?), 12),
      _ctorParam("InnerSourceCommitSequences", typeof(List<long>), 13),
      _ctorParam("InnerSourceStreamVersions", typeof(List<long>), 14),
      _ctorParam("Contract", typeof(MessageContractStamp), 15),
    };

    var objectInfo = new JsonObjectInfoValues<MessageEnvelope<TBase>> {
      ObjectCreator = null,
      ObjectWithParameterizedConstructorCreator = args => new MessageEnvelope<TBase>(
        (ValueObjects.MessageId)args[0],
        (TBase)args[1],
        (List<MessageHop>)args[2],
        (int)args[3],
        (MessageDispatchContext?)args[4]) {
        SourceServiceId = (Guid)args[5],
        SourceCommitSequence = (long)args[6],
        CausedByServiceId = (Guid?)args[7],
        CausedByCommitSequence = (long?)args[8],
        PredecessorCommitSequence = (long?)args[9],
        PredecessorType = (string?)args[10],
        SourceStreamVersion = (long?)args[11],
        DerivationFingerprint = (int?)args[12],
        InnerSourceCommitSequences = (List<long>?)args[13],
        InnerSourceStreamVersions = (List<long>?)args[14],
        Contract = (MessageContractStamp?)args[15],
      },
      ConstructorParameterMetadataInitializer = () => ctorParams,
      PropertyMetadataInitializer = _ => properties
    };

    return JsonMetadataServices.CreateObjectInfo<MessageEnvelope<TBase>>(_options, objectInfo);
  }

  private static JsonParameterInfoValues _ctorParam(string name, Type type, int position) => new() {
    Name = name,
    ParameterType = type,
    Position = position,
    HasDefaultValue = false,
    DefaultValue = null
  };

  /// <summary>
  /// Helper to create a JsonPropertyInfo without requiring typed JsonTypeInfo.
  /// Uses options to resolve the property's type info.
  /// </summary>
  private static JsonPropertyInfo _createProperty<TProperty, TDeclaringType>(
    JsonSerializerOptions _options,
    string _propertyName,
    Func<TDeclaringType, TProperty> _getter,
    Action<TDeclaringType, TProperty>? _setter) {
    var propertyInfo = new JsonPropertyInfoValues<TProperty> {
      IsProperty = true,
      IsPublic = true,
      IsVirtual = false,
      DeclaringType = typeof(TDeclaringType),
      Getter = obj => _getter((TDeclaringType)obj),
      Setter = _setter != null ? (obj, value) => _setter((TDeclaringType)obj, value!) : null,
      JsonPropertyName = _propertyName,
      PropertyName = _propertyName
    };

    return JsonMetadataServices.CreatePropertyInfo<TProperty>(_options, propertyInfo);
  }

  /// <summary>
  /// Helper to create a JsonPropertyInfo with a specific JsonTypeInfo.
  /// This is critical for polymorphic properties where we need to use
  /// a custom polymorphic type info instead of the default.
  /// </summary>
  /// <remarks>
  /// No setter parameter: the only property built this way is the envelope's payload, which is a
  /// constructor parameter rather than a settable member. A setter hook here would be metadata
  /// nothing could ever invoke.
  /// </remarks>
  private static JsonPropertyInfo _createPropertyWithTypeInfo<TProperty, TDeclaringType>(
    JsonSerializerOptions _options,
    string _propertyName,
    Func<TDeclaringType, TProperty> _getter,
    JsonTypeInfo<TProperty> _propertyTypeInfo) {
    var propertyInfo = new JsonPropertyInfoValues<TProperty> {
      IsProperty = true,
      IsPublic = true,
      IsVirtual = false,
      DeclaringType = typeof(TDeclaringType),
      Getter = obj => _getter((TDeclaringType)obj),
      Setter = null,
      JsonPropertyName = _propertyName,
      PropertyName = _propertyName,
      PropertyTypeInfo = _propertyTypeInfo // CRITICAL: Use the custom polymorphic type info
    };

    return JsonMetadataServices.CreatePropertyInfo<TProperty>(_options, propertyInfo);
  }
}

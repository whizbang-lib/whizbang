// Template snippets for EF Core entity configuration generation.
// These are valid C# method bodies containing #region blocks that get extracted
// and used as templates during code generation.

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Lenses;
using Whizbang.Data.Schema;

namespace Whizbang.Generators.Templates.Snippets;

/// <summary>
/// Contains template snippets for EF Core entity configuration generation.
/// Each #region contains a code snippet that gets extracted and has placeholders replaced.
/// </summary>
public class EFCoreSnippets {

  /// <summary>
  /// Configuration for a PerspectiveRow&lt;TModel&gt; entity.
  /// Placeholders: __MODEL_TYPE__, __TABLE_NAME__, __SCHEMA__
  /// </summary>
  public void PerspectiveEntityConfiguration(ModelBuilder modelBuilder) {
    #region PERSPECTIVE_ENTITY_CONFIG_SNIPPET
    // PerspectiveRow<__MODEL_TYPE__>
    // Schema is set via HasDefaultSchema() - do NOT pass schema parameter to ToTable()
    modelBuilder.Entity<PerspectiveRow<__MODEL_TYPE__>>(entity => {
      // The read model's store (#2773): the framework creates it, so a consumer's own migrations leave it alone.
      entity.ToTable("__STORE_NAME__", t => t.ExcludeFromMigrations());
      entity.HasKey(e => e.Id);

      // Primary key
      // upstream-workaround: dotnet/efcore#40022. Every member of the generic row is reached through its property: through a
      // backing field, EF Core's query precompiler names an accessor after the generic type, with a backtick, and the
      // precompiled code of a native AOT build does not compile. Per member, never model-wide (#3176).
      entity.Property(e => e.Id).HasColumnName("id").UsePropertyAccessMode(global::Microsoft.EntityFrameworkCore.PropertyAccessMode.Property);

      // JSONB columns - EF Core 10 ComplexProperty().ToJson() for full LINQ support
      //
      // All columns use ComplexProperty().ToJson() for:
      //   - Full LINQ query support (Where, OrderBy, Select on nested properties)
      //   - Collection queries (Any, Contains, Count)
      //   - String methods (Contains, StartsWith)
      //
      // Dictionary<K,V>, IDictionary<K,V> and IReadOnlyDictionary<K,V> members, at any depth, are stored as
      // arrays of key/value objects ([{"Key":..,"Value":..}]) by the type mapping the Whizbang options extension
      // adds (#1911); nothing is configured for them here. See DictionaryMemberTypeMapping.
      //
      // Prerequisites (implemented in Whizbang):
      //   1. WhizbangId types store Guid directly (not TrackedGuid) for simple EF Core construction
      //   2. PerspectiveScope.Extensions uses List<ScopeExtension> instead of Dictionary
      //   3. Custom principal filtering translators for AllowedPrincipals queries
      //
      // Dates, times and durations inside the document store as numbers rather than renderings, so
      // their extraction reaches an immutable cast and can carry an index. Nothing is configured
      // for that here: the convention every generated context carries converts every temporal
      // Entity Framework maps, inherited, nested and collection-element ones included. See
      // CanonicalTemporalConvention.
      entity.ComplexProperty(e => e.Data, d => {
        d.ToJson("data");
        d.UsePropertyAccessMode(global::Microsoft.EntityFrameworkCore.PropertyAccessMode.Property);
        // Promoted jsonb fields are columns, read back by the hydrators, and are not mapped in the document.
        /*__DATA_EXCLUSIONS__*/
        // upstream-workaround: dotnet/efcore#40023. Each collection with a setter is filled through its property: through
        // its backing field, EF Core's query precompiler declares a by-value field accessor for a List<T>, which throws
        // when a native AOT build first reads it. WHIZ206 asks for a setter on a collection that has none.
        /*__DATA_PROPERTY_ACCESS__*/
      });
      entity.ComplexProperty(e => e.Metadata, m => {
        m.ToJson("metadata");
        m.UsePropertyAccessMode(global::Microsoft.EntityFrameworkCore.PropertyAccessMode.Property);
      });
      // upstream-workaround: dotnet/efcore#40026. The scope's extensions are a JSON complex collection, which EF Core
      // before 12 cannot read in a native AOT executable, so the library maps the scope as one converted jsonb value, on
      // every build: one storage and query shape for native and JIT (#3297). See PerspectiveScopeMapping for what to
      // re-evaluate when EF Core ships the fix.
      global::Whizbang.Data.EFCore.Postgres.Perspectives.PerspectiveScopeMapping.Map(entity);

      // System fields
      entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired().UsePropertyAccessMode(global::Microsoft.EntityFrameworkCore.PropertyAccessMode.Property);
      entity.Property(e => e.UpdatedAt).HasColumnName("updated_at").IsRequired().UsePropertyAccessMode(global::Microsoft.EntityFrameworkCore.PropertyAccessMode.Property);
      entity.Property(e => e.Version).HasColumnName("version").IsRequired().UsePropertyAccessMode(global::Microsoft.EntityFrameworkCore.PropertyAccessMode.Property);
      // Nullable TTL-row expiry (E2-4d) as a SHADOW property (no CLR property on PerspectiveRow — see the note
      // there). NULL = never expires. The upsert stamps it for TtlRow perspectives; lens/reaper read it.
      entity.Property<global::System.DateTime?>("expires_at").HasColumnName("expires_at");

      // Indexes
      entity.HasIndex(e => e.CreatedAt);

      // GIN indexes for JSONB columns are automatically created by EFCoreServiceRegistrationGenerator
      // in the generated _generatePerspectiveTablesSchema() method.
      //
      // CAUTION (see issue #753): a GIN index with the default jsonb_ops answers the containment and
      // existence operators (@>, <@, ?, ?|, ?&, @?, @@) and NOTHING ELSE. In particular it does NOT
      // serve path extraction (-> and ->>), which is what every query this stack generates compiles
      // to, because ComplexProperty().ToJson() makes a property comparison a text extraction with a
      // cast. So these indexes are currently unreachable from the lens: they are maintained on every
      // upsert and never scanned. PerspectiveSqlShapeTests pins both halves of that statement.
      //
      // The index that DOES serve a filtered field is an expression index on the extraction itself,
      // for example (((data ->> 'TenantId')::uuid)), or promotion to a real column with
      // [PhysicalField] plus [Indexed]. Note that text-to-timestamp casts are STABLE rather than
      // IMMUTABLE, so date and time fields cannot be expression-indexed and need the column.
      //
      // EF Core doesn't support HasIndex on ComplexProperty directly (GitHub #28605),
      // so we generate the indexes via SQL in the schema creation script.

      // Physical fields (shadow properties for database columns)
__PHYSICAL_FIELD_CONFIGS__
    });
    #endregion
  }



  /// <summary>
  /// Configuration for a PerspectiveRow&lt;TModel&gt; entity with polymorphic types.
  /// Uses Property().HasColumnType("jsonb") instead of ComplexProperty().ToJson() to allow
  /// System.Text.Json polymorphic serialization to handle abstract types.
  /// Placeholders: __MODEL_TYPE__, __TABLE_NAME__, __SCHEMA__
  /// </summary>
  public void PerspectiveEntityConfigurationPolymorphic(ModelBuilder modelBuilder) {
    #region PERSPECTIVE_ENTITY_CONFIG_POLYMORPHIC_SNIPPET
    // PerspectiveRow<__MODEL_TYPE__> - POLYMORPHIC MODEL
    // Uses Property().HasColumnType("jsonb") for System.Text.Json polymorphic serialization
    // This allows abstract types with [JsonPolymorphic] to work correctly
    modelBuilder.Entity<PerspectiveRow<__MODEL_TYPE__>>(entity => {
      // The read model's store (#2773): the framework creates it, so a consumer's own migrations leave it alone.
      entity.ToTable("__STORE_NAME__", t => t.ExcludeFromMigrations());
      entity.HasKey(e => e.Id);

      // Primary key
      // upstream-workaround: dotnet/efcore#40022. Every member of the generic row is reached through its property: through a
      // backing field, EF Core's query precompiler names an accessor after the generic type, with a backtick, and the
      // precompiled code of a native AOT build does not compile. Per member, never model-wide (#3176).
      entity.Property(e => e.Id).HasColumnName("id").UsePropertyAccessMode(global::Microsoft.EntityFrameworkCore.PropertyAccessMode.Property);

      // JSONB columns - Using Property().HasColumnType("jsonb") for polymorphic support
      //
      // Unlike ComplexProperty().ToJson(), this approach:
      //   - Allows System.Text.Json polymorphic serialization ([JsonPolymorphic], [JsonDerivedType])
      //   - Supports abstract types in the model hierarchy
      //   - Uses JsonContextRegistry for serialization options
      //
      // IMPORTANT: Queries on nested JSON properties require explicit JSON path operators
      // or use of the polymorphic query extensions (WherePolymorphic, As<TDerived>).
      //
      // For type-based queries, use physical discriminator columns marked with
      // [PolymorphicDiscriminator] for efficient indexed queries.
      //
      // Bound to the persistence profile explicitly, through the same options the upsert writes
      // with. Left to the data source's JSON options the document would be read under the default
      // profile, whose date reader takes a rendering, and every row holding a canonical number
      // would be unreadable. The data source cannot change profile: the outbox, inbox and event
      // store metadata read through it in the wire's form. See PerspectiveDocumentSerialization.
      entity.Property(e => e.Data).HasColumnName("data").HasColumnType("jsonb")
        .HasConversion(global::Whizbang.Data.EFCore.Postgres.Perspectives.PerspectiveDocumentSerialization.ConverterFor<__MODEL_TYPE__>()).UsePropertyAccessMode(global::Microsoft.EntityFrameworkCore.PropertyAccessMode.Property);
      entity.Property(e => e.Metadata).HasColumnName("metadata").HasColumnType("jsonb")
        .HasConversion(global::Whizbang.Data.EFCore.Postgres.Perspectives.PerspectiveDocumentSerialization.ConverterFor<global::Whizbang.Core.Lenses.PerspectiveMetadata>()).UsePropertyAccessMode(global::Microsoft.EntityFrameworkCore.PropertyAccessMode.Property);
      entity.Property(e => e.Scope).HasColumnName("scope").HasColumnType("jsonb")
        .HasConversion(global::Whizbang.Data.EFCore.Postgres.Perspectives.PerspectiveDocumentSerialization.ConverterFor<global::Whizbang.Core.Lenses.PerspectiveScope>()).UsePropertyAccessMode(global::Microsoft.EntityFrameworkCore.PropertyAccessMode.Property);

      // System fields
      entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired().UsePropertyAccessMode(global::Microsoft.EntityFrameworkCore.PropertyAccessMode.Property);
      entity.Property(e => e.UpdatedAt).HasColumnName("updated_at").IsRequired().UsePropertyAccessMode(global::Microsoft.EntityFrameworkCore.PropertyAccessMode.Property);
      entity.Property(e => e.Version).HasColumnName("version").IsRequired().UsePropertyAccessMode(global::Microsoft.EntityFrameworkCore.PropertyAccessMode.Property);
      // Nullable TTL-row expiry (E2-4d) as a SHADOW property (no CLR property on PerspectiveRow — see the note
      // there). NULL = never expires. The upsert stamps it for TtlRow perspectives; lens/reaper read it.
      entity.Property<global::System.DateTime?>("expires_at").HasColumnName("expires_at");

      // Indexes
      entity.HasIndex(e => e.CreatedAt);

      // GIN indexes for JSONB columns. The data one only for [PerspectiveQueries(MatchOnAnyField = true)].
      __DATA_GIN_INDEX__
      entity.HasIndex(e => e.Scope).HasMethod("gin");

      // Physical fields (shadow properties for database columns)
__PHYSICAL_FIELD_CONFIGS__
    });
    #endregion
  }

  /// <summary>
  /// AOT-compatible registration for core infrastructure (Inbox, Outbox, EventStore, WorkCoordinator).
  /// Placeholders: __DBCONTEXT_FQN__
  /// </summary>
  public void RegisterInfrastructure(IServiceCollection services) {
    #region REGISTER_INFRASTRUCTURE_SNIPPET
    // Register core infrastructure (EventStore, WorkCoordinator, WorkCoordinatorStrategy) - AOT compatible
    // JsonSerializerOptions are created from JsonContextRegistry (auto-discovers all registered contexts)
    services.AddScoped<global::Whizbang.Core.Messaging.IEventStore>(sp => {
      var context = sp.GetRequiredService<__DBCONTEXT_FQN__>();
      var jsonOptions = global::Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions();
      return new global::Whizbang.Data.EFCore.Postgres.EFCoreEventStore<__DBCONTEXT_FQN__>(
        context,
        jsonOptions,
        sp.GetService<global::Microsoft.Extensions.Logging.ILogger<global::Whizbang.Data.EFCore.Postgres.EFCoreEventStore<__DBCONTEXT_FQN__>>>(),
        // #1546: an appended event's kind is the one the dispatch path stamps, [Ephemeral] on a type included.
        sp.GetService<global::Whizbang.Core.IEphemeralModeResolver>(),
        // #2528: the time-ordering check for appended event ids, with the configured severity.
        sp.GetService<global::Whizbang.Core.Validation.GuidOrderingValidator>(),
        // #2850: the keys of protected payloads, resolved before each is written or read.
        sp.GetService<global::Whizbang.Core.DataProtection.ProtectedPayloadLeases>(),
        // #2435: what a read does with a marker of each superseding type.
        sp.GetService<global::Whizbang.Core.Lifecycle.SupersedeLayouts>()
      );
    });
    services.AddScoped<global::Whizbang.Core.Messaging.IWorkCoordinator, global::Whizbang.Data.EFCore.Postgres.EFCoreWorkCoordinator<__DBCONTEXT_FQN__>>();
    services.AddScoped<global::Whizbang.Core.Perspectives.IPerspectiveReplayReader>(sp => {
      var context = sp.GetRequiredService<__DBCONTEXT_FQN__>();
      var eventStore = sp.GetRequiredService<global::Whizbang.Core.Messaging.IEventStore>();
      return new global::Whizbang.Data.EFCore.Postgres.Perspectives.EFCorePerspectiveReplayReader<__DBCONTEXT_FQN__>(
        context,
        eventStore
      );
    });

    // Register WorkCoordinatorOptions singleton
    // Supports both direct registration AND IOptions<T> pattern (Configure<WorkCoordinatorOptions>())
    if (!services.Any(sd => sd.ServiceType == typeof(global::Whizbang.Core.Messaging.WorkCoordinatorOptions))) {
      services.AddSingleton<global::Whizbang.Core.Messaging.WorkCoordinatorOptions>(sp => {
        // Check if user configured via IOptions<T> pattern
        var optionsAccessor = sp.GetService<Microsoft.Extensions.Options.IOptions<global::Whizbang.Core.Messaging.WorkCoordinatorOptions>>();
        if (optionsAccessor is not null) {
          return optionsAccessor.Value;
        }
        // Fallback to default
        return new global::Whizbang.Core.Messaging.WorkCoordinatorOptions();
      });
    }

    // Register shared work channel writer as singleton
    // Shared between ClaimWorker (writes claimed outbox work, and wakes when a strategy flush signals
    // new work) and OutboxPublishWorker (reader)
    // Enables immediate processing of work returned from claim_work
    if (!services.Any(sd => sd.ServiceType == typeof(global::Whizbang.Core.Messaging.IWorkChannelWriter))) {
      services.AddSingleton<global::Whizbang.Core.Messaging.IWorkChannelWriter, global::Whizbang.Core.Messaging.WorkChannelWriter>();
    }

    // Register singleton timer-based strategies (shared across scopes)
    // Interval and Batch strategies use background timers and must be singletons.
    // They resolve IWorkCoordinator per-flush via IServiceScopeFactory (singleton-safe).
    // <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorStrategyRegistrationTests.cs:GeneratorPattern_Interval_ResolvesSingletonAsync</tests>
    // <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorStrategyRegistrationTests.cs:GeneratorPattern_Batch_ResolvesSingletonAsync</tests>
    // <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WorkCoordinatorStrategyRegistrationTests.cs:GeneratorPattern_IntervalSingleton_MetricsAreNull_FlushRecordsNothingAsync</tests>
    // <tests>tests/Whizbang.Core.Integration.Tests/WorkCoordinatorStrategyChannelIntegrationTests.cs:IntervalStrategy_EndToEnd_OutboxWorkReachesChannelAsync</tests>
    // <tests>tests/Whizbang.Core.Integration.Tests/WorkCoordinatorStrategyChannelIntegrationTests.cs:BatchStrategy_EndToEnd_OutboxWorkReachesChannelAsync</tests>
    services.AddSingleton<global::Whizbang.Core.Messaging.IntervalWorkCoordinatorStrategy>(sp => {
      var instanceProvider = sp.GetRequiredService<global::Whizbang.Core.Observability.IServiceInstanceProvider>();
      var options = sp.GetRequiredService<global::Whizbang.Core.Messaging.WorkCoordinatorOptions>();
      var scopeFactory = sp.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>();
      var logger = sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<global::Whizbang.Core.Messaging.IntervalWorkCoordinatorStrategy>>();
      return new global::Whizbang.Core.Messaging.IntervalWorkCoordinatorStrategy(
        coordinator: null,
        instanceProvider,
        options,
        logger,
        scopeFactory,
        lifecycleMessageDeserializer: sp.GetRequiredService<global::Whizbang.Core.Messaging.ILifecycleMessageDeserializer>(),
        tracingOptions: sp.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<global::Whizbang.Core.Tracing.TracingOptions>>(),
        metrics: sp.GetService<global::Whizbang.Core.Observability.WorkCoordinatorMetrics>(),
        lifecycleMetrics: sp.GetService<global::Whizbang.Core.Observability.LifecycleMetrics>(),
        workChannelWriter: sp.GetRequiredService<global::Whizbang.Core.Messaging.IWorkChannelWriter>(),
        inboxChannelWriter: sp.GetRequiredService<global::Whizbang.Core.Messaging.IInboxChannelWriter>(),
        detachedWork: sp.GetRequiredService<global::Whizbang.Core.Messaging.DetachedLifecycleWork>(),
        // #2228: the deferred outbox channel every strategy drains at the start of its flush.
        deferredChannel: sp.GetRequiredService<global::Whizbang.Core.Messaging.IDeferredOutboxChannel>(),
        // #2528: the time-ordering check for queued message ids, with the configured severity.
        guidOrdering: sp.GetService<global::Whizbang.Core.Validation.GuidOrderingValidator>()
      );
    });
    services.AddSingleton<global::Whizbang.Core.Messaging.BatchWorkCoordinatorStrategy>(sp => {
      var instanceProvider = sp.GetRequiredService<global::Whizbang.Core.Observability.IServiceInstanceProvider>();
      var options = sp.GetRequiredService<global::Whizbang.Core.Messaging.WorkCoordinatorOptions>();
      var scopeFactory = sp.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>();
      var logger = sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<global::Whizbang.Core.Messaging.BatchWorkCoordinatorStrategy>>();
      return new global::Whizbang.Core.Messaging.BatchWorkCoordinatorStrategy(
        coordinator: null,
        instanceProvider,
        options,
        logger,
        scopeFactory,
        lifecycleMessageDeserializer: sp.GetRequiredService<global::Whizbang.Core.Messaging.ILifecycleMessageDeserializer>(),
        tracingOptions: sp.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<global::Whizbang.Core.Tracing.TracingOptions>>(),
        metrics: sp.GetService<global::Whizbang.Core.Observability.WorkCoordinatorMetrics>(),
        lifecycleMetrics: sp.GetService<global::Whizbang.Core.Observability.LifecycleMetrics>(),
        workChannelWriter: sp.GetRequiredService<global::Whizbang.Core.Messaging.IWorkChannelWriter>(),
        detachedWork: sp.GetRequiredService<global::Whizbang.Core.Messaging.DetachedLifecycleWork>(),
        // #2228: the deferred outbox channel every strategy drains at the start of its flush.
        deferredChannel: sp.GetRequiredService<global::Whizbang.Core.Messaging.IDeferredOutboxChannel>(),
        // #2528: the time-ordering check for queued message ids, with the configured severity.
        guidOrdering: sp.GetService<global::Whizbang.Core.Validation.GuidOrderingValidator>()
      );
    });

    // Register scoped strategy factory - selects based on WorkCoordinatorOptions.Strategy
    // Interval/Batch return the shared singleton wrapped in NonDisposingStrategyAdapter
    // to prevent scope disposal from destroying the singleton instance.
    // Scoped/Immediate create per-scope instances via the factory.
    services.AddScoped<global::Whizbang.Core.Messaging.IWorkCoordinatorStrategy>(sp => {
      var options = sp.GetRequiredService<global::Whizbang.Core.Messaging.WorkCoordinatorOptions>();
      global::Whizbang.Core.Messaging.IWorkCoordinatorStrategy inner = options.Strategy switch {
        global::Whizbang.Core.Messaging.WorkCoordinatorStrategy.Interval =>
          new global::Whizbang.Core.Messaging.NonDisposingStrategyAdapter(
            sp.GetRequiredService<global::Whizbang.Core.Messaging.IntervalWorkCoordinatorStrategy>()),
        global::Whizbang.Core.Messaging.WorkCoordinatorStrategy.Batch =>
          new global::Whizbang.Core.Messaging.NonDisposingStrategyAdapter(
            sp.GetRequiredService<global::Whizbang.Core.Messaging.BatchWorkCoordinatorStrategy>()),
        _ => global::Whizbang.Core.Messaging.WorkCoordinatorStrategyFactory.Create(options.Strategy, sp)
      };
      // Half B: wrap with StreamAffinity decorator when IOutboxBatchStrategy is registered so
      // outbox writes route through per-stream sliding-window batching. WorkCoordinatorStrategyFactory.Create
      // returns the bare inner; the wrap happens here so Interval/Batch singletons (which bypass
      // the factory) receive the same treatment.
      return global::Whizbang.Core.Messaging.WorkCoordinatorStrategyFactory.WrapWithStreamAffinity(inner, sp);
    });

    // Register IEventStoreQuery - scoped (for web APIs, receptors)
    services.AddScoped<global::Whizbang.Core.Messaging.IEventStoreQuery>(sp => {
      var context = sp.GetRequiredService<__DBCONTEXT_FQN__>();
      return new global::Whizbang.Data.EFCore.Postgres.EFCoreFilterableEventStoreQuery(context);
    });

    // Register IFilterableEventStoreQuery - scoped (for ScopedLensFactory integration)
    services.AddScoped<global::Whizbang.Core.Messaging.IFilterableEventStoreQuery>(sp => {
      var context = sp.GetRequiredService<__DBCONTEXT_FQN__>();
      return new global::Whizbang.Data.EFCore.Postgres.EFCoreFilterableEventStoreQuery(context);
    });

    // Register IScopedEventStoreQuery - singleton (auto-scoping for background services)
    services.AddSingleton<global::Whizbang.Core.Messaging.IScopedEventStoreQuery>(sp => {
      var scopeFactory = sp.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>();
      return new global::Whizbang.Data.EFCore.Postgres.ScopedEventStoreQuery(scopeFactory);
    });

    // Register IEventStoreQueryFactory - singleton (manual scope control for batch operations)
    services.AddSingleton<global::Whizbang.Core.Messaging.IEventStoreQueryFactory>(sp => {
      var scopeFactory = sp.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>();
      return new global::Whizbang.Data.EFCore.Postgres.EventStoreQueryFactory(scopeFactory);
    });
    #endregion
  }

  /// <summary>
  /// AOT-compatible registration for a perspective model (IPerspectiveStore + ILensQuery).
  /// Placeholders: __MODEL_TYPE__, __DBCONTEXT_FQN__, __TABLE_NAME__
  /// </summary>
  /// <remarks>
  /// ILensQuery is registered as TRANSIENT to support HotChocolate parallel resolvers.
  /// Each injection gets its own DbContext from the pool, avoiding concurrency errors.
  /// Requires AddPooledDbContextFactory instead of AddDbContext.
  /// </remarks>
  public void RegisterPerspectiveModel(IServiceCollection services, IDbUpsertStrategy upsertStrategy) {
    #region REGISTER_PERSPECTIVE_MODEL_SNIPPET
    // Register IPerspectiveStore<__MODEL_TYPE__> - AOT compatible
    services.AddScoped<global::Whizbang.Core.Perspectives.IPerspectiveStore<__MODEL_TYPE__>>(sp => {
      var context = sp.GetRequiredService<__DBCONTEXT_FQN__>();
      return new global::Whizbang.Data.EFCore.Postgres.EFCorePostgresPerspectiveStore<__MODEL_TYPE__>(context, "__TABLE_NAME__", upsertStrategy);
    });

    // Register ILensQuery<__MODEL_TYPE__> - TRANSIENT (HotChocolate parallel resolver safe)
    // Each injection gets its own DbContext from the pool via FactoryOwnedLensQuery pattern.
    // This avoids "A second operation was started on this context instance" errors in parallel resolvers.
    // NOTE: Requires AddPooledDbContextFactory<__DBCONTEXT_FQN__>() instead of AddDbContext<__DBCONTEXT_FQN__>()
    services.AddTransient<global::Whizbang.Core.Lenses.ILensQuery<__MODEL_TYPE__>>(sp => {
      var dbContextFactory = sp.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<__DBCONTEXT_FQN__>>();
      var scopeContextAccessor = sp.GetRequiredService<global::Whizbang.Core.Security.IScopeContextAccessor>();
      var whizbangOptions = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<global::Whizbang.Core.Configuration.WhizbangCoreOptions>>();
      var tableNames = new global::System.Collections.Generic.Dictionary<global::System.Type, string> {
        [typeof(__MODEL_TYPE__)] = "__TABLE_NAME__"
      };
      var lensFactory = new global::Whizbang.Data.EFCore.Postgres.EFCoreLensQueryFactory<__DBCONTEXT_FQN__>(dbContextFactory, tableNames, scopeContextAccessor, whizbangOptions) { LoggerFactory = sp.GetService<global::Microsoft.Extensions.Logging.ILoggerFactory>() };
      return new global::Whizbang.Core.Lenses.FactoryOwnedLensQuery<__MODEL_TYPE__>(lensFactory);
    });

    // Register IPerspectiveQuerySource<__MODEL_TYPE__> - TRANSIENT, the Whizbang SQL engine's reader (#3166): a context from
    // the same pool as the lens, its connection used directly, so a read runs without Entity Framework's query pipeline.
    services.AddTransient<global::Whizbang.Core.Querying.IPerspectiveQuerySource<__MODEL_TYPE__>>(sp =>
      new global::Whizbang.Data.EFCore.Postgres.EFCorePerspectiveQuerySource<__MODEL_TYPE__, __DBCONTEXT_FQN__>(
        sp.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<__DBCONTEXT_FQN__>>(),
        "__TABLE_NAME__",
        sp.GetRequiredService<global::Whizbang.Core.Security.IScopeContextAccessor>(),
        sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<global::Whizbang.Core.Configuration.WhizbangCoreOptions>>()));

    // Register IScopedLensQuery<__MODEL_TYPE__> - singleton (auto-scoping for background services)
    services.AddSingleton<global::Whizbang.Core.Lenses.IScopedLensQuery<__MODEL_TYPE__>>(sp => {
      var scopeFactory = sp.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>();
      return new global::Whizbang.Core.Lenses.ScopedLensQuery<__MODEL_TYPE__>(scopeFactory);
    });

    // Register ILensQueryFactory<__MODEL_TYPE__> - singleton (manual scope control for batch operations)
    services.AddSingleton<global::Whizbang.Core.Lenses.ILensQueryFactory<__MODEL_TYPE__>>(sp => {
      var scopeFactory = sp.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>();
      return new global::Whizbang.Core.Lenses.LensQueryFactory<__MODEL_TYPE__>(scopeFactory);
    });
    #endregion
  }

  /// <summary>
  /// The registration block of one DbContext group (#2382), one snippet per registration kind. A line that is only a
  /// comment naming a marker (<c>// __GROUP_BODY__</c>, <c>// __COLUMN_COPY__</c>, <c>// __COALESCE_BODY__</c>,
  /// <c>// __TABLE_NAME_ENTRIES__</c>) is replaced by the lines the generator builds for it.
  /// Placeholders: __DBCONTEXT_CLASS__, __KEYS__, __DBCONTEXT_FQN__, __MODEL_TYPE__, __PROPERTY_NAME__, __COLUMN_NAME__,
  /// __IS_VECTOR__, __INDEX_KINDS__, __TABLE_NAME__, __COLUMNS__, __STREAM_ID_PROPERTY__, __MODEL_NAMES__,
  /// __CONSUMER_CLASS__, __TYPE_ARGS__, __COMMA__, __SCHEMA_REQUIREMENTS__, __SCHEMA_LITERAL__, __SCHEMA_EXTENSIONS__
  /// </summary>
  public void RegisterDbContextGroup(IServiceCollection services, Type dbContextType) {
    #region REGISTER_DBCONTEXT_GROUP_SNIPPET
    // __DBCONTEXT_CLASS__ (keys: [__KEYS__])
    if (dbContextType == typeof(__DBCONTEXT_FQN__)) {
      // __GROUP_BODY__
    }
    #endregion

    #region REGISTER_PHYSICAL_FIELD_SNIPPET
    Whizbang.Data.EFCore.Postgres.QueryTranslation.PhysicalFieldRegistry.Register<__MODEL_TYPE__>("__PROPERTY_NAME__", "__COLUMN_NAME__", isVector: __IS_VECTOR__);
    #endregion

    #region REGISTER_SEARCH_FIELD_SNIPPET
    Whizbang.Data.EFCore.Postgres.QueryTranslation.JsonIndexRegistry.Register<__MODEL_TYPE__>("__PROPERTY_NAME__", Whizbang.Core.Perspectives.IndexKinds.Search);
    #endregion

    #region REGISTER_JSON_INDEX_SNIPPET
    Whizbang.Data.EFCore.Postgres.QueryTranslation.JsonIndexRegistry.Register<__MODEL_TYPE__>("__PROPERTY_NAME__", __INDEX_KINDS__);
    Whizbang.Data.EFCore.Postgres.QueryTranslation.JsonIndexRegistry.RegisterForTable("__TABLE_NAME__", "__PROPERTY_NAME__", __INDEX_KINDS__);
    #endregion

    #region REGISTER_MATERIALIZATION_HYDRATOR_SNIPPET
    // Register physical field hydrator for __MODEL_TYPE__
    Whizbang.Data.EFCore.Postgres.PhysicalFieldHydratorRegistry.Register<__MODEL_TYPE__>((materializationData, entity) => {
      var row = (global::Whizbang.Core.Lenses.PerspectiveRow<__MODEL_TYPE__>)entity;
      if (row.Data is null) return; // ComplexProperty().ToJson() materializes Data after InitializedInstance
      // __COLUMN_COPY__
    });
    #endregion

    #region REGISTER_CHANGE_TRACKER_HYDRATOR_SNIPPET
    // Register ChangeTracker-based hydrator for __MODEL_TYPE__ (zero reflection, AOT-safe)
    Whizbang.Data.EFCore.Postgres.SplitModeChangeTrackerHydrator.Register(typeof(global::Whizbang.Core.Lenses.PerspectiveRow<__MODEL_TYPE__>), entry => {
      var row = (global::Whizbang.Core.Lenses.PerspectiveRow<__MODEL_TYPE__>)entry.Entity;
      if (row.Data is null) { return; }
      // __COLUMN_COPY__
      entry.State = Microsoft.EntityFrameworkCore.EntityState.Detached;
    });
    #endregion

    #region REGISTER_SPLIT_DOCUMENT_SNIPPET
    // Register the Split document projection for __MODEL_TYPE__ (zero reflection, AOT-safe). The columns are read as
    // the members of one object, each under its own column's mapping: an array of them is a database array, which
    // the provider cannot type over jsonb columns (#2663).
    Whizbang.Data.EFCore.Postgres.SplitDocumentRegistry.Register(
      (global::Whizbang.Core.Lenses.PerspectiveRow<__MODEL_TYPE__> r) => new { __COLUMNS__ },
      (data, columns) => {
      var row = new Whizbang.Data.EFCore.Postgres.SplitDocumentRegistry.Document<__MODEL_TYPE__>(data);
      // __COLUMN_COPY__
      return row.Data;
    });
    #endregion

    #region REGISTER_STREAM_ID_SNIPPET
    Whizbang.Data.EFCore.Postgres.QueryTranslation.StreamIdRegistry.Register<__MODEL_TYPE__>("__STREAM_ID_PROPERTY__");
    #endregion

    #region REGISTER_DATA_COALESCER_SNIPPET
    // WORKAROUND(dotnet/efcore#38625): EF Core 10 ComplexProperty().ToJson() materializes JSON-absent
    // complex collections as null (old-shape rows after schema evolution); coalesce to empty on
    // materialization so reads don't NRE and tracked saves pass PrepareToSave. Remove when fixed upstream (dotnet/efcore#39014).
    Whizbang.Data.EFCore.Postgres.PerspectiveDataCoalescer.Register(typeof(global::Whizbang.Core.Lenses.PerspectiveRow<__MODEL_TYPE__>), entity => {
      var row = (global::Whizbang.Core.Lenses.PerspectiveRow<__MODEL_TYPE__>)entity;
      if (row.Scope is not null) { row.Scope.Extensions ??= new global::System.Collections.Generic.List<global::Whizbang.Core.Lenses.ScopeExtension>(); }
      // __COALESCE_BODY__
    });
    #endregion

    #region REGISTER_MULTI_LENS_QUERY_SNIPPET
    // Auto-detected: ILensQuery<__MODEL_NAMES__> (from __CONSUMER_CLASS__)
    services.AddTransient<Whizbang.Core.Lenses.ILensQuery<__TYPE_ARGS__>>(sp => {
      global::Whizbang.Core.Workers.ReadModelsGuard.ThrowIfNotReady(sp);
      var factory = sp.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<__DBCONTEXT_FQN__>>();
      var context = factory.CreateDbContext();
      var tableNames = new global::System.Collections.Generic.Dictionary<global::System.Type, string> {
        // __TABLE_NAME_ENTRIES__
      };
      var scopeContextAccessor = sp.GetRequiredService<global::Whizbang.Core.Security.IScopeContextAccessor>();
      var whizbangOptions = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<global::Whizbang.Core.Configuration.WhizbangCoreOptions>>();
      return new Whizbang.Data.EFCore.Postgres.EFCorePostgresLensQuery<__TYPE_ARGS__>(context, tableNames, scopeContextAccessor, whizbangOptions) { LoggerFactory = sp.GetService<global::Microsoft.Extensions.Logging.ILoggerFactory>() };
    });
    #endregion

    #region REGISTER_MULTI_LENS_TABLE_NAME_SNIPPET
    [typeof(__MODEL_TYPE__)] = "__TABLE_NAME__"__COMMA__
    #endregion

    #region REGISTER_MANAGED_OBJECT_MANIFEST_SNIPPET
    services.TryAddKeyedSingleton<global::Whizbang.Core.Capabilities.ICapabilityRequirementSource>(typeof(__DBCONTEXT_FQN__), new global::Whizbang.Core.Capabilities.FixedCapabilityRequirementSource(__SCHEMA_REQUIREMENTS__));
    services.TryAddKeyedSingleton<global::Whizbang.Data.Postgres.Schema.ManagedSchemaManifest>(typeof(__DBCONTEXT_FQN__), new global::Whizbang.Data.Postgres.Schema.ManagedSchemaManifest(
      typeof(__DBCONTEXT_FQN__), __SCHEMA_LITERAL__, global::__SCHEMA_EXTENSIONS__.GetManagedSchemaObjects));
    #endregion
  }
}

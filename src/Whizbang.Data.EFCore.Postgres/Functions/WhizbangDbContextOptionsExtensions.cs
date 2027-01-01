// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata.Conventions.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure;
using Whizbang.Data.EFCore.Postgres.Observability;
using Whizbang.Data.EFCore.Postgres.Perspectives;

using Whizbang.Data.EFCore.Postgres.QueryTranslation.Containment;

namespace Whizbang.Data.EFCore.Postgres.Functions;

/// <summary>
/// Extension methods for registering Whizbang's custom PostgreSQL functions with EF Core.
/// </summary>
/// <docs>fundamentals/security/security#principal-filtering</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveDispatcherEFCoreIntegrationTests.cs:DispatchAsync_TenantScoped_AffectsAllRowsInScopeOnlyAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveDispatcherEFCoreIntegrationTests.cs:DispatchAsync_BumpsStoreManagedUpdatedAtAndVersionAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CanonicalTemporalConventionTests.cs</tests>
public static class WhizbangDbContextOptionsExtensions {
  /// <summary>
  /// Names the document fields a query filters on in the statement the database records, so the
  /// scan advisory can say which filter was doing the reading.
  /// </summary>
  /// <param name="optionsBuilder">The DbContext options builder.</param>
  /// <returns>The same options builder for fluent chaining.</returns>
  /// <remarks>
  /// <para>
  /// PostgreSQL records a statement with its constants replaced by placeholders, and a JSON key is
  /// a constant, so <c>data -&gt;&gt; 'Kind'</c> is kept as <c>data -&gt;&gt; $1</c> and the field
  /// is gone. This writes the fields into a leading comment, which is not a constant and is kept
  /// whole, and the advisory reads them back out of it.
  /// </para>
  /// <para>
  /// Opt in, because it reads the text of every command the context sends. That is a cost on the
  /// query path for a diagnostic, and it buys nothing at all where the database does not collect
  /// statement statistics. Without it the advisory still names the table.
  /// </para>
  /// </remarks>
  /// <example>
  /// <code>
  /// optionsBuilder.UseWhizbangFilterNaming();
  /// </code>
  /// </example>
  /// <docs>operations/diagnostics/whiz306</docs>
  public static DbContextOptionsBuilder UseWhizbangFilterNaming(
      this DbContextOptionsBuilder optionsBuilder) {
    ArgumentNullException.ThrowIfNull(optionsBuilder);

    return optionsBuilder.AddInterceptors(new DocumentFilterTagInterceptor());
  }

  /// <summary>
  /// Adds Whizbang's services to the Npgsql provider: its custom PostgreSQL function translators, the query postprocessor
  /// that sets a strongly-typed id inside a document in the form the fleet reads, the migrations model differ that moves
  /// an id's column by name, and the interceptors for statement attribution and the server's database name.
  /// </summary>
  /// <param name="optionsBuilder">The Npgsql DbContext options builder.</param>
  /// <returns>The same options builder for fluent chaining.</returns>
  /// <example>
  /// The generated registration of a <c>[WhizbangDbContext]</c> calls it already. A context registered by hand calls it
  /// where its options are built:
  /// <code>
  /// services.AddDbContextFactory&lt;OrdersDbContext&gt;(options =&gt;
  ///   options.UseNpgsql(dataSource, npgsql =&gt; npgsql.UseWhizbangFunctions()));
  /// </code>
  /// A generated context that sets its own provider does so in <c>OnConfiguringExtended</c>, which its generated
  /// <c>OnConfiguring</c> calls (an override of its own is WHIZ711):
  /// <code>
  /// partial void OnConfiguringExtended(DbContextOptionsBuilder optionsBuilder) =&gt;
  ///   optionsBuilder.UseNpgsql(connectionString, npgsql =&gt; npgsql.UseWhizbangFunctions());
  /// </code>
  /// </example>
  /// <remarks>
  /// This registers the following custom function translators:
  /// <list type="bullet">
  ///   <item><see cref="JsonArrayContainsAnyTranslator"/> - Translates to PostgreSQL's ?| operator</item>
  /// </list>
  /// </remarks>
  /// <docs>fundamentals/identity/whizbang-ids#stored-form-switch</docs>
  // EF Core's ReplaceService takes the type unannotated: keeps its constructor in a trimmed or native AOT build.
  [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors, typeof(ContainmentPostprocessorFactory))]
  public static NpgsqlDbContextOptionsBuilder UseWhizbangFunctions(
      this NpgsqlDbContextOptionsBuilder optionsBuilder) {
    ArgumentNullException.ThrowIfNull(optionsBuilder);

    // A temporal inside a document a perspective stores as one serialized value is held as the
    // canonical count of microseconds, and a query that reads it as a timestamp is refused by the
    // database. Correcting that rides here rather than on the promoted-field switch, because a
    // perspective with no promoted field is exactly the one whose document is opaque, so the
    // correction has to reach a context that never asked for promotion.
    ((IRelationalDbContextOptionsBuilderInfrastructure)optionsBuilder).OptionsBuilder
      .ReplaceService<IQueryTranslationPostprocessorFactory, ContainmentPostprocessorFactory>();

    // #2518: migrations add moves a strongly-typed id's column from an earlier release's <column>_Value to <column>,
    // paired by name, never by shape alone, so two ids of one shape never swap values.
    WhizbangIdConvention.ReplaceMigrationsModelDiffer(((IRelationalDbContextOptionsBuilderInfrastructure)optionsBuilder).OptionsBuilder);

    // Statement attribution: commands run inside a framework mechanism lead with its comment and are counted. Added
    // once, however often this is called, so a statement is never counted twice. The core extension is always there:
    // the ReplaceService above adds it when nothing had.
    var coreOptionsBuilder = ((IRelationalDbContextOptionsBuilderInfrastructure)optionsBuilder).OptionsBuilder;
    var interceptors = coreOptionsBuilder.Options.GetExtension<CoreOptionsExtension>().Interceptors;
    if (interceptors?.Contains(WhizbangCommandAttributionInterceptor.Instance) != true) {
      coreOptionsBuilder.AddInterceptors(WhizbangCommandAttributionInterceptor.Instance);
    }

    // #3019: every command the context runs is the framework's, so a statement that meets a pooled session another client
    // left read-only is healed. Added once, as above.
    if (interceptors?.Contains(WhizbangCommandCreationInterceptor.Instance) != true) {
      coreOptionsBuilder.AddInterceptors(WhizbangCommandCreationInterceptor.Instance);
    }

    // #2518: a strongly-typed id in a document follows the gate of its schema as the server names the database, which a
    // pooler's alias or a connection string of the coordinator's own does not change. Added once, as above.
    if (interceptors?.Contains(ServerDatabaseNameInterceptor.Instance) != true) {
      coreOptionsBuilder.AddInterceptors(ServerDatabaseNameInterceptor.Instance);
    }

    // #3105: the jsonb containment markers are translated by a service rather than by functions in the model, which
    // native AOT's compiled model cannot carry. Added once, whichever switch asks first.
    QueryTranslation.JsonbContainmentOptionsExtension.AddTo(coreOptionsBuilder);

    // Add our custom method call translator plugin to the existing collection
    // This preserves Npgsql's built-in translators while adding our own
    return _update(optionsBuilder, static existing => existing ?? new WhizbangOptionsExtension());
  }

  /// <summary>
  /// Registers a consumer's own method-call translator plugin alongside the framework's.
  /// </summary>
  /// <typeparam name="TPlugin">
  /// The plugin to register. Resolved from the provider's internal container, so it may take
  /// dependencies that container has -- <c>ISqlExpressionFactory</c> being the one a translator
  /// almost always needs.
  /// </typeparam>
  /// <param name="optionsBuilder">The Npgsql DbContext options builder.</param>
  /// <returns>The same options builder for fluent chaining.</returns>
  /// <remarks>
  /// <para>
  /// A translator is how a predicate that calls something Entity Framework does not model stays on
  /// the server. Without a seam the options were to register a provider plugin directly and hope
  /// the framework's own options builder did not overwrite it, or to let the predicate fail
  /// translation -- the first undefined, the second a silent fall back to client evaluation or an
  /// exception at run time.
  /// </para>
  /// <para>
  /// <strong>Composition order is defined: the framework's translators are asked first.</strong>
  /// Entity Framework returns the first translation any plugin offers, so this decides who wins a
  /// method both claim. The framework goes first deliberately -- a consumer plugin that answered
  /// for a method the perspective pipeline depends on would change the meaning of a query the
  /// framework generates, and that is a worse failure than a consumer's own translation being
  /// ignored, because only one of the two is visible to the person who wrote it.
  /// </para>
  /// <para>
  /// Consumer plugins are asked in registration order, and registering the same type twice
  /// registers it once. Calling this without <see cref="UseWhizbangFunctions"/> still brings the
  /// framework's own translators, since they are part of the same extension.
  /// </para>
  /// </remarks>
  /// <example>
  /// <code>
  /// optionsBuilder.UseNpgsql(connectionString, npgsql => {
  ///   npgsql.UseWhizbangFunctions();
  ///   npgsql.AddWhizbangQueryTranslator&lt;MyTranslatorPlugin&gt;();
  /// });
  /// </code>
  /// </example>
  /// <docs>fundamentals/perspectives/query-translation</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/QueryTranslation/ConsumerTranslatorSeamTests.cs</tests>
  public static NpgsqlDbContextOptionsBuilder AddWhizbangQueryTranslator<
      [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TPlugin>(
      this NpgsqlDbContextOptionsBuilder optionsBuilder)
      where TPlugin : class, IMethodCallTranslatorPlugin {
    ArgumentNullException.ThrowIfNull(optionsBuilder);

    // The registrar is built HERE, where TPlugin is statically known, and carried as a delegate.
    // Registering from a stored Type would mean asking the container to construct something the
    // trimmer cannot see a constructor for (IL2072); a delegate closed over the generic argument
    // keeps that constructor reachable. The Type rides along only as the identity used to
    // deduplicate and to key the service provider.
    return _update(optionsBuilder, static existing =>
      (existing ?? new WhizbangOptionsExtension()).WithConsumerPlugin(
        typeof(TPlugin),
        static services => services.AddScoped<IMethodCallTranslatorPlugin, TPlugin>()));
  }

  /// <summary>
  /// Reads the extension already on the builder, hands it to <paramref name="amend"/>, and puts the
  /// result back.
  /// </summary>
  /// <remarks>
  /// Read-amend-write rather than constructing a fresh extension, because AddOrUpdateExtension
  /// REPLACES the one of the same type. Constructing a new one would mean the last of
  /// UseWhizbangFunctions and AddWhizbangQueryTranslator silently discarded whatever the other had
  /// registered, making the result depend on call order.
  /// </remarks>
  private static NpgsqlDbContextOptionsBuilder _update(
      NpgsqlDbContextOptionsBuilder optionsBuilder,
      Func<WhizbangOptionsExtension?, WhizbangOptionsExtension> amend) {
    var coreOptionsBuilder = ((IRelationalDbContextOptionsBuilderInfrastructure)optionsBuilder).OptionsBuilder;
    var existing = coreOptionsBuilder.Options.FindExtension<WhizbangOptionsExtension>();

    ((IDbContextOptionsBuilderInfrastructure)coreOptionsBuilder).AddOrUpdateExtension(amend(existing));

    return optionsBuilder;
  }
}

/// <summary>
/// EF Core options extension that registers Whizbang's custom translators.
/// </summary>
internal sealed class WhizbangOptionsExtension : IDbContextOptionsExtension {
  /// <summary>
  /// One consumer plugin: the type that identifies it, and the registration captured where that
  /// type was still statically known.
  /// </summary>
  internal readonly record struct ConsumerPlugin(Type PluginType, Action<IServiceCollection> Register);

  public WhizbangOptionsExtension() : this([]) { }

  private WhizbangOptionsExtension(IReadOnlyList<ConsumerPlugin> consumerPlugins) =>
    ConsumerPlugins = consumerPlugins;

  /// <summary>The consumer's own translator plugins, in the order they were registered.</summary>
  public IReadOnlyList<ConsumerPlugin> ConsumerPlugins { get; }

  /// <summary>
  /// This extension with <paramref name="plugin"/> added, or itself when it already has it.
  /// </summary>
  /// <remarks>
  /// A new instance rather than a mutation: an options extension is expected to be immutable, and
  /// Entity Framework reads one after the options are built. Registering the same type twice
  /// registers it once, so a call repeated across a shared configuration helper is harmless.
  /// </remarks>
  public WhizbangOptionsExtension WithConsumerPlugin(Type plugin, Action<IServiceCollection> register) {
    ArgumentNullException.ThrowIfNull(plugin);
    ArgumentNullException.ThrowIfNull(register);

    return ConsumerPlugins.Any(p => p.PluginType == plugin)
      ? this
      : new WhizbangOptionsExtension([.. ConsumerPlugins, new ConsumerPlugin(plugin, register)]);
  }

  public DbContextOptionsExtensionInfo Info => new WhizbangOptionsExtensionInfo(this);

  public void ApplyServices(IServiceCollection services) {
    ArgumentNullException.ThrowIfNull(services);

    // Add our translator plugin to the collection (alongside Npgsql's built-in plugins)
    // Must be scoped because it depends on NpgsqlSqlExpressionFactory which is scoped
    services.AddScoped<IMethodCallTranslatorPlugin, WhizbangMethodCallTranslatorPlugin>();
    services.AddScoped<IMethodCallTranslatorPlugin, DictionaryMemberTranslatorPlugin>();

    // #2918: protected perspective documents. The stored hash of an indexed member is translated here; the query compiler
    // guards and rewrites every query before its parameters are extracted, so the guard has no bypass and a lookup's hash
    // is a client-side parameter; the read interceptor resolves the keys of the rows an asynchronous query read before
    // they are materialized. Replace rather than add: the compiler is one service, whoever registered it first.
    services.AddScoped<IMethodCallTranslatorPlugin, ProtectedIndexTranslatorPlugin>();
#pragma warning disable EF1001 // the query compiler is internal EF Core API: the one point every query passes before its parameters are extracted
    services.Replace(ServiceDescriptor.Scoped<Microsoft.EntityFrameworkCore.Query.Internal.IQueryCompiler, QueryTranslation.ProtectedQueryCompiler>());
#pragma warning restore EF1001
    services.AddSingleton<Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor>(Perspectives.ProtectedReadInterceptor.Instance);

    // The consumer's own, AFTER the framework's. Entity Framework returns the first translation any
    // plugin offers, so this is what decides who wins a method both claim, and the framework
    // winning is the safer way round: a consumer plugin that answered for a method the perspective
    // pipeline depends on would change the meaning of a query the framework generates, which is a
    // worse failure than a consumer's own translation being ignored because only one of the two is
    // visible to the person who wrote it.
    foreach (var plugin in ConsumerPlugins) {
      plugin.Register(services);
    }

    // The canonical temporal form rides here rather than in generated configuration, so that what
    // Entity Framework converts is decided by the model it built and not by a generator's partial
    // discovery of it. Every generated perspective context carries this extension.
    services.AddSingleton<IConventionSetPlugin, CanonicalTemporalConventionSetPlugin>();
    // #3210: a JsonElement member of a document is read as the JSON value it holds. Before the protected members, whose
    // reader a member that has one keeps.
    services.AddSingleton<IConventionSetPlugin, JsonElementMemberConventionSetPlugin>();
    // #2918: after the temporal convention, which would otherwise put its own reader back on a protected date or time.
    services.AddSingleton<IConventionSetPlugin, ProtectedDocumentMembersConventionSetPlugin>();
    // #3139: a perspective document whose two writers (Entity Framework and the atomic upsert) would store a member
    // under different keys fails when the model is built, unless the model opted into aligning them.
    services.AddSingleton<IConventionSetPlugin, DocumentKeyAgreementConventionSetPlugin>();

    // A dictionary inside a perspective document is a value stored as an array of key/value objects (#1911). Entity
    // Framework asks the type mapping source while it discovers a complex type's members, so the mapping has to be
    // answered there. A key lookup on one is translated by DictionaryMemberTranslatorPlugin, above.
    services.AddSingleton<IRelationalTypeMappingSourcePlugin, DictionaryMemberTypeMappingSourcePlugin>();

    // A strongly-typed id is a uuid scalar (#2518): inside a document a UUID string, like a Guid and like the transport
    // writes it, rather than the object {"Value": ...} Entity Framework would otherwise discover. Answered at the same
    // point as the dictionary mapping, for the same reason.
    services.AddSingleton<IRelationalTypeMappingSourcePlugin, WhizbangIdTypeMappingSourcePlugin>();
  }

  public void Validate(IDbContextOptions options) {
    // No validation needed
  }
}

internal sealed class WhizbangOptionsExtensionInfo(WhizbangOptionsExtension extension)
    : DbContextOptionsExtensionInfo(extension) {
  private WhizbangOptionsExtension _extension => (WhizbangOptionsExtension)Extension;

  public override bool IsDatabaseProvider => false;

  public override string LogFragment =>
    _extension.ConsumerPlugins.Count == 0
      ? "WhizbangFunctions "
      : $"WhizbangFunctions(+{_extension.ConsumerPlugins.Count} translator plugin(s)) ";

  /// <summary>
  /// Hashed over the registered plugins, not constant.
  /// </summary>
  /// <remarks>
  /// This and <see cref="ShouldUseSameServiceProvider"/> decide whether two contexts share Entity
  /// Framework's internal service provider. They were a constant zero and an unconditional true,
  /// which was correct while the extension carried nothing: every instance really was
  /// interchangeable. Once it carries the consumer's plugin list it is not -- two contexts
  /// registering different translators would have shared one provider, and whichever built it first
  /// would have decided the translators BOTH used. The plugin list is part of the identity now.
  /// </remarks>
  public override int GetServiceProviderHashCode() {
    var hash = new HashCode();
    foreach (var plugin in _extension.ConsumerPlugins) {
      hash.Add(plugin.PluginType);
    }
    return hash.ToHashCode();
  }

  public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other) =>
    other is WhizbangOptionsExtensionInfo info
    && _extension.ConsumerPlugins.Select(static p => p.PluginType)
         .SequenceEqual(info._extension.ConsumerPlugins.Select(static p => p.PluginType));

  public override void PopulateDebugInfo(IDictionary<string, string> debugInfo) {
    ArgumentNullException.ThrowIfNull(debugInfo);

    debugInfo["Whizbang:Functions"] = "enabled";
    if (_extension.ConsumerPlugins.Count > 0) {
      debugInfo["Whizbang:ConsumerTranslators"] =
        string.Join(", ", _extension.ConsumerPlugins.Select(
          static p => Whizbang.Core.TypeNameFormatter.DisplayName(p.PluginType)));
    }
  }
}

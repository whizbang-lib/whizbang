# EF Core 10 AOT Support

**Last Updated**: December 2025
**EF Core Version**: 10.0
**Status**: Experimental

## Where Whizbang stands (#3105, December 2026)

**Compiled model: works.** `dotnet ef dbcontext optimize` generates a compiled model for a generated Whizbang
context (proven in-process by `tests/Whizbang.Data.EFCore.Postgres.CompiledModel.Tests/CompiledModelGenerationTests.cs` and
against the ECommerce BFF's `BffDbContext`). Two rules keep it that way:

- **Never register a function with `HasDbFunction(...).HasTranslation(...)`.** A compiled model cannot carry the
  translation delegate and `optimize` refuses the whole model. Translate a marker method with an
  `IMethodCallTranslatorPlugin` registered by an options extension (see `JsonbContainmentTranslatorPlugin`), give
  each argument its default type mapping first, and exempt the marker from client evaluation with an
  `IEvaluatableExpressionFilterPlugin`, which is what a registered function got for free. A model-level opt-in is a
  model annotation: annotations survive into the compiled model.
- **A value converter a compiled model re-creates must call public members.** The compiled model is generated into
  the consumer's assembly, so `ConverterFor<T>()` helpers and what their lambdas call are public
  (`PerspectiveDocumentSerialization`, `InfrastructureDocumentSerialization`).
- **A JSON reader/writer the model names by type is a public top-level type with a public static `Instance`.** The
  compiled-model generator (`CSharpRuntimeAnnotationCodeGenerator.CreateJsonValueReaderWriter(Type, ...)`, the same
  on EF Core 10.0.16 and 11.0.1) writes `Type.Instance` only when `Type.IsPublic`, which is false for every nested
  type, and `new Type()` otherwise; it ignores `ConstructorExpression`. The canonical temporal reader/writers were
  nested with private constructors and every perspective row's compiled model failed with CS1729 (#3320).
  `CompiledModelCompilationTests` compiles the generated model with Roslyn, so a model that generates but does not
  compile fails there.
- **A required `JsonElement` property needs a sentinel the provider can render (#3327, found by #3320; EF Core 10.0.16
  with Npgsql 10.0.0, EF Core 11.0.1 with Npgsql 11.0.0).** A compiled model writes each property's sentinel as a code
  literal, and `NpgsqlJsonTypeMapping.GenerateCodeLiteral` renders a `JsonElement` as
  `JsonDocument.Parse(element.ToString())`. The default sentinel, `default(JsonElement)`, renders as
  `JsonDocument.Parse("")`, which throws `JsonReaderException` in `EventBodyRecordEntityType.Create` on the model's
  initialization thread and ends the process. JSON `null` is no better: `JsonElement.ToString()` is empty for it too.
  `EventBodyRecord.EventData` therefore has the sentinel `{}` (`WhizbangModelBuilderExtensions`), which renders as
  `JsonDocument.Parse("{}")`. A sentinel only marks a value as unset for value generation and store defaults, and the
  column has neither, so stored and read data are unchanged. Any new required `JsonElement` property needs the same:
  `CompiledModelCompilationTests.RunTimeModel_RequiredJsonElement_HasASentinelTheProviderRendersAsJsonAsync` runs the
  provider's literal for every `JsonElement` property and fails otherwise. `CompiledModelLoadTests` loads the compiled
  model in a child process of the test host, so a crash while it initializes fails the test, not the host.
- **Keep `Microsoft.EntityFrameworkCore.Design` out of `Whizbang.Data.EFCore.Postgres.Tests`.** It lifts
  `Microsoft.EntityFrameworkCore.Relational` from 10.0.0, the version the library resolves through the Npgsql provider,
  to 10.0.16, and EF behavior differs between them (the JSON key of a renamed nested complex property, and two EF
  defects the library works around). The compiled-model tests live in
  `tests/Whizbang.Data.EFCore.Postgres.CompiledModel.Tests` for that reason.

**No dynamic JSON.** The generated registration no longer calls `NpgsqlDataSourceBuilder.EnableDynamicJson()`
(`[RequiresDynamicCode]`, IL2026/IL3050 in every consumer, and not runnable under native AOT). A framework document in
a `jsonb` column is a value converter over the source-generated options (`InfrastructureDocumentSerialization`,
the wire's default profile; `OptionalConverterFor<T>` where JSON `null` is stored), which reads exactly what Npgsql's
dynamic JSON read, so rows other writers stored still read. Not complex JSON: EF Core Relational 10.0.0 materializes an
empty complex collection as null (dotnet/efcore#38625) and the event store's scope-restore paths failed on it. A query
that needs a member of a converted column reads it through a translator marker (`StoredScopeMember`, `scope ->> 't'`). A raw
`NpgsqlParameter` of type `Jsonb` is bound to JSON text, never to an object. The EF Core test base builds its data
source the same way, so a regression shows up as `Type 'X' required dynamic JSON serialization`.

**Precompiled queries: not solved, and not solvable inside the library as it is built today.** EF's precompiler
(`QueryLocator` in EF.Design) intercepts only a single fluent LINQ chain, rooted at a `DbContext` expression, in the
syntax trees of the project `optimize` runs on. Under native AOT any other query throws `QueryNotPrecompiled`
(`QueryCompiler.ExecuteCore`). So:

- every LINQ query compiled into `Whizbang.Data.EFCore.Postgres.dll` is outside the consumer's project and is never
  intercepted; and many are generic over the perspective model, so they could not be precompiled in the library either;
- a lens query is composed on `ILensQuery<T>.Query`, an `IQueryable` returned from a method, which EF reports as
  `DynamicQueryNotSupported`; a GraphQL filter builds its expression at run time and can never be precompiled;
- `ProtectedQueryCompiler` rewrites queries in `ExtractParameters`, which a precompiled query never calls, and the
  rewrite reads ambient run-time state; `JsonbContainmentSwitch` is also run-time state a build-time compile would fix.

Making the query path AOT-ready means moving library-owned queries into code the Whizbang generators emit into the
consumer's project, as concrete fluent chains, and resolving the lens, GraphQL and protected-document points above.
Those are design decisions recorded on #3105, not mechanical fixes. `EF.CompileAsyncQuery` skips the native AOT
guard (it compiles the shaper with `Expression.Compile()`, interpreted under AOT), but EF does not support that, so it
is not a workaround to reach for.

<!-- upstream-workaround: dotnet/efcore#40022 -->
<!-- upstream-workaround: dotnet/efcore#40023 -->
<!-- upstream-workaround: dotnet/efcore#39428 -->
**EF Core precompiler defects generated queries must avoid** (found by the #3105 spike; each is listed in
`.github/upstream-workarounds.txt`, so the weekly upstream check says when its rule can go):

- dotnet/efcore#40022: an entity type that is generic, or derives from a generic class, gets `UnsafeAccessor` names
  with a backtick and the precompiled code does not compile (CS1056). Masked (#3176): every `PerspectiveRow<TModel>`
  member is `{ get; set; }` and the generated configuration sets `PropertyAccessMode.Property` on each one, so no
  accessor is declared for them. Per member, never model-wide: model-wide property access reaches every `init` member of
  a consumer's model, which precompiled code cannot assign (CS8852). The soft-delete key (#3063) was a private field,
  which this cannot mask, so it is a property too (#3319): `PerspectiveRow.StorageOnlyLifeKey`, hidden
  (`EditorBrowsable(Never)`), `[JsonIgnore]`, `[NotMapped]` (only the generated configuration maps it, as `deleted_id`;
  `PerspectiveRowStorageKeyMappingTests` proves the override on both EF Core lines), and left out of every GraphQL type by
  `PerspectiveRowStorageKeyTypeInterceptor`. Same column, so no migration.
- dotnet/efcore#40023: a `List<T>` reached through its backing field gets a by-value field accessor that throws
  `BadImageFormatException` at run time. Masked (#3176): the generated configuration sets `PropertyAccessMode.Property`
  on every collection in the document that has a non-init setter (`PerspectivePropertyAccess.UseProperties`, paths
  from `CollectionMemberDiscovery`), and WHIZ206 asks for a public setter on a get-only or init-only
  collection in a native AOT build. Models keep `List<T>`; no array rule.
- dotnet/efcore#40026: a JSON complex collection makes a native read throw "Model building is not supported when
  publishing with NativeAOT" (measured on EF Core 10.0.16, 11.0.1 and the 12 daily build). Every mapped perspective
  row had one, `Scope.Extensions`. Worked around (#3297): see "The converted scope" below.
- dotnet/efcore#39428: the precompiler folds a conditional on a captured variable using a stand-in default value and
  drops a SQL branch, so a null-switched predicate returns different rows natively than under the JIT. Do not branch
  on a captured variable inside a precompiled chain; choose the chain outside it.

<!-- upstream-workaround: dotnet/efcore#40026 -->
**The converted scope (#3297, dotnet/efcore#40026).** A perspective row's scope is mapped as one converted jsonb
value (`PerspectiveScopeMapping`, `PerspectiveScopeStorage`) instead of a complex property, the way a polymorphic row
always stored it, so a native read never meets a complex collection.

- **Why.** Before EF Core 12, a native AOT executable cannot read an entity holding a JSON complex collection
  (dotnet/efcore#40026, measured on 10.0.16, 11.0.1 and the 12 daily build), and the scope's `Extensions` is one.
- **One shape for native and JIT, on every EF Core line (owner decision).** There is no switch by build or by line:
  a service that moves between a JIT and a native build never needs a data change, and the JIT tests exercise the model
  a native executable runs (a compiled model is generated from the JIT model). Measured on both lines: every test
  below passes on net10.0 (EF Core 10.0.16, Npgsql 10.0.0) and net11.0 (EF Core 11.0.1, Npgsql 11.0.0).
- **When EF Core ships the fix (EF Core 12 on every supported line), re-evaluate** mapping the scope as a complex
  property again. The stored document is already identical either way, so that would be a mapping change, not a data
  change; it would buy Entity Framework's own translation of the scope's collections, which the rewriter and the two
  table functions below provide today.
- **Stored shape: identical.** The converter writes every key the complex mapping wrote, nulls and `false` included
  (`"c": null`, `"o": null`, `"dec": false`, `"sys": false`), so the column, its indexes and every raw SQL reader are
  unchanged. Both rolling-deploy directions are tested on one table (`PerspectiveScopeStorageRoundTripTests`).
- **Writes.** A change made in place to a tracked row's scope is still saved (a value comparer by stored document), and
  an UPDATE that does not rescope still leaves the scope column out of its SET list, on the atomic statement and on
  the Entity Framework fallback (`BaseUpsertStrategyIsModifiedTests`, `BaseUpsertStrategyCoverageTests`).
- **Queries: everything the complex mapping translated still translates, with the same rows**
  (`ConvertedScopeQueryParityTests` runs each shape on both mappings against one table).
  - Scalar members (`Scope.TenantId == x`, `UserId`, `OrganizationId`, `CustomerId`, `IsSystem`, null checks, ordering,
    projection): the provider reads them as `scope ->> 't'`, the SQL the complex mapping produced. The tenant filter's
    containment rewrite still compiles to `scope @> jsonb_build_object('t', x)` in both containment modes
    (`ConvertedScopeContainmentTests`), and both the GIN index and the tenant expression index still answer it
    (`ConvertedScopeIndexUseTests`, `EXPLAIN`).
  - Shapes with a jsonb operator of their own (`ConvertedScopeQueryRewriter` plants markers): an allowed principal
    (`AllowedPrincipals.Contains(x)`) and an extension matched by key, value or both (`Any(e => e.Key == k && ...)`)
    compile to containment of the scope, which its GIN index answers where the complex mapping read a per-row
    `EXISTS`; any of several principals (`FilterByPrincipals`, `FilterByUserOrPrincipals`, `Any(p => values.Contains(p))`,
    `EF.Functions.AllowedPrincipalsContainsAny`) to `(scope -> 'ap') ?| values`, as the function always compiled;
    `Count`, `Count()` and `Any()` to `jsonb_array_length`.
  - Everything else over either collection (any other operator, inequality, alternatives, predicates reading the row,
    `All`, `Where`, `Select`, element operators, collection projections such as `ToList` and `string.Join`) reads the
    collection's rows through a table function, `wh_scope_extensions(scope)` or `wh_scope_allowed_principals(scope)`
    (migration 1716, SQL functions of one SELECT that the planner inlines; `PerspectiveScopeTables`, mapped by
    `ConfigureWhizbangInfrastructure`), in the array's order, as the complex mapping read them through
    `jsonb_to_recordset`. The row types are keyed by position and mapped to tables excluded from migrations, so no
    schema operation creates them.
  - The rewriter is a query expression interceptor every generated context carries, so it also runs when a query is
    precompiled for a native build.
- **Native proof (2026-12-25).** CI cannot run it yet: the EF Core native host is off until #3105 (see
  `tests/Whizbang.NativeAot.Integration.Tests`). A spike published linux-x64 native executables against packages
  packed from this branch, as a consumer references them, with a compiled model and precompiled queries, on EF Core
  10.0.16 and 11.0.1, against PostgreSQL 17. With the scope as `PerspectiveScopeMapping` maps it, every step passed
  natively on both lines: read a row (scope, principals and extensions intact), filter by tenant, by allowed principal
  and by extension, and insert a row. The control, the scope as the complex property it was, failed the read and the
  insert natively on both lines with "Model building is not supported when publishing with NativeAOT"
  (dotnet/efcore#40026), while its count-only filters passed. The spike also found a separate native blocker for
  #3105: a compiled model of a row whose metadata is a complex property does not compile, because the canonical
  temporal JSON reader EF re-creates for `Timestamp` has no parameterless constructor (CS1729); the spike mapped the
  metadata as a converted value to step around it, and the soft-delete key (#3176) was left unmapped.

**Warnings that remain, and why none is suppressed.**

- `DbContext(DbContextOptions)`: EF Core puts `[RequiresUnreferencedCode]` and `[RequiresDynamicCode]` on both
  `DbContext` constructors unconditionally, and every context must call one, so each consumer context warns IL2026
  and IL3050. It can only be suppressed or moved, never fixed. A suppression is honest only for a context that runs on a
  compiled model with every query precompiled, which a Whizbang context cannot do yet (above), so it would hide a real
  `QueryNotPrecompiled` failure. Whether and where to suppress (each context, the generated registration, or a
  Whizbang base context) is an open decision on #3105.
- Library LINQ projections (for example `EFCoreEventStore`'s `select new EventRow { ... }` and
  `Select(e => new { ... })`) compile to `Expression.Bind`/`Expression.New` calls that warn. Silencing them changes
  nothing: under native AOT the same queries throw `QueryNotPrecompiled`. They go with the precompilation work.
- IL2104/IL3053 from the EF Core, EF Core Relational and Npgsql EF assemblies. EF's own page says publishing "reports
  a number of trimming and NativeAOT warnings... This is expected given the current experimental state of NativeAOT
  support; the final, non-experimental feature will report no warnings." It does not call them safe and gives no
  suppression, so there is no justification to suppress them on.

## Overview

EF Core 10 has **limited AOT support** through precompiled queries and compiled models. However, **many EF Core features remain incompatible with Native AOT**, particularly around migrations and schema management.

## What IS Supported

### ✅ Precompiled Queries (Experimental)
- EF Core can precompile LINQ queries at build time
- Queries are intercepted and replaced with AOT-compatible compiled code
- Enable with `<PublishAot>true</PublishAot>` in your project file
- Use `dotnet ef dbcontext optimize --precompile-queries --nativeaot` command

**Status**: Experimental as of EF Core 10, expect breaking changes

### ✅ Compiled Models
- DbContext model can be precompiled to C# code
- Eliminates reflection during model building
- Generated code may be large and slow to compile

**Limitations**:
- Known to generate non-AOT-compatible code in some scenarios (see [Issue #36817](https://github.com/dotnet/efcore/issues/36817))
- Still produces IL3050 warnings in EF Core 10 RC1

### ✅ Query Execution
- Basic LINQ queries work with precompilation
- Some providers may not support all query patterns

## What IS NOT Supported

### ❌ Migrations and Schema Generation

**The following methods are annotated with `[RequiresDynamicCode]` and will produce IL3050 warnings**:

```csharp
// NOT AOT-compatible:
database.GenerateCreateScript()
database.Migrate()
database.EnsureCreated()
```

**Official Guidance** (from `RequiresDynamicCodeAttribute` in EF Core source):
> "Migrations operations are not supported with NativeAOT.
> Use a migration bundle or an alternate way of executing migration operations."

### ❌ Configuration Binding (Not EF Core-specific)

```csharp
// NOT AOT-compatible:
services.Configure<MyOptions>(configuration.GetSection("MySection"))

// AOT-compatible alternative:
services.AddOptions<MyOptions>()
    .Bind(configuration.GetSection("MySection"))
```

## Enabling AOT Support in Whizbang

### Prerequisites

**Package Versions** (from `Directory.Packages.props`):
```xml
<PackageVersion Include="Microsoft.EntityFrameworkCore" Version="10.0.0" />
<PackageVersion Include="Microsoft.EntityFrameworkCore.Tasks" Version="10.0.0" />
<PackageVersion Include="Npgsql.EntityFrameworkCore.PostgreSQL" Version="10.0.0" />
```

**Project Configuration**:
```xml
<PropertyGroup>
  <PublishAot>true</PublishAot>
</PropertyGroup>
```

### Generating Compiled Models and Precompiled Queries

Run this command in each ECommerce service project that uses EF Core:

```bash
# For each DbContext (BffDbContext, OrderDbContext, InventoryDbContext, etc.):
dotnet ef dbcontext optimize --precompile-queries --nativeaot \
  --context BffDbContext \
  --output-dir Generated/CompiledModel \
  --namespace ECommerce.BFF.API.Generated

# This generates:
# - Compiled model (DbContext without reflection)
# - Query interceptors (precompiled LINQ queries)
```

**When to regenerate**:
- After any change to DbContext or entity configurations
- Typically part of CI/CD publish workflow
- C# interceptors are invalidated by source changes

## Recommended Patterns for Whizbang

### Schema Initialization

**Development/Deployment** (NOT runtime):
- Use `GenerateCreateScript()` in source generators (suppressed IL3050)
- Schema initialization happens once at deployment, not in hot paths
- EF Migration Bundles for production deployments (future consideration)

**Runtime** (AOT-compatible):
- Use compiled models (via `dotnet ef dbcontext optimize --nativeaot`)
- Use precompiled queries for all LINQ queries
- No dynamic schema generation
- Pre-created database schema

### Whizbang's Current Approach

**Source Generator** (`EFCoreServiceRegistrationGenerator`):
```csharp
// Template: DbContextSchemaExtensionTemplate.cs
// Generates EnsureWhizbangDatabaseInitializedAsync()

#pragma warning disable IL3050 // JUSTIFIED: Schema init at deployment, not runtime
var script = dbContext.Database.GenerateCreateScript();
#pragma warning restore IL3050

script = MakeScriptIdempotent(script);
await dbContext.Database.ExecuteSqlRawAsync(script, cancellationToken);
```

**Justification**:
1. Schema initialization runs **once at app startup** (deployment-time), not in hot paths
2. ECommerce sample demonstrates AOT-compatible **runtime behavior** (queries, perspectives)
3. No AOT-compatible alternative exists for schema generation
4. Alternative (migration bundles) requires external tooling and separate deployment artifacts

## Future Outlook

**EF Core Team's Position** (as of December 2025):
- NativeAOT support is **experimental**
- Migration operations will likely **remain incompatible** with AOT
- Focus is on query execution, not schema management
- Migration bundles are the recommended deployment approach for production

**Whizbang's Position**:
- Continue using `GenerateCreateScript()` with suppression for dev/deployment scenarios
- Document clearly that schema init is deployment-time, not AOT runtime
- Investigate migration bundles for production deployments (future enhancement)
- Keep runtime queries AOT-compatible via precompilation

## Testing AOT Compatibility

To verify your app is truly AOT-compatible:

```bash
# Publish with AOT
dotnet publish -c Release -r linux-x64 /p:PublishAot=true

# Warnings to expect (and suppress):
# - IL3050 in schema initialization (justified)
# - IL2026/IL3050 in configuration binding (use AddOptions().Bind())

# Warnings that indicate real problems:
# - IL3050 in query execution (use precompiled queries)
# - IL2057 in Type.GetType() calls (use source generators)
```

## References

- [EF Core NativeAOT and Precompiled Queries](https://learn.microsoft.com/en-us/ef/core/performance/nativeaot-and-precompiled-queries)
- [EF Core Migrations Overview](https://learn.microsoft.com/en-us/ef/core/managing-schemas/migrations/)
- [Migration Bundles](https://devblogs.microsoft.com/dotnet/introducing-devops-friendly-ef-core-migration-bundles/)
- [IL3050 Warning Documentation](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/warnings/il3050)
- [EF Core Issue #36817: Compiled models generate non-AOT compatible code](https://github.com/dotnet/efcore/issues/36817)
- [EF Core Issue #34705: EF Core 9 Native AOT](https://github.com/dotnet/efcore/issues/34705)

## Key Takeaway

**EF Core 10 supports AOT for QUERY EXECUTION (experimental), but NOT for MIGRATIONS or SCHEMA GENERATION.**

Whizbang's use of `GenerateCreateScript()` in source generators for schema initialization is justified because:
1. It runs at deployment-time (startup), not runtime
2. There is no AOT-compatible alternative
3. Runtime queries remain AOT-compatible through precompilation
4. The ECommerce sample demonstrates proper AOT-compatible runtime patterns

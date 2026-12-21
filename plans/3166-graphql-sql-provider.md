# #3166: GraphQL filtering, sorting, paging and projection run natively through a SQL provider

Branch `feat/3166-graphql-sql-provider`, from `aot3/3142-hc16` (`4e3662fbe`: the transport on HotChocolate 16, its own
fields source-generated).

Status: design note written 2026-12-16; owner decisions recorded the same day (below). PR 1 in progress: the
regression baseline on today's LINQ path, then the shared member SQL and the generated member map.

## Progress

| Step | State |
|---|---|
| Read #3166, #3142 and its holes inventory, the #3105 proposal (D5, D10, the guard section) | done |
| Find the SQL Whizbang already builds for perspective members (below, "What is reused") | done |
| Study `HotChocolate.Data.MongoDb` 16.8.2 (filter, sort, projection, paging providers) | done |
| Design note (this file) | done |
| Owner answers Q1 to Q10 | decided 2026-12-16: Q1-Q5 and Q7-Q10 as recommended; Q6 reversed (see "Owner decisions") |
| PR 1, step A: regression baseline on the LINQ path (every member kind, schema and results) | done: 191 tests green, schema pinned; findings below |
| PR 1, step B: `PerspectiveMemberSql` extracted, collective SQL byte-for-byte unchanged | done: golden corpus (95 predicates, SQL, parameters with types, index candidates, refusals) pinned on the old code and unchanged after; Dapper 2357/2357 |
| PR 1, step C: generated member map (`PerspectiveQueryMemberRegistry`, `PerspectiveQueryMemberGenerator`) | done: registry 9 tests, generator 20 tests, and a cross-check that every filter field the built schema offers on each baseline model resolves to a member of the same shape (12 models) |
| PR 2, engine switch (`Whizbang:Core:QueryEngine`, `WhizbangSql` default, `EFCore`), dialect seam and leak test | done |
| PR 2, the provider (filter, sort, paging, projection) and the protected-member guard, over both engines in one baseline | done: 211 cases on both engines, identical schemas pinned (`baseline.graphql`, `baseline.sql.graphql`), only recorded fixes differ |
| PR 2, `char` as a one-character String (output, filter, sort; both engines) | done |
| PR 2, #3178 (lens registration adds `Query`), #3180 (sample catalog on generated lens fields, `DefaultFilter`) | done; the sample builds in both transport variants |
| PR 2, a lens whose implementation customizes its query keeps running through it (WHIZ066, schema-build check) | done |
| PR 2, polymorphic subtype members in filter and sort inputs (SQL engine) | done; the member map now records the discriminator the serializer stores |
| PR 2, vector distance ordering through GraphQL (SQL engine) | done |
| PR 2, `char` binding yields to a host's own | done |
| PR 2, every commit builds in isolation; schema pins independent of XML documentation | done |
| PR 2, docs pages (engine comparison, switch, default filter, WHIZ065, WHIZ066, setup) | done in the docs worktree |
| Native proof (phase 6) | waits on bundle 3 (`feat/aot-wave3`: native GraphQL host, packaged rooting) |

## Owner decisions (2026-12-16)

- Q1 to Q5 and Q7 to Q10: the recommendation on each. New package `Whizbang.Transports.HotChocolate.Postgres`; a
  generated member map; offset cursors now; row-part projection; a missing key reads as the declared default (with a
  changelog entry); SQLite stays on LINQ, JIT-only; every generated lens field moves to the SQL provider with no
  opt-out; a configurable cost cap; two PRs.
- **Q6 reversed.** No member kind may lose filtering or sorting it has today. Before any provider code, a regression
  baseline on today's LINQ path pins, for every member kind (each scalar type, enums, strong ids, nested objects, lists
  of scalars and of objects, dictionaries, abstract and polymorphic members, vectors, physical and document members,
  protected members), what the generated filter and sort input types contain and what a representative query returns.
  The SQL provider must pass the same tests with the identical schema and identical results, except where today's
  result is wrong, which is reported and decided with the owner before it changes.
- Each kind gets a SQL translation: dictionaries through jsonb key access, polymorphic members through the stored type
  discriminator and the subtype's fields, vectors through whatever Whizbang exposes today. Where HotChocolate generates
  no filter field for a kind today, the baseline records it, and adding support is brought back to the owner. A kind
  is left out only when it has no filtering today **and** supporting it needs an owner decision.
- The LINQ-versus-SQL comparison (schema and results) is the regression guard for the whole switch, and covers every
  lens in the samples and in the transport's tests, not only new cases.
- **Clarified the same day:** a result that changes because today's behavior is wrong is fixed without waiting, and
  recorded as an intentional difference in the baseline comparison (the case, the old result, the new result, why the
  old one was wrong) and in the changelog. Existing functionality stopping is never accepted: a filter or sort field
  that exists today disappearing, an operation that works today becoming unsupported or erroring, or a query that
  returns correct results today returning different ones. Those are blockers to fix.
- PR 1 is the baseline, the shared member SQL extraction (with proof the collective compiler's SQL is byte-for-byte
  unchanged) and the generated member map. PR 2 is the provider. The native proof waits for bundle 3.

## Where this starts

Two independent reasons stop a GraphQL filter on a lens from running natively (measured in #3142,
`aot-holes-inventory.md` sections 2 to 5):

1. `HotChocolate.Data` turns the `where:` syntax tree into a LINQ `Expression` and closes generic helpers over the
   field's CLR type at run time (`FilterExpressionBuilder.CreateAndConvertParameter<T>`, `Enumerable.OrderBy<T,TKey>`,
   `EnumOperationFilterInputType<T>`, `List<T?>` in `InputParser.CreateList`). A native binary has no code for those
   instantiations over value types, so every number, date, Guid, enum and strong id filter or sort fails.
2. Even a clean expression is an `IQueryable` composed per request, and EF Core under native AOT runs only queries it
   precompiled at build time.

The owner decided (#3105 D5, 2026-12-16) to build a provider that skips both: HotChocolate's filter syntax tree goes
straight to parameterized SQL over the perspective table, executed through Npgsql, never through LINQ or EF Core's
query pipeline. This is the shape `HotChocolate.Data.MongoDb` already uses for Mongo.

## How HotChocolate.Data.MongoDb does it (16.8.2, read-only study)

| Concern | Mongo provider | What it shows |
|---|---|---|
| Filtering | `MongoDbFilterProvider : FilterProvider<MongoDbFilterVisitorContext>`; `CreateBuilder<T>` returns an `IQueryBuilder` whose `Prepare` visits the argument literal (`context.ArgumentLiteral<IValueNode>`) with a `FilterVisitor<TContext, TDefinition>` and whose `Apply` calls `executable.WithFiltering(definition)` | The provider never touches LINQ: it walks the literal and produces its own definition type |
| Field handlers | One `FilterOperationHandler` per operation (`eq`, `neq`, `in`, `nin`, the eight comparables, the string six, list `all`/`any`/`none`/`some`) plus a default field handler that pushes the path for a nested object; registered with `descriptor.AddFieldHandler(X.Create)` | A field no handler `CanHandle` fails **at schema build**, which is the hook for "unsupported is a schema-time error" |
| Value parsing | `InputParser.ParseLiteral(value, field, runtimeType.Source.MakeArrayType())` | The `MakeArrayType` and `InputParser.CreateList` path is exactly the native failure #3142 measured for `in` over value types; Whizbang's handlers must not copy it |
| Sorting | `MongoDbSortProvider : SortProvider<TContext>`, same `IQueryBuilder` shape, `WithSorting` | Same pattern |
| Projection | `MongoDbProjectionProvider : ProjectionProvider`, a selection visitor, `WithProjection` | Same pattern |
| Paging | `MongoDbCursorPagingProvider : CursorPagingProvider`, handler created with `MakeGenericMethod(elementType)`; `CursorPagingHandler<TQuery, TEntity>` with an offset algorithm (`skip`/`limit`) and a parallel `COUNT` when `totalCount` is selected | The paging handler is the one place it reflects; Whizbang closes its handler at compile time instead |
| Execution | The resolver returns an `IMongoDbExecutable` (`IExecutable<T>`): a deferred query that the filter, sort and projection builders refine, and that paging or HotChocolate's executable handling runs | The deferred-executable object is where Whizbang anchors the scope filter |
| Fallback | `Apply` returns silently when `context.Result` is not its executable | Whizbang must **throw** there instead (no silent fallback; see "Unsupported operations") |

## Extension points Whizbang uses

All of it lives behind a **named convention scope** (`"Whizbang"`), so the generated lens fields use the SQL provider
and nothing else in a consumer's schema changes: a consumer's own `[UseFiltering]` resolver over an `IQueryable` keeps
HotChocolate's default (queryable) convention.

| Extension point | Whizbang type (proposed) | Job |
|---|---|---|
| Filter convention | `WhizbangSqlFilterConvention : FilterConvention`, registered under scope `"Whizbang"` | The default operations and operation input types, plus a static `BindRuntimeType<TEnum, EnumOperationFilterInputType<TEnum>>()` per enum the lens models use (emitted by the generator, so ILC sees each instantiation) and the existing `WhizbangIdOperationFilterInputType` binding; `Provider(new PerspectiveSqlFilterProvider(...))` |
| Filter provider | `PerspectiveSqlFilterProvider : FilterProvider<PerspectiveSqlFilterContext>` | `IQueryBuilder.Prepare` visits the literal into a `SqlPredicate` (a sealed type with no public string constructor); `Apply` hands it to the executable |
| Field handlers | `PerspectiveSqlEqualsHandler`, `...NotEquals`, `...In`, `...NotIn`, the eight comparables, `...StringContains/StartsWith/EndsWith` and their negations, `...ListAll/Any/None/Some`, `PerspectiveSqlObjectFieldHandler` (nested object path), `PerspectiveSqlAndOrCombinator` | One SQL emitter per operation, all calling the shared member SQL (below). `CanHandle` checks the generated member map at type completion, so an unmapped member is a schema error |
| Sort convention, provider, handlers | `WhizbangSqlSortConvention`, `PerspectiveSqlSortProvider : SortProvider<TContext>`, ascending and descending handlers, a nested object handler | `ORDER BY` terms over the same reads the filter uses |
| Projection | `PerspectiveSqlProjectionProvider : ProjectionProvider` | Records which row parts are selected (`data`, `scope`, `metadata`, the system fields) to build the column list |
| Paging | `PerspectiveSqlCursorPagingProvider : CursorPagingProvider`, handler `PerspectiveSqlCursorPagingHandler : CursorPagingHandler<PerspectiveSqlQuery, object>` (closed at compile time, no `MakeGenericMethod`) | `LIMIT`/`OFFSET` slice, `COUNT(*)` only when `totalCount` is selected |
| Executable | `PerspectiveSqlQuery<TModel> : IExecutable<PerspectiveRow<TModel>>` | Holds the scope predicate (fixed at creation), the filter, the sort, the projection; builds and runs one statement; materializes rows |
| Generated field | `GraphQLLensTypeGenerator` emits `.UsePaging<TRow>(... ProviderName = "Whizbang" ...)`, `.UseProjection(scope)`, `.UseFiltering<TFilter>("Whizbang")`, `.UseSorting<TSort>("Whizbang")` and `.Resolve(ctx => ctx.Service<IPerspectiveSqlQuerySource<TModel>>().Create(lensQueryScope))` | The resolver no longer returns `ILensQuery<T>.Query` |

## What is reused, and what is not a second translator

Whizbang already translates member comparisons to PostgreSQL SQL in **`CollectivePredicateSqlCompiler<TModel>`**
(`src/Whizbang.Data.Postgres/Collective`, about 1000 lines). Its input is a LINQ expression, but its valuable part is
below the expression walk: `ResolvedColumn`, `_storeTypeOf`, `_typedRead`, `_strongIdColumn`/`_strongIdRead`, `_bind`
and the stored-scalar conversions, declared-default (`AbsentAs`, #1044, #2953) and null-in-list (#2998) rules, the
`char` cast (#2954, #2986), physical-column resolution through `CollectivePhysicalColumns` and
`PerspectivePhysicalFieldRegistry`, and the rule that every read is written exactly as the `[Indexed]` index
expression (`JsonIndexSql.Expression`, locked by `CollectiveJsonIndexUsageTests`).

The plan is **one member-SQL layer, two front ends**:

1. Extract that layer from `CollectivePredicateSqlCompiler` into `PerspectiveMemberSql` (in `Whizbang.Data.Postgres`),
   keyed by a **member descriptor** (json key path, CLR type category, store type, physical column, strong id,
   temporal kind, enum stored form, declared default, protected storage) instead of a `PropertyInfo`. The collective
   compiler keeps its expression walk and calls the extracted layer; its tests stay unchanged and must stay green
   (they are the proof the extraction changed nothing).
2. The GraphQL handlers are the second front end over the same layer. They add only what an expression front end
   never needed: string pattern operators, list quantifiers, `ORDER BY` terms.

Other reuse:

| Need | Existing code |
|---|---|
| Containment for equality on an unindexed document member | The document shape `JsonbContainmentSql` builds and the exclusions `JsonbContainmentRewriter` applies (dates, enums, binary floating point, collection members, null literals). Today both are EF `SqlExpression` builders; the provider binds the nested document as one `jsonb` parameter (`data @> @p::jsonb`), and a matrix test asserts the parameter's JSON equals what `JsonbContainmentSql` produces for the same member and value |
| Scope filter semantics | `ScopeFilterBuilder.Build` (Core) produces `ScopeFilterInfo`; `EFCorePostgresLensQuery.ApplyFilterInfo` and `PrincipalFilterExtensions` define the predicates (tenant, organization, customer, user, principals with the user-or-principal OR). The SQL form is the one EF already emits: `scope->>'t' = @t`, `scope->'ap' ?\| @principals` |
| Live and deleted records, expiry | `PerspectiveLifeKeys.LivePredicate` (used by the Dapper store), `PerspectiveTtlRegistry` (the rule `LensExpiryFilter` applies) |
| Row materialization | The Dapper store's read: `SELECT data, <split columns>`, `ProtectedDocuments.PrefetchStoredKeysAsync`, source-generated `JsonTypeInfo`, `SplitPhysicalFieldRegistry` hydration through `NpgsqlPhysicalColumnReader`, `PerspectiveDataCoalescer` |
| Protected members | `ProtectedIndex.Hash`/`HashAll` for the value side; the stored side is `jsonb_extract_path_text(data, 'Member', 'h')`, the expression `ProtectedIndexTranslator` emits and the hash index is built over |
| Table name | `PerspectiveStoreNames` (#2773: reads go to the read-contract name the EF lens maps) |
| Command | `WhizbangNpgsqlCommand` |

**Member metadata is generated, not reflected.** The collective compiler reads `[JsonPropertyName]` with
`GetCustomAttribute` and walks `PropertyInfo`s; that is tolerable there (suppressed IL2026/IL3050) but not in a
provider whose whole purpose is native execution. The perspective generator already knows every fact the descriptor
needs (it emits the physical-field, member-default, index and protected registries), so it emits one more per model:
`PerspectiveQueryMembers<TModel>`, a map from member path to descriptor, registered without reflection like the
others. The GraphQL handlers look up `IFilterField.Member.Name` along the path in that map.

## Operation coverage

"Read" below is the member's read from `PerspectiveMemberSql`: the physical column for a `[PhysicalField]`, the typed
index expression `((data ->> 'X')::<store type>)` for a member with a store type, the dual-form uuid read for a strong
id, `data ->> 'X'` for text. Nested paths use the same forms over `data -> 'A' ->> 'B'`. Every value is a bound
parameter with an explicit `NpgsqlDbType`.

| Operation | SQL | Index that answers it | Notes |
|---|---|---|---|
| `eq` (string, unindexed) | `data @> @doc::jsonb` | `gin(data)` when the model builds it (`DocumentMatching.BuildsDataIndex`); otherwise `data ->> 'X' = @p` | Containment only where `JsonbContainmentRewriter` allows it (same exclusions) |
| `eq` (indexed or typed member) | `<read> = @p` | the member's `[Indexed]` btree, or the physical column's index | |
| `eq: null` | `<read> IS NULL` | btree (IS NULL is indexable) | An absent key and a JSON null both read as NULL |
| `neq` | `(<read> <> @p OR <read> IS NULL)` | none (a negation) | C# `!=` semantics, as EF translates it today |
| `in` / `nin` | `<read> = ANY(@p::<type>[])` / `NOT (COALESCE(<read> = ANY(@p), FALSE))` | btree for `in` | One array parameter, so statement text does not grow with the list; a listed null becomes `OR <read> IS NULL` (#2998 rule) |
| `gt`, `gte`, `lt`, `lte` and `ngt`... | `<read> > @p` etc.; the negated forms as `NOT (COALESCE(..., FALSE))` | btree on the typed read | A text read is never ordered as text for a number; temporal values bind as the stored microsecond count (`CanonicalTemporalFormat`) |
| `contains` / `ncontains` | `strpos(<read>, @p) > 0` | none (sequential within the scope-narrowed rows) | The form Npgsql's EF provider emits for `string.Contains`, case-sensitive as today |
| `startsWith` / `endsWith` and negations | `<read> LIKE @p ESCAPE '\'` with `%`, `_` and `\` escaped **in the bound value** | none today (no `text_pattern_ops` index exists) | |
| `and` / `or` | `(a AND b)`, `(a OR b)` | per operand | HotChocolate's language has no `not`; negation exists only as the `n*` operations, each handled above |
| Nested object (`data: { address: { city: { eq } } }`) | path pushed by the object field handler | per member | |
| List `some` (scalar list) | `data -> 'Tags' @> jsonb_build_array(@p)` for `eq`; otherwise `EXISTS (SELECT 1 FROM jsonb_array_elements(data -> 'Tags') e WHERE <pred over e>)` | `gin(data)` for the containment form | |
| List `some` / `none` / `all` (object list) | `EXISTS (...)`, `NOT EXISTS (...)`, `NOT EXISTS (... WHERE NOT COALESCE(<pred>, FALSE))` | none | Element reads are the same member SQL rooted at the element alias |
| List `any: true/false` | `jsonb_array_length(COALESCE(data -> 'Tags', '[]')) > 0` / `= 0` | none | |
| Enum | compared in its stored form: the underlying number by default, the name under a string enum converter (from the descriptor) | btree on the typed read | Filter type bound statically per enum (generated) |
| Strong id (`[WhizbangId]`) | both stored forms, exactly the `_strongIdRead` expression the `[Indexed]` id index is built over; `in`/`nin` as one `uuid[]` | btree on the strong id read | Elements of `in` parsed one by one through the id scalar, so `List<TId>` is never created (closes the #3142 `in`/`nin` hole) |
| Row id, `createdAt`, `updatedAt`, `version` | the real columns | primary key, `created_at` btree | |
| Scope fields (when `IncludeScopeInFilters`) | `scope ->> 't'` etc. | the `scope` btrees | Only ever narrows: the enforced scope is ANDed regardless |
| Metadata fields (when `IncludeMetadataInFilters`) | `metadata ->> 'X'` | `gin(metadata)` for containment when the model builds it | |
| Protected member, indexed | `eq`, `neq`, `in`, `nin` rewritten to `jsonb_extract_path_text(data, 'M', 'h') = @hash` (`= ANY(@hashes)`), hash computed with `ProtectedIndex.Hash`/`HashAll` | the member's hash index | The plaintext never reaches the database |
| Protected member, sealed | not in the filter or sort input type at all | n/a | See "Scope and guard" |
| Null semantics overall | A comparison with a NULL read is false, as a lifted comparison is in C#; under a negated operation the comparison is coalesced to false first so `ngt: 5` matches a null (the collective compiler's rule); a member with a declared default reads an absent key as that default (#1044) | | Q5 asks whether to keep the default rule (recommended) |
| Dictionaries, polymorphic abstract members, vectors | jsonb key access; the stored type discriminator plus the subtype's fields; what Whizbang exposes for vectors today | | Pinned first by the baseline; nothing that works today is dropped (owner, Q6) |

## Scope and the protected-member guard: applied by the provider, never by the query author

**Scope.** The generated resolver does not return a queryable; it calls
`IPerspectiveSqlQuerySource<TModel>.Create(queryScope)`, framework code that:

- builds `ScopeFilterInfo` with `ScopeFilterBuilder` from `IScopeContextAccessor.Current` and the lens's query scope
  (default `QueryScope.Tenant`, as `EFCorePostgresLensQuery` does), and **fails closed** with the same exception
  `ScopedAccessHelper` throws when the scope needs a context and none is present;
- renders it once into the query's fixed preamble: `<scope> AND <live record> AND <not expired>`.

`PerspectiveSqlQuery<TModel>` has no member that replaces or removes the preamble. The filter can only be ANDed:
`WHERE (<preamble>) AND (<filter>)`, and `<filter>` is a `SqlPredicate` that only the visitor can construct. A
request's `or` lives entirely inside the parenthesized filter, so it cannot widen past the scope.

**Guard.** Three points, so no path skips it:

1. **Schema build.** Sealed members (storage resolving to ciphertext) are left out of the lens's filter and sort input
   types, so a query naming one fails GraphQL validation. Unlike EF's precompile-time check (#3105 D4), the schema is
   built in the running service, where `ProtectedDocuments.Current` and the service default exist, so the resolution
   is exact.
2. **Translation.** The handlers check the descriptor again and throw `ProtectedDataException` on a sealed member
   (defense in depth if a consumer adds a field to the input type by hand), and write the hashed form for an indexed
   member's `eq`/`neq`/`in`/`nin`. Any other operation on an indexed member is a schema-time omission like a sealed one.
3. **Materialization.** Rows are read through the same protected-document path the stores use, so projection opens
   sealed values with the service's keys exactly as a lens read does today.

**Tests that fail if the design flips:**

- `EveryStatement_StartsWithTheScopePreamble`: a generated set of filter trees (nested `and`/`or`, every operation)
  rendered against a tenant scope; each statement's `WHERE` is the preamble ANDed with the filter.
- `OrFilter_CannotReadAnotherTenant` (integration): rows in two tenants, an `or` whose second arm matches only the other
  tenant, zero rows returned from it.
- `MissingScopeContext_FailsClosed`.
- `SealedMember_IsNotInTheFilterOrSortType` and `SealedMember_ReachedByHand_IsRefused`.
- `IndexedMemberLookup_SendsOnlyTheHash` (the plaintext is not among the bound parameters).
- `GeneratedLensField_UsesTheSqlProvider` and `QueryBuilderApply_OnANonSqlResult_Throws` (below).

## Parameterization

- Every value is an `NpgsqlParameter` with an explicit type; there is no code path that formats a value into text.
  Lists are one array parameter.
- Identifiers (json keys, column names, the table) come only from generator-emitted metadata and
  `PerspectiveStoreNames`, never from the request: the request selects a GraphQL field, the field maps to a
  descriptor. JSON keys must be literals in the SQL so the planner matches them to expression indexes, so they go
  through one quoting helper (single quotes doubled), with a test that a key containing a quote is escaped and a test
  that every read equals the index expression the schema builds (`JsonIndexSql.Expression`, as
  `CollectiveJsonIndexUsageTests` does today).
- Statement text depends only on the filter's shape, so Npgsql's automatic preparation sees a bounded set of statements.

## Unsupported operations fail, never fall back

- **Schema time.** Handlers are registered only for supported operations, and each `CanHandle` also requires a
  descriptor for the member. A field no handler accepts makes HotChocolate fail the schema build; Whizbang wraps that in
  a message naming the lens, the member and the operation, with a WHIZ diagnostic id from the registry.
- **Build time.** The GraphQL generator reports a lens whose model has a member the SQL map cannot describe (Q6), at the
  lens declaration, rather than leaving it to the first schema build.
- **No LINQ fallback.** The Whizbang `IQueryBuilder.Apply` throws when `context.Result` is not a
  `PerspectiveSqlQuery` (the Mongo provider returns silently there). Generated lens fields bind only to the `"Whizbang"`
  convention scope, and a test asserts it for every generated field.

## Paging

- HotChocolate's relay cursor connection, with HotChocolate's standard offset cursors, as the queryable handler
  produces today: the slice is `ORDER BY <sort terms>, id LIMIT @take OFFSET @skip`. The trailing `id` makes the order
  total, so pages never overlap or skip rows that tie on the sort key.
- `totalCount` runs `SELECT count(*)` with the same `WHERE` only when the selection asks for it.
- Index needs: none new. Without a sort the order is `id` (primary key). With a sort, an indexed or physical member is
  served by its btree; an unindexed one sorts the scope-narrowed rows, as it does today, and the request-composed
  exposure is already registered for WHIZ306 (`QueryExposureRegistry`), which is the advisory that tells the owner to
  index it.
- Keyset cursors are better for deep pages but need every sort key indexed and an AOT-safe cursor key encoder
  (HotChocolate's `GreenDonut.Data` keyset helpers are the reflection-heavy part of #3142 section 6). Q3.

## Projection

The projection provider decides the column list by **row part**: `data` (plus the split-mode columns needed to hydrate
it) only when `data` is selected, `scope` and `metadata` only when selected, the system columns always (they are
cheap). Within `data` the whole document is read and deserialized: the source-generated `JsonTypeInfo`, protected
members and split hydration all work on the whole model. Narrowing to selected members is Q4.

## Coexistence with the EF Core path on JIT hosts

**One path for both** (#3105 D10): the generated lens fields use the SQL provider on every host with the Postgres
driver, JIT or native, so the JIT suites run exactly what native hosts run. Reasons not to keep LINQ on JIT were looked
for and none holds for generated fields: the EF features that GraphQL could reach today and the provider does not
replicate (vector ordering, discriminator filters, consumer-composed LINQ) are not expressible in HotChocolate's filter
language. What stays on LINQ, JIT-only:

- a consumer's own resolver returning `ILensQuery<T>.Query` (or `Scope(...).Query`) with `[UseFiltering]`; it keeps
  HotChocolate's default convention, and the #3105 work refuses it under `PublishAot` with a diagnostic;
- hosts on the SQLite driver (Q7).

Connection: on an EF Core host the provider runs on the context's `NpgsqlConnection` (`Database.GetDbConnection()`),
which needs no query pipeline and enlists in an ambient transaction; on a Dapper host, the driver's data source. Each
driver's generated registration registers `IPerspectiveSqlQuerySource<TModel>` for its models, so a consumer registers
nothing (turnkey).

## Effect on query plans and the hot path

- The claim, upsert and apply paths are untouched: this is read SQL only, no new writes, no migration.
- Reads use indexes that exist today: the `scope` btrees (`((scope->>'t'))`, and user, organization, customer),
  `gin(scope)` for the scope document, the primary key, `created_at`, `[Indexed]` btree expression indexes (the read is
  written identically), physical-column indexes, `gin(data)` and `gin(metadata)` containment where the model builds
  them, and the protected hash indexes. The principal test `scope -> 'ap' ?| @principals` is not index-served today on
  either path; the tenant btree narrows first, the same as the EF path.
- No new indexes are proposed. Integration tests pin index use by asserting the emitted read is the index expression
  (deterministic), plus an `EXPLAIN` check under `enable_seqscan = off` for the tenant plus indexed-member case.

## Native AOT proof plan

1. Depends on the native GraphQL test host bundle 3 is adding (a native-published host with the HotChocolate rooting
   descriptor and `NativePostgres` from `Whizbang.NativeAot.Integration.Tests/Infrastructure`), and on #3142's rooting
   decision for HotChocolate itself.
2. One lens model covering every row of the coverage table: string, int, long, decimal, double, bool, Guid,
   DateTimeOffset, DateOnly, an enum, a strong id, a nested object, a list of strings, a list of objects, a
   `[PhysicalField]` in split and in both modes, an `[Indexed]` member, an indexed protected member and a sealed one.
3. One case table (query, variables, expected row ids) compiled into both the JIT integration project and the native
   host; both runs must return the same ids and the same SQL text. The value-type cases (`decimal gt`, `Guid eq`, enum
   `eq`, strong id `in`, `price: DESC`) are the ones #3142 saw fail natively and are the acceptance cases.
4. The native host treats IL2026/IL3050 from Whizbang assemblies as errors; HotChocolate's own warnings are scoped per
   #3142's decision 3.

## Implementation phases (after the owner's answers)

| Phase | Content | Tests |
|---|---|---|
| P1 | Extract `PerspectiveMemberSql` from `CollectivePredicateSqlCompiler`; collective compiler calls it | existing collective suites unchanged and green; new unit tests per member kind |
| P2 | Generated `PerspectiveQueryMembers<TModel>` map (perspective generator) | generator snapshot and registry tests; a test that the map agrees with the index registry |
| P3 | Filter convention, provider, handlers, combinator, `SqlPredicate` | unit tests per coverage row (SQL text and parameters); schema-time failure tests |
| P4 | `PerspectiveSqlQuery<TModel>`, scope preamble, materialization, sort, projection, paging handler | unit and integration (Postgres) tests, the scope and guard tests above |
| P5 | Driver registrations (EF Core and Dapper), generated lens field switched to the `"Whizbang"` scope | component tests on both drivers; the existing transport integration suite re-run on the new path |
| P6 | Native AOT case table in the bundle 3 host | native run green |
| P7 | Docs page (design, reasons, coverage table) linked to the design-lock tests both ways; changelog | docs build |

## Open questions for the owner

1. **Package placement.** (a) A new package `Whizbang.Transports.HotChocolate.Postgres` (HotChocolate.Data plus
   Whizbang.Data.Postgres plus Npgsql); (b) inside `Whizbang.Transports.HotChocolate`, which would then depend on
   Npgsql; (c) inside `Whizbang.Data.Postgres`, which would then depend on HotChocolate. **Recommendation: (a)**: the
   transport stays storage-neutral and the data package stays transport-neutral; the generated registration adds it
   when both are referenced.
2. **Member metadata source.** (a) A generated per-model map, the GraphQL provider using it now and the collective
   compiler moved onto it in a follow-up; (b) both keep reading `PropertyInfo` and attributes at run time. **Recommendation:
   (a)**; (b) is the reflection the provider exists to avoid.
3. **Cursors.** (a) Offset cursors now (parity with today's queryable handler, no index requirement); (b) keyset
   cursors now, requiring indexed sort keys. **Recommendation: (a)**, keyset as a post-1.0 follow-up issue.
4. **Projection granularity.** (a) Row parts, whole document read (simple, matches protected and split-mode
   materialization); (b) per-member `jsonb_build_object` projection, opening only the sealed members selected.
   **Recommendation: (a)**; revisit (b) only if a measured lens shows document size or key fetches dominating.
5. **Declared defaults in filters.** (a) A member with a declared default reads an absent key as the default in a filter,
   as the collective compiler does (#1044), so a filter agrees with the value the client sees; (b) parity with today's
   EF lens path, which compares the raw key and drops such rows. **Recommendation: (a)**; it is a behavior change on JIT
   hosts and goes in the changelog.
6. **Members the SQL map cannot describe** (dictionaries, abstract polymorphic members, vectors, computed members).
   (a) Leave them out of the generated filter and sort types, with a build-time info diagnostic; (b) a build-time error
   on the lens. **Recommendation: (a)**. **Owner: reversed.** Nothing that filters or sorts today may be dropped; each
   kind gets a translation (see "Owner decisions").
7. **SQLite driver.** (a) The SQL provider is Postgres-only; SQLite hosts keep the queryable convention (JIT-only);
   (b) a SQLite dialect of the member SQL. **Recommendation: (a)**: no SQLite host targets native AOT today.
8. **Switching JIT hosts now** (D10 applied to GraphQL). (a) Every generated lens field moves to the SQL provider in
   this PR, no opt-out; (b) opt-in first. **Recommendation: (a)**: one path, and an opt-out is a second path to test.
   It is pre-1.0 and observable (Q5, error messages, `neq` null handling stays as EF does it today).
9. **Request cost bound.** A deep `or` of list quantifiers can produce an expensive statement. (a) A default bound on
   filter nodes and list-quantifier depth (for example 50 and 2) failing with a GraphQL error, configurable in
   `WhizbangGraphQLOptions`; (b) rely on HotChocolate's cost analysis and the database statement timeout.
   **Recommendation: (a)**, as a cheap guard on top of (b).
10. **One PR or two.** (a) Everything in one PR as the issue says; (b) P1 and P2 (the extraction and the generated map,
    useful on their own) first, the provider second. **Recommendation: (b)**: the extraction touches the collective
    hot-path compiler, and reviewing it apart from a new feature makes "changed nothing" easy to verify.
11. **`char` members** (new, from the baseline). Today a `char` member stops the service's GraphQL schema from building.
    (a) Map `char` to a one-character string scalar with string operations, stored and compared as the collective
    compiler already does (`character(1)`); (b) leave it unsupported. **Recommendation: (a)**, in PR 2.
12. **Subtype members of abstract members** (new). Today only the base type's members are offered. (a) Offer each
    subtype's members under a per-subtype field (`shape: { asCircle: { radius: { gt: 1 } } }`), translated to the stored
    discriminator plus the member; (b) keep base members only. **Recommendation: (b) in PR 2** (identical schema), (a)
    as a follow-up issue if wanted, since it changes the schema.
13. **Vector distance ordering through GraphQL** (new). Today GraphQL offers a vector only as a list of floats.
    (a) Add a distance ordering argument (pgvector operators) to lenses over models with a vector; (b) keep today's
    surface. **Recommendation: (b) in PR 2**, (a) as a follow-up issue.

## What the baseline found (PR 1, step A)

`tests/Whizbang.Transports.HotChocolate.Postgres.Integration.Tests`: a service started once through the turnkey EF Core
registration, every row written by the perspective worker from an event published as a caller in the row's tenant (the
only writer of promoted columns and sealed members), the generated lens fields over every member kind, 186 cases with
answers worked out by hand from the seed with C# semantics, the full schema pinned in `Baseline/Schema/baseline.graphql`,
and paging and projection tests. 180 cases answer correctly today; the other six are intentional differences.

| Member kind | Today (schema) | Today (results) | For the SQL provider |
|---|---|---|---|
| Every scalar (string, int, long, short, byte, uint, decimal, double, float, bool, Guid, DateTime, DateTimeOffset, DateOnly, TimeOnly, TimeSpan), nullable forms, enums, strong ids | full operation set | correct, including null semantics (`neq` keeps nulls, `ngt` keeps nulls, `in` with null) and PostgreSQL's ordering (nulls last, collation order for text) | identical |
| `char` | **schema build fails for the whole service** ("The type of the member Grade ... is unknown"), pinned in `UnsupportedMemberKindBaselineTests` | n/a | no filtering today; supporting it is an owner decision (Q11) |
| Nested objects, optional nested objects | full | correct (a missing optional object reads as null: `neq` keeps it) | identical |
| Lists of scalars and of objects | `all`/`none`/`some`/`any` | correct | identical |
| Dictionaries | offered as a list of key/value pairs | **every key or value filter errors** in HotChocolate's own expression builder | intentional difference: make them work through jsonb key access |
| Abstract (polymorphic) members | the base type's members only; subtypes' members not offered; sorting by base members | a single abstract member works; **a filter on a list of them errors** (EF Core cannot look into the opaque document) | intentional difference for the list; offering subtype members is an owner decision (Q12) |
| Vectors (`float[]` with `[VectorField]`) | a list of floats (`some`/`all`/`none`/`any` with float operations); no distance ordering | correct | identical; distance ordering through GraphQL is an owner decision (Q13) |
| Physical columns (Extracted and Split) | as the member's type | correct | identical |
| Protected, plaintext storage | full | correct | identical |
| Protected, sealed | **offered in filter and sort inputs** | a filter or sort on it is refused (an error) | keep the fields (no field may disappear) and keep refusing at translation; the design note's "omit at schema time" is withdrawn |
| Protected, sealed and indexed | offered | **the hashed `eq`/`in` lookup errors** (its hash parameter fails to evaluate) | intentional difference: make the hashed lookup work |
| Protected, projection | n/a | **a sealed member selected through a lens field returns the envelope stored in the row** (ciphertext, key ids and, for an indexed member, its lookup hash), not its value | intentional difference: return the opened value; a security review item (the lookup hash leaves the database) |
| The transport tests' lenses and the samples' models | as generated | correct (paging, `MaxPageSize`, filter-only lens refuses `order`) | identical |

Also found:

- A generated lens field extends the host's query type, so a host with no query type of its own fails to build its
  schema. The baseline declares one; making the registration add it is a turnkey follow-up.
- The member map's first cross-check run found strong ids declared with `[WhizbangId]` classed as composites: their
  `IWhizbangId` implementation is another generator's output, which a generator does not see. The attribute now says so,
  pinned by a generator test.
- `IPerspectiveStore<T>.UpsertAsync` on a model with promoted fields leaves the promoted columns NULL (only the worker
  fills them), so filters on those fields find nothing for rows written that way. Not in this issue; a follow-up to
  confirm whether it is a defect or an unsupported use.

## Risks found while planning PR 1

- **Convention scope and type names.** A named HotChocolate convention scope can change the generated filter and sort
  type names, which would break "identical schema". PR 2 must either keep the default scope or prove the names are
  unchanged; the schema baseline is what catches it.
- **The samples' GraphQL fields are hand-written LINQ resolvers** (`CatalogQueries` in the ECommerce BFF returns
  `ILensQuery<T>.DefaultScope.Query` projected to the model, with a `DeletedAt == null` default filter), not generated
  lens fields. The generated-field switch does not reach them; moving them needs a lens-level default predicate, an
  owner question for PR 2. The baseline covers lenses over the samples' models so the comparison includes them.

## Traps noted while designing

- The Mongo provider's value parsing (`MakeArrayType` plus `InputParser`) is the measured native failure; Whizbang's
  handlers parse list literals element by element through the leaf type.
- `Apply` returning silently on an unexpected result (Mongo) would be a silent fallback; Whizbang throws.
- A temporal member whose key still holds a rendering makes the bigint cast fail the statement (the collective
  compiler accepts that, since the canonical temporal rewrite settles rows at startup). For GraphQL that is an error
  for the request, never a wrong answer; the stored-form settlement is the remedy, not a text fallback.
- Reads target the read-contract name (#2773), not the store, as the EF lens does.

## Closing the coverage gap (2026-12-21)

- The 33 uncovered new branches are closed: refusal tests below GraphQL for each `?? throw` in both translators, a
  host row type test for the row fields with no column or no member, contract tests on three internal seams no request
  reaches (the provider's filter merge, a value's coercion for text matches and non-leaf operations, a field without a
  runtime type naming no subtype, and the dialect's Guid check), and dialect tests for the row columns, undescribed
  elements and promoted columns. One member-level exclusion: the lens implementation discovery's getter lookup, whose
  null accessor list the parser never produces (pinned by a test).
- Found on the way and fixed with TDD: an ordering against null and an `any` given null were answered instead of
  refused (HotChocolate refuses both; baseline cases now hold both engines to it); an `any` on a list-of-lists element
  handed the dialect a path with no member; the dialect failed with a NullReferenceException on a quantifier or
  subtype test with nothing to range over.
- The branch and develop have two merge bases (4cc6c7bc6 and 4e3662fbe, from #3142). Against the first, the gate lists
  ten lines and one branch of #3142's HotChocolate 16 code, byte-identical to develop; merging develop into the branch
  removes them from the diff.

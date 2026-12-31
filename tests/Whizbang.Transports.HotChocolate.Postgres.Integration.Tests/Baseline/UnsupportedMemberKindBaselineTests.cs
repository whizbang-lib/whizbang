// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using HotChocolate;
using HotChocolate.Data;
using HotChocolate.Data.Filters;
using HotChocolate.Data.Sorting;
using HotChocolate.Execution;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;

namespace Whizbang.Transports.HotChocolate.Postgres.Integration.Tests.Baseline;

/// <summary>A model with a <c>char</c> member: kept out of the shared baseline schema, which it would stop from building.</summary>
public sealed record CharItem {
  public Guid Id { get; init; }
  public char Grade { get; init; }
}

/// <summary>
/// A <c>char</c> member (#3166). HotChocolate cannot build a schema for one, so before Whizbang's SQL engine no lens with
/// a <c>char</c> member could be served at all. The SQL engine maps it to a one-character String, in its output, its
/// filter input and its sort input; the EFCore engine still refuses it at its filter input, unchanged, since a String
/// filter over a <c>char</c> would fail in LINQ.
/// </summary>
[Category("Integration")]
[Category("Postgres")]
public sealed class UnsupportedMemberKindBaselineTests {
  [Test]
  public async Task CharMember_OnTheEFCoreEngine_IsAStringInTheSchemaAsync() {
    await using var provider = _schema(Core.Querying.QueryEngine.EFCore);

    var executor = await provider.GetRequestExecutorAsync();
    var filtered = await executor.ExecuteAsync("{ charItems(where: { data: { grade: { eq: \"A\" } } }, order: [{ data: { grade: DESC } }]) { data { grade } } }");

    await Assert.That(executor.Schema.ToString()).Contains("grade: StringOperationFilterInput");
    await Assert.That(_compact(filtered.ToJson())).IsEqualTo("{\"data\":{\"charItems\":[{\"data\":{\"grade\":\"A\"}}]}}");
    var sorted = await executor.ExecuteAsync("{ charItems(order: [{ data: { grade: DESC } }]) { data { grade } } }");
    await Assert.That(_compact(sorted.ToJson())).IsEqualTo("{\"data\":{\"charItems\":[{\"data\":{\"grade\":\"B\"}},{\"data\":{\"grade\":\"A\"}}]}}");
  }

  [Test]
  public async Task CharMember_IsAOneCharacterString_OnTheSqlEngineAsync() {
    await using var provider = _schema(Core.Querying.QueryEngine.WhizbangSql);

    var executor = await provider.GetRequestExecutorAsync();
    var sdl = executor.Schema.ToString();

    await Assert.That(sdl).Contains("grade: String!");
    await Assert.That(sdl).Contains("grade: StringOperationFilterInput");
    await Assert.That(sdl).Contains("grade: SortEnumType");
  }

  private static string _compact(string json) => string.Concat(json.Where(c => !char.IsWhiteSpace(c)));

  private static readonly PerspectiveRow<CharItem>[] _rows = [_row("A"), _row("B")];

  private static PerspectiveRow<CharItem> _row(string grade) => new() {
    Id = Guid.Parse(grade == "A" ? "01900000-0000-7000-8000-0000000000c1" : "01900000-0000-7000-8000-0000000000c2"),
    Data = new CharItem { Grade = grade[0] },
    Metadata = new PerspectiveMetadata(),
    Scope = new PerspectiveScope(),
    CreatedAt = DateTime.UnixEpoch,
    UpdatedAt = DateTime.UnixEpoch,
    Version = 1,
  };

  private static ServiceProvider _schema(Core.Querying.QueryEngine engine) {
    var services = new ServiceCollection();
    services.Configure<Core.Configuration.WhizbangCoreOptions>(options => options.QueryEngine = engine);
    services.AddGraphQL().WithoutRequestTimeLimit()
      .AddWhizbangLenses()
      .AddQueryType(d => d.Name(OperationTypeNames.Query)
        .Field("charItems")
        .Type<ListType<ObjectType<PerspectiveRow<CharItem>>>>()
        .UseFiltering<FilterInputType<PerspectiveRow<CharItem>>>()
        .UseSorting<SortInputType<PerspectiveRow<CharItem>>>()
        .Resolve(_ => _rows.AsQueryable()));
    return services.BuildServiceProvider();
  }
}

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
/// Member kinds that have no filtering or sorting today because HotChocolate cannot build the schema for them at all
/// (#3166). Each is pinned on its own schema: in the shared one it would stop every lens from building. Supporting one is
/// an owner decision, not a regression the SQL provider has to preserve.
/// </summary>
[Category("Integration")]
[Category("Postgres")]
public sealed class UnsupportedMemberKindBaselineTests {
  [Test]
  public async Task CharMember_StopsTheLensSchemaFromBuildingTodayAsync() {
    var services = new ServiceCollection();
    services.AddGraphQL()
      .AddWhizbangLenses()
      .AddQueryType(d => d.Name(OperationTypeNames.Query)
        .Field("charItems")
        .Type<ListType<ObjectType<PerspectiveRow<CharItem>>>>()
        .UseFiltering<FilterInputType<PerspectiveRow<CharItem>>>()
        .UseSorting<SortInputType<PerspectiveRow<CharItem>>>()
        .Resolve(_ => Array.Empty<PerspectiveRow<CharItem>>().AsQueryable()));
    await using var provider = services.BuildServiceProvider();

    var refused = await Assert.That(async () => await provider.GetRequestExecutorAsync()).Throws<SchemaException>();

    await Assert.That(refused!.Message).Contains("The type of the member Grade of the declaring type CharItem is unknown");
  }
}

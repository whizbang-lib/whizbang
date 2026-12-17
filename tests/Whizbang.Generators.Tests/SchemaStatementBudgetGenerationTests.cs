// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;
using TUnit.Assertions.Extensions;

namespace Whizbang.Generators.Tests;

/// <summary>
/// Every statement the generated schema initializer runs on its own connection runs under the schema budget (#3199):
/// ten minutes, or the initialization string's own <c>Command Timeout</c>. A fixed thirty seconds failed a pass on a
/// loaded server, or behind a lock another session held, and left the service unable to start.
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres.Generators/Templates/DbContextSchemaExtensionTemplate.cs</code-under-test>
public partial class SchemaStatementBudgetGenerationTests {
  private const string CONTEXT = """
    using System;
    using Microsoft.EntityFrameworkCore;
    using Whizbang.Core;
    using Whizbang.Core.Perspectives;
    using Whizbang.Data.EFCore.Custom;

    namespace TestApp;

    public record Happened : IEvent;

    public record PlainModel {
      [StreamId]
      public Guid ThingId { get; init; }
    }

    public class PlainPerspective : IPerspectiveFor<PlainModel, Happened> {
      public PlainModel Apply(PlainModel currentData, Happened eventData) => currentData;
    }

    [WhizbangDbContext("budget")]
    public class BudgetDbContext : DbContext {
      public BudgetDbContext(DbContextOptions<BudgetDbContext> options) : base(options) { }
    }
    """;

  [GeneratedRegex(@"\.CommandTimeout\s*=\s*(\d+)\s*;")]
  private static partial Regex _fixedTimeout();

  [GeneratedRegex(@"\.CommandTimeout\s*=\s*_schemaCommandTimeoutSeconds\s*;")]
  private static partial Regex _budgetTimeout();

  [Test]
  public async Task NoGeneratedSchemaStatement_HasAFixedTimeout_EachUsesTheSchemaBudgetAsync() {
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(CONTEXT);
    var schema = result.GeneratedSources.Select(s => s.SourceText.ToString())
      .Single(text => text.Contains("EnsureWhizbangDatabaseInitializedAsync", StringComparison.Ordinal)
        && text.Contains("_schemaCommandTimeoutSeconds", StringComparison.Ordinal));

    var fixedTimeouts = _fixedTimeout().Matches(schema).Select(m => m.Value).ToList();

    await Assert.That(fixedTimeouts).IsEmpty().Because("a fixed timeout gives up on a schema statement a loaded server is still running");
    await Assert.That(_budgetTimeout().Count(schema)).IsGreaterThanOrEqualTo(13);
  }
}

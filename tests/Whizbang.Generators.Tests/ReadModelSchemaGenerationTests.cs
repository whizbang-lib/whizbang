// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Generators.Tests;

/// <summary>
/// #2774: a context's generated schema extensions can create the real schema of the read models a test names, without
/// a host, from the same per-table SQL the schema pass runs.
/// </summary>
/// <docs>operations/testing/read-model-sql#creating-the-real-schema</docs>
public class ReadModelSchemaGenerationTests {
  private const string SOURCE = """
    using System;
    using Microsoft.EntityFrameworkCore;
    using Whizbang.Core;
    using Whizbang.Core.Perspectives;
    using Whizbang.Data.EFCore.Custom;

    namespace MyApp.Perspectives;

    public record DocumentModel {
      [StreamId]
      public Guid Id { get; init; }
      public string Title { get; init; } = "";
    }

    public class DocumentPerspective : IPerspectiveFor<DocumentModel, DocumentIndexed> {
      public DocumentModel Apply(DocumentModel currentData, DocumentIndexed @event) => currentData;
    }

    public record DocumentIndexed : IEvent;

    [WhizbangDbContext]
    public class DocumentDbContext : DbContext {
      public DocumentDbContext(DbContextOptions<DocumentDbContext> options) : base(options) { }
    }
    """;

  [Test]
  public async Task SchemaExtensions_CreateTheNamedReadModels_FromTheSchemaPassesOwnSqlAsync() {
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(SOURCE);
    var extensions = result.GeneratedSources.First(s => s.HintName.Contains("DocumentDbContext_SchemaExtensions", StringComparison.Ordinal))
      .SourceText.ToString();

    await Assert.That(extensions).Contains("public static async Task CreateWhizbangReadModelSchemaAsync(");
    await Assert.That(extensions).Contains("(typeof(global::MyApp.Perspectives.DocumentModel), \"wh_per_document\")")
      .Because("each read model is listed with the table its schema SQL is recorded under");
    await Assert.That(extensions).Contains(
      "global::Whizbang.Data.EFCore.Postgres.ReadModelSchemaSelection.Select(models, GetReadModelTables(), GetPerspectiveEntries(), \"DocumentDbContext\")");
    await Assert.That(extensions).Contains("frameworkOnly: true")
      .Because("the framework's own schema is applied as a held application's start applies it: no read model but the named ones");
  }
}

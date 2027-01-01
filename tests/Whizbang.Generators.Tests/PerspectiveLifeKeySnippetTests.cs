// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

extern alias shared;

using System.Diagnostics.CodeAnalysis;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using TemplateUtilities = shared::Whizbang.Generators.Shared.Utilities.TemplateUtilities;

namespace Whizbang.Generators.Tests;

/// <summary>
/// The live record's <c>deleted_id</c> (#3063) in a perspective table's DDL: the snippet names it once, through the
/// <c>__LIVE_KEY__</c> placeholder the generator fills from the same constant its unique indexes use, and the generated
/// default, checks and upgrade column all carry the value.
/// </summary>
/// <code-under-test>src/Whizbang.Generators/Templates/Snippets/PerspectiveSchemaSnippets.sql</code-under-test>
/// <code-under-test>src/Whizbang.Generators/PerspectiveSchemaGenerator.cs</code-under-test>
/// <docs>fundamentals/perspectives/perspectives-with-actions#upgrading-a-model-that-marked-itself-deleted</docs>
public class PerspectiveLifeKeySnippetTests {
  private const string LIVE_KEY = "'00000000-0000-0000-0000-000000000000'";

  private const string MODEL_SOURCE = """
    using System;
    using Whizbang.Core;
    using Whizbang.Core.Perspectives;

    namespace MyApp;

    public record Noted : IEvent;

    public record NoteModel {
      [StreamId] public Guid Id { get; init; }
    }

    public class NotePerspective : IPerspectiveFor<NoteModel, Noted> {
      public NoteModel Apply(NoteModel currentData, Noted eventData) => currentData;
    }
    """;

  [Test]
  public async Task TheTableSnippet_NamesTheLiveKeyThroughItsPlaceholder_NeverAsALiteralAsync() {
    var snippet = TemplateUtilities.ExtractSnippet(typeof(PerspectiveSchemaGenerator).Assembly,
      "PerspectiveSchemaSnippets.sql", "CREATE_TABLE_SNIPPET");

    await Assert.That(snippet).Contains("__LIVE_KEY__")
      .Because("the generator fills the live key in, so the snippet does not repeat the value");
    await Assert.That(snippet).DoesNotContain("00000000-0000-0000-0000-000000000000")
      .Because("one value written in four places drifts; the placeholder carries it");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task TheGeneratedTable_CarriesTheLiveKeyInItsDefaultChecksAndUpgradeColumnAsync() {
    var result = GeneratorTestHelper.RunGenerator<PerspectiveSchemaGenerator>(MODEL_SOURCE);
    var generated = GeneratorTestHelper.GetRequiredGeneratedSource(result, "PerspectiveSchemas.g.sql.cs");

    await Assert.That(generated).Contains($"  deleted_id UUID NOT NULL DEFAULT {LIVE_KEY},");
    await Assert.That(generated).Contains(
      $"CONSTRAINT wh_live_has_no_deleted_at CHECK (deleted_id <> {LIVE_KEY}::uuid OR deleted_at IS NULL),");
    await Assert.That(generated).Contains(
      $"CONSTRAINT wh_deleted_has_deleted_at CHECK (deleted_id = {LIVE_KEY}::uuid OR deleted_at IS NOT NULL),");
    await Assert.That(generated).Contains($"ADD COLUMN deleted_id UUID NOT NULL DEFAULT {LIVE_KEY};");
    await Assert.That(generated).DoesNotContain("__ADD_LIFE_KEY_COLUMN__");
    await Assert.That(generated).DoesNotContain("__LIVE_KEY__").Because("every placeholder is filled in");
  }
}

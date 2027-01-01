// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Generators.Tests;

/// <summary>
/// The generated initializer's part in the document-key rewrite (#3139): the instance doing the schema work runs one
/// slice of it after the strong-id slice, from the model, under the rewrite's own lock and the fleet hold, in a try of its
/// own; its statements are recorded among the stored-form content hashes; and every stored-form rewrite reads the
/// model's document options.
/// </summary>
/// <docs>fundamentals/perspectives/document-keys</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres.Generators/Templates/DbContextSchemaExtensionTemplate.cs</code-under-test>
public class DocumentKeyRewriteWiringTests {
  private const string MODEL = """
    using System;
    using Microsoft.EntityFrameworkCore;
    using Whizbang.Core;
    using Whizbang.Core.Perspectives;
    using Whizbang.Data.EFCore.Custom;

    namespace TestApp;

    public record Placed : IEvent;

    public record OrderModel {
      [StreamId]
      public Guid OrderKey { get; init; }

      public string Label { get; init; } = string.Empty;
    }

    public class OrderPerspective : IPerspectiveFor<OrderModel, Placed> {
      public OrderModel Apply(OrderModel currentData, Placed eventData) => currentData;
    }

    [WhizbangDbContext]
    public class OrderDbContext : DbContext {
      public OrderDbContext(DbContextOptions<OrderDbContext> options) : base(options) { }
    }
    """;

  private static async Task<string> _generatedAsync() {
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(MODEL);
    return string.Join("\n", result.GeneratedSources.Select(s => s.SourceText.ToString()));
  }

  [Test]
  public async Task TheStartupSlice_RunsAfterTheStrongIdSlice_InItsOwnTry_UnderItsOwnLockAndTheFleetHoldAsync() {
    var output = await _generatedAsync();
    var strongIds = output.IndexOf("StrongIdScalarRewrite.ForModel(", StringComparison.Ordinal);
    var slice = output.IndexOf("DocumentKeyRewrite.ForModel(dbContext.Model, ", StringComparison.Ordinal);

    await Assert.That(strongIds).IsGreaterThan(-1);
    await Assert.That(slice).IsGreaterThan(strongIds);
    var strongIdsCatch = output.IndexOf("catch (Exception ex)", strongIds, StringComparison.Ordinal);
    var ownTry = output.LastIndexOf("try {", slice, StringComparison.Ordinal);
    await Assert.That(ownTry).IsGreaterThan(strongIdsCatch).Because("a failed strong-id slice does not skip this one");
    var callStart = output.LastIndexOf("BatchedRewriteRunner.RunAsync(", slice, StringComparison.Ordinal);
    var callEnd = output.IndexOf("startupClock", slice, StringComparison.Ordinal);
    var call = output[callStart..callEnd];
    await Assert.That(call).Contains("BatchedRewriteLockKey.Compute(\"", StringComparison.Ordinal);
    await Assert.That(call).DoesNotContain("lockId", StringComparison.Ordinal).Because("the schema lock is not the rewrite's");
    await Assert.That(call).Contains("BatchedRewriteBudget.ForStartup(", StringComparison.Ordinal);
    await Assert.That(call).Contains("DocumentKeyRewrite.FleetHold(serviceProvider, \"", StringComparison.Ordinal);
    var ownCatch = output.IndexOf("catch (Exception ex)", slice, StringComparison.Ordinal);
    await Assert.That(output[ownCatch..output.IndexOf(';', ownCatch)]).IsNotEmpty();
    await Assert.That(output.IndexOf("The document-key stored-form slice did not complete", ownCatch, StringComparison.Ordinal))
      .IsGreaterThan(ownCatch);
  }

  [Test]
  public async Task TheRewritesStatements_AreRecordedAmongTheStoredFormContentHashesAsync() {
    var output = await _generatedAsync();

    await Assert.That(output).Contains(
      "foreach (var documentKeys in Whizbang.Data.EFCore.Postgres.Perspectives.DocumentKeyRewrite.ForModel(dbContext.Model, ",
      StringComparison.Ordinal);
    await Assert.That(output).Contains(
      "content[\"stored-form:\" + documentKeys.Name] = global::Whizbang.Data.Postgres.StoredFormApplier.ContentHash(documentKeys.Sql);",
      StringComparison.Ordinal);
  }

  [Test]
  public async Task EveryStoredFormRewrite_ReadsTheModelsDocumentOptions_NeverTheProfileAloneAsync() {
    var output = await _generatedAsync();

    await Assert.That(output).DoesNotContain("PerspectiveDocumentSerialization.Options", StringComparison.Ordinal)
      .Because("an aligned model writes its own keys, so every rewrite reads the context model's document options");
    await Assert.That(output).Contains("DocumentKeyAgreement.DocumentOptionsFor(dbContext.Model)", StringComparison.Ordinal);
  }
}

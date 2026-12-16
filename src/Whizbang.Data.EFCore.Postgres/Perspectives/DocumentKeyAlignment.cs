// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Microsoft.EntityFrameworkCore.Metadata.Conventions.Infrastructure;

namespace Whizbang.Data.EFCore.Postgres.Perspectives;

/// <summary>
/// What a context does when Entity Framework and the atomic upsert's serializer would store a perspective document's
/// member under different keys (#3139).
/// </summary>
/// <docs>fundamentals/perspectives/document-keys</docs>
public enum DocumentKeyAlignment {
  /// <summary>
  /// The default: the model is refused when it is built, and the atomic upsert refuses to write it, naming every member
  /// whose keys differ.
  /// </summary>
  Refuse = 0,

  /// <summary>
  /// The atomic upsert writes Entity Framework's keys: its serializer's metadata for the model's document types is
  /// renamed to the model's keys once, when the model's options are first built. A member the model names two ways, or
  /// two members aligned onto one key, cannot be aligned and is still refused. Documents already stored under the
  /// serializer's keys are moved to the model's keys by the stored-form rewrite.
  /// </summary>
  AlignWithModel = 1,
}

/// <summary>Sets a model's <see cref="DocumentKeyAlignment"/>.</summary>
/// <docs>fundamentals/perspectives/document-keys</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/DocumentKeyAlignmentTests.cs</tests>
public static class DocumentKeyAlignmentModelExtensions {
  /// <summary>
  /// The model annotation holding the setting. An annotation, so it is part of the model and survives into a compiled one.
  /// </summary>
  public const string ANNOTATION_NAME = "Whizbang:DocumentKeyAlignment";

  /// <summary>Sets what the context does when the two writers of a perspective document disagree on a key.</summary>
  /// <param name="modelBuilder">The model being configured.</param>
  /// <param name="alignment">The setting; <see cref="DocumentKeyAlignment.Refuse"/> when never called.</param>
  /// <returns>The same builder, for chaining.</returns>
  /// <example>
  /// <code>
  /// protected override void OnModelCreating(ModelBuilder modelBuilder) {
  ///   // ... HasJsonPropertyName renames inside perspective documents ...
  ///   modelBuilder.UseWhizbangDocumentKeyAlignment(DocumentKeyAlignment.AlignWithModel);
  /// }
  /// </code>
  /// </example>
  public static ModelBuilder UseWhizbangDocumentKeyAlignment(this ModelBuilder modelBuilder, DocumentKeyAlignment alignment) {
    ArgumentNullException.ThrowIfNull(modelBuilder);

    // Stored by name, which a compiled model writes out as a plain string.
    return modelBuilder.HasAnnotation(ANNOTATION_NAME, alignment.ToString());
  }

  /// <summary>The setting a model holds.</summary>
  /// <param name="model">The model.</param>
  /// <returns><see cref="DocumentKeyAlignment.AlignWithModel"/> when the model opted in; otherwise <see cref="DocumentKeyAlignment.Refuse"/>.</returns>
  public static DocumentKeyAlignment AlignmentOf(IReadOnlyModel model) {
    ArgumentNullException.ThrowIfNull(model);

    return model.FindAnnotation(ANNOTATION_NAME)?.Value is nameof(DocumentKeyAlignment.AlignWithModel)
      ? DocumentKeyAlignment.AlignWithModel
      : DocumentKeyAlignment.Refuse;
  }
}

/// <summary>
/// Adds the finalized-model convention that checks a context's perspective documents when its model is built, so a
/// context whose two writers disagree fails at startup rather than at its first write (#3139).
/// </summary>
/// <docs>fundamentals/perspectives/document-keys</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/DocumentKeyAlignmentTests.cs:AContextWhoseWritersDisagree_FailsWhenItsModelIsBuiltAsync</tests>
public sealed class DocumentKeyAgreementConventionSetPlugin : IConventionSetPlugin {
  /// <inheritdoc/>
  public ConventionSet ModifyConventions(ConventionSet conventionSet) {
    ArgumentNullException.ThrowIfNull(conventionSet);
    conventionSet.ModelFinalizedConventions.Add(new Convention());
    return conventionSet;
  }

  private sealed class Convention : IModelFinalizedConvention {
    public IModel ProcessModelFinalized(IModel model) {
      _ = DocumentKeyAgreement.DocumentOptionsFor(model);
      return model;
    }
  }
}

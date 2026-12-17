// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Reflection;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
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
  /// The opt-out: the model is refused when it is built, and the atomic upsert refuses to write it, naming every member
  /// whose keys differ. Set it with <see cref="DocumentKeyAlignmentModelExtensions.UseWhizbangDocumentKeyAlignment"/>.
  /// </summary>
  Refuse = 0,

  /// <summary>
  /// The default, for a model that sets nothing: the atomic upsert writes Entity Framework's keys, its serializer's
  /// metadata for the model's document types renamed to the model's keys once, when the model's options are first built.
  /// A member the model names two ways, or two members aligned onto one key, cannot be aligned and is still refused.
  /// Documents already stored under the serializer's keys are moved to the model's keys by the stored-form rewrite.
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
  /// <param name="alignment">The setting; <see cref="DocumentKeyAlignment.AlignWithModel"/> when never called.</param>
  /// <returns>The same builder, for chaining.</returns>
  /// <example>
  /// <code>
  /// protected override void OnModelCreating(ModelBuilder modelBuilder) {
  ///   // ... HasJsonPropertyName renames inside perspective documents ...
  ///   // Refuse such a model instead of writing the model's keys:
  ///   modelBuilder.UseWhizbangDocumentKeyAlignment(DocumentKeyAlignment.Refuse);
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
  /// <returns><see cref="DocumentKeyAlignment.Refuse"/> when the model opted out; otherwise <see cref="DocumentKeyAlignment.AlignWithModel"/>.</returns>
  public static DocumentKeyAlignment AlignmentOf(IReadOnlyModel model) {
    ArgumentNullException.ThrowIfNull(model);

    return model.FindAnnotation(ANNOTATION_NAME)?.Value is nameof(DocumentKeyAlignment.Refuse)
      ? DocumentKeyAlignment.Refuse
      : DocumentKeyAlignment.AlignWithModel;
  }
}

/// <summary>
/// Adds the two conventions that keep a context's perspective documents written under one key per member (#3139): one
/// gives a nested object or collection renamed by <see cref="JsonPropertyNameAttribute"/> the attribute's key, as the
/// serializer writes it, and the finalized-model check builds the model's document options when the model is built, so
/// a context whose two writers cannot be made to agree fails at startup rather than at its first write.
/// </summary>
/// <docs>fundamentals/perspectives/document-keys</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/DocumentKeyAlignmentTests.cs:AContextThatOptsOut_AndWhoseWritersDisagree_FailsWhenItsModelIsBuiltAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/DocumentKeyAlignmentTests.cs:ANestedObjectOrCollectionRenamedByAttribute_IsStoredUnderTheAttributesKey_ByConventionAsync</tests>
public sealed class DocumentKeyAgreementConventionSetPlugin : IConventionSetPlugin {
  /// <inheritdoc/>
  public ConventionSet ModifyConventions(ConventionSet conventionSet) {
    ArgumentNullException.ThrowIfNull(conventionSet);
    conventionSet.ModelFinalizingConventions.Add(new JsonPropertyNameConvention());
    conventionSet.ModelFinalizedConventions.Add(new Convention());
    return conventionSet;
  }

  /// <summary>
  /// The annotation the convention leaves on a nested complex property it gave its <see cref="JsonPropertyNameAttribute"/>
  /// name: the C# name Entity Framework stored the member under before, which the document-key rewrite moves (#3139).
  /// </summary>
  internal const string RENAMED_FROM_ANNOTATION = "Whizbang:DocumentKeyRenamedFrom";

  /// <summary>
  /// Entity Framework honors <see cref="JsonPropertyNameAttribute"/> on a scalar inside a JSON document but has no such
  /// convention for a complex property, while the serializer honors it everywhere. This gives every nested complex
  /// property and complex collection of a perspective document the attribute's name, at the data-annotation level, so a
  /// <c>HasJsonPropertyName</c> the context configures still wins. The framework scope's extensions (<c>"ex"</c>) are one.
  /// </summary>
  private sealed class JsonPropertyNameConvention : IModelFinalizingConvention {
    public void ProcessModelFinalizing(
        IConventionModelBuilder modelBuilder, IConventionContext<IConventionModelBuilder> context) {
      // A document's root is named by its column, never by a JSON property name, so naming starts below it.
      var documents = modelBuilder.Metadata.GetEntityTypes()
        .Where(static entityType => DeclaredKeyShapes.IsPerspectiveRow(entityType.ClrType))
        .SelectMany(static entityType => entityType.GetComplexProperties())
        .Where(static root => root.ComplexType.GetContainerColumnName() is not null)
        .Select(static root => root.ComplexType)
        .ToList();
      foreach (var document in documents) {
        _name(document);
      }
    }

    private static void _name(IConventionComplexType type) {
      foreach (var complex in type.GetComplexProperties()) {
        // A member mapped from a field is left alone: the serializer does not write fields, so it has one writer.
        if (complex.GetJsonPropertyNameConfigurationSource() != ConfigurationSource.Explicit
            && complex.PropertyInfo?.GetCustomAttribute<JsonPropertyNameAttribute>(inherit: true) is { } attribute) {
          complex.SetJsonPropertyName(attribute.Name, fromDataAnnotation: true);
          // A tracked save of an earlier release wrote the member under its C# name; the rewrite moves it.
          complex.SetAnnotation(RENAMED_FROM_ANNOTATION, complex.Name, fromDataAnnotation: true);
        }
        _name(complex.ComplexType);
      }
    }
  }

  private sealed class Convention : IModelFinalizedConvention {
    public IModel ProcessModelFinalized(IModel model) {
      _ = DocumentKeyAgreement.DocumentOptionsFor(model);
      return model;
    }
  }
}

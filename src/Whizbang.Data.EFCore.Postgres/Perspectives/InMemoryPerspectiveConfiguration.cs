// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using Whizbang.Core.Lenses;

namespace Whizbang.Data.EFCore.Postgres.Perspectives;

/// <summary>
/// Configures <see cref="PerspectiveRow{TModel}"/> using owned entities and value conversions when
/// running against EF Core's non-relational <c>InMemory</c> provider, where <c>ComplexProperty().ToJson()</c>
/// is unsupported.
/// </summary>
/// <docs>fundamentals/perspectives/perspectives</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/InMemoryDriverExtensionsTests.cs:InMemoryPerspectiveConfiguration_ConfigureRow_RemapsPerspectiveRowWithoutToJsonAsync</tests>
public static class InMemoryPerspectiveConfiguration {
  /// <summary>
  /// Replaces relational <c>ToJson()</c> complex-property mappings for <see cref="PerspectiveRow{TModel}"/>
  /// with EF Core <c>InMemory</c>-compatible owned and value-converted mappings (AOT-safe).
  /// </summary>
  /// <typeparam name="TModel">The perspective read model type.</typeparam>
  /// <param name="modelBuilder">The <see cref="ModelBuilder"/> being configured.</param>
  public static void ConfigureRow<
      [DynamicallyAccessedMembers(
          DynamicallyAccessedMemberTypes.PublicConstructors
          | DynamicallyAccessedMemberTypes.NonPublicConstructors
          | DynamicallyAccessedMemberTypes.PublicFields
          | DynamicallyAccessedMemberTypes.NonPublicFields
          | DynamicallyAccessedMemberTypes.PublicProperties
          | DynamicallyAccessedMemberTypes.NonPublicProperties
          | DynamicallyAccessedMemberTypes.Interfaces)] TModel>(ModelBuilder modelBuilder) where TModel : class {
    ArgumentNullException.ThrowIfNull(modelBuilder);

    modelBuilder.Ignore<PerspectiveRow<TModel>>();
    modelBuilder.Entity<PerspectiveRow<TModel>>(entity => {
      entity.Property<Guid>("_deletedId");
      entity.Property(e => e.DeletedAt);
      entity.HasKey("Id", "_deletedId");
      entity.OwnsOne(e => e.Data, data => data.WithOwner());
      entity.OwnsOne(e => e.Metadata, metadata => {
        metadata.WithOwner();
        metadata.Property(m => m.EventType).IsRequired();
        metadata.Property(m => m.EventId).IsRequired();
        metadata.Property(m => m.Timestamp).IsRequired();
      });
      entity.Property(e => e.Scope).HasConversion(
        PerspectiveDocumentSerialization.ConverterFor<PerspectiveScope>());
      entity.Property<DateTime?>("expires_at");
    });
  }
}

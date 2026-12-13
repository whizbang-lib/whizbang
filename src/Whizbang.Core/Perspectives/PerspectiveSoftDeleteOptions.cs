// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Perspectives;

/// <summary>Where a perspective's soft-deleted records are kept (#3063).</summary>
/// <docs>fundamentals/perspectives/perspectives-with-actions#retention-of-deleted-records</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/SoftDeleteRetentionTests.cs</tests>
public enum DeletedLivesRetention {
  /// <summary>Kept in the perspective's table until the stream is archived, and archived with it. The default.</summary>
  KeepUntilStreamArchived = 0,

  /// <summary>
  /// Moved out of the perspective's table on their own once they have been deleted for the configured time, without
  /// waiting for the whole stream to be archived. They are still the stream's: an undelete reads them back, and a purge
  /// removes them.
  /// </summary>
  ArchiveSeparately = 1,
}

/// <summary>
/// The consumer's defaults for soft-deleted records (#3063), bound from <c>Whizbang:Perspectives:SoftDelete</c>. A
/// perspective's <c>[DeletedLives]</c> attribute outranks them; the built-in default keeps deleted records until the
/// stream is archived.
/// </summary>
/// <docs>fundamentals/perspectives/perspectives-with-actions#retention-of-deleted-records</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/SoftDeleteRetentionTests.cs</tests>
public sealed class PerspectiveSoftDeleteOptions {
  /// <summary>Where deleted records are kept. Default: <see cref="DeletedLivesRetention.KeepUntilStreamArchived"/>.</summary>
  public DeletedLivesRetention DeletedLives { get; set; } = DeletedLivesRetention.KeepUntilStreamArchived;

  /// <summary>
  /// How long a deleted record stays in the perspective's table under
  /// <see cref="DeletedLivesRetention.ArchiveSeparately"/>, from its <c>deleted_at</c>. Default: 30 days.
  /// </summary>
  public TimeSpan ArchiveDeletedLivesAfter { get; set; } = TimeSpan.FromDays(30);
}

/// <summary>
/// Sets where a perspective's soft-deleted records are kept (#3063), outranking the consumer's
/// <see cref="PerspectiveSoftDeleteOptions"/> for this perspective's model.
/// </summary>
/// <param name="retention">Where the perspective's deleted records are kept.</param>
/// <docs>fundamentals/perspectives/perspectives-with-actions#retention-of-deleted-records</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/SoftDeleteRetentionTests.cs:APerspectivesAttribute_OutranksTheConsumersDefault_FieldByFieldAsync</tests>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class DeletedLivesAttribute(DeletedLivesRetention retention) : Attribute {
  /// <summary>Where the perspective's deleted records are kept.</summary>
  public DeletedLivesRetention Retention { get; } = retention;

  /// <summary>
  /// Days a deleted record stays in the table under <see cref="DeletedLivesRetention.ArchiveSeparately"/>; a negative
  /// value (the default) takes the consumer's <see cref="PerspectiveSoftDeleteOptions.ArchiveDeletedLivesAfter"/>.
  /// </summary>
  public int ArchiveAfterDays { get; init; } = -1;
}

/// <summary>
/// The soft-delete retention a model is kept under (#3063): a perspective's <see cref="DeletedLivesAttribute"/>, which
/// the generated runner registers here, then the consumer's <see cref="PerspectiveSoftDeleteOptions"/>, then the
/// built-in default.
/// </summary>
/// <docs>fundamentals/perspectives/perspectives-with-actions#retention-of-deleted-records</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/SoftDeleteRetentionTests.cs</tests>
public static class PerspectiveSoftDeleteRetention {
  private static readonly global::System.Collections.Concurrent.ConcurrentDictionary<Type, (DeletedLivesRetention Retention, int ArchiveAfterDays)> _declared = new();
  private static readonly global::System.Collections.Concurrent.ConcurrentDictionary<string, (DeletedLivesRetention Retention, int ArchiveAfterDays)> _declaredByName =
    new(StringComparer.Ordinal);

  /// <summary>Records a perspective's declared retention for its model. Called by generated code.</summary>
  /// <param name="modelType">The perspective's model.</param>
  /// <param name="retention">The declared retention.</param>
  /// <param name="archiveAfterDays">The declared days, or a negative value to take the consumer's.</param>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/SoftDeleteRetentionTests.cs:APerspectivesAttribute_OutranksTheConsumersDefault_FieldByFieldAsync</tests>
  public static void Register(Type modelType, DeletedLivesRetention retention, int archiveAfterDays) {
    ArgumentNullException.ThrowIfNull(modelType);
    _declared[modelType] = (retention, archiveAfterDays);
    // Also by the name wh_perspective_registry stores, so a maintenance step finds it without loading the type.
    if (TypeNameFormatter.TryFormatClrTypeName(modelType, out var name)) {
      _declaredByName[name] = (retention, archiveAfterDays);
    }
  }

  /// <summary>The retention <paramref name="modelType"/> is kept under, and how long its deleted records stay.</summary>
  /// <param name="modelType">The model.</param>
  /// <param name="options">The consumer's defaults.</param>
  /// <returns>The retention and the time a deleted record stays in the table before it is archived on its own.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/SoftDeleteRetentionTests.cs:AModelWithNoAttribute_TakesTheConsumersDefault_OrTheBuiltInOneAsync</tests>
  public static (DeletedLivesRetention Retention, TimeSpan ArchiveAfter) Resolve(Type modelType, PerspectiveSoftDeleteOptions options) {
    ArgumentNullException.ThrowIfNull(modelType);
    ArgumentNullException.ThrowIfNull(options);
    return _resolve(_declared.TryGetValue(modelType, out var declared) ? declared : null, options);
  }

  /// <summary>
  /// The retention the model named <paramref name="clrTypeName"/> is kept under: the name as
  /// <c>wh_perspective_registry.clr_type_name</c> stores it (<see cref="TypeNameFormatter.FormatClrTypeName"/>), so a
  /// maintenance step that reads a table from the registry finds its model's declaration without loading the type.
  /// </summary>
  /// <param name="clrTypeName">The model's CLR type name, with no assembly.</param>
  /// <param name="options">The consumer's defaults.</param>
  /// <returns>The retention and the time a deleted record stays in the table before it is archived on its own.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/SoftDeleteRetentionTests.cs:ADeclaration_IsFoundByTheModelsStoredTypeName_AndAnyOtherNameTakesTheConsumersAsync</tests>
  public static (DeletedLivesRetention Retention, TimeSpan ArchiveAfter) Resolve(string clrTypeName, PerspectiveSoftDeleteOptions options) {
    ArgumentException.ThrowIfNullOrWhiteSpace(clrTypeName);
    ArgumentNullException.ThrowIfNull(options);
    return _resolve(_declaredByName.TryGetValue(clrTypeName, out var declared) ? declared : null, options);
  }

  private static (DeletedLivesRetention Retention, TimeSpan ArchiveAfter) _resolve(
      (DeletedLivesRetention Retention, int ArchiveAfterDays)? declared, PerspectiveSoftDeleteOptions options) {
    if (declared is not { } found) {
      return (options.DeletedLives, options.ArchiveDeletedLivesAfter);
    }
    return (found.Retention, found.ArchiveAfterDays < 0 ? options.ArchiveDeletedLivesAfter : TimeSpan.FromDays(found.ArchiveAfterDays));
  }
}

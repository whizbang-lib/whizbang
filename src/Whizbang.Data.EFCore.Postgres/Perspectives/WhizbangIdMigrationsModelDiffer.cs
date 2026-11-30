// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Internal;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Update.Internal;
using Whizbang.Core;

namespace Whizbang.Data.EFCore.Postgres.Perspectives;

/// <summary>
/// Scaffolds the move of a strongly-typed id's column from <c>&lt;column&gt;_Value</c>, the column an earlier release's
/// complex id held its value in, to <c>&lt;column&gt;</c> as a rename of each column to its own id's (#2518).
/// </summary>
/// <remarks>
/// <para>
/// Entity Framework pairs a dropped column with an added one by column name, then by property name, then by shape alone.
/// The old column belongs to a property named <c>Value</c> and the new one to a property named after the id, so every id
/// column falls through to the shape match, which pairs columns of one shape in name order: <c>Route_From_Value</c> and
/// <c>Route_FromHub_Value</c> went to <c>Route_FromHub</c> and <c>Route_From</c>, and with a new id <c>To</c> beside an
/// existing <c>Ta</c>, <c>Route_Ta_Value</c> went to <c>Route_To</c> while <c>Route_Ta</c> was added empty. Either way
/// one id took another's values with no error.
/// </para>
/// <para>
/// So each table's columns are paired by name first: every <c>&lt;column&gt;_Value</c> column of a complex type's
/// <c>Value</c> goes to the strongly-typed id column <c>&lt;column&gt;</c> when the earlier model has no column of that
/// name. Entity Framework diffs each such pair as it diffs any other, so a change of store type or nullability is an
/// alteration after the rename, and pairs the rest as before. A <c>&lt;column&gt;_Value</c> column with no column of its
/// own name to go to, which the rest would rename to another column, fails <c>migrations add</c>, naming both, rather
/// than move one id's values to another.
/// </para>
/// <para>
/// Only a strongly-typed id's column counts. In the live model its complex type is the id; in the compiled model
/// snapshot <c>dotnet ef migrations add</c> diffs from, a complex type is a property bag named after its CLR type, so the
/// id is known by that name and by holding <c>Value</c> alone. A value object of the application's own with a
/// <c>Value</c> member, such as <c>Money { Value, Currency }</c>, is diffed as Entity Framework diffs it.
/// </para>
/// </remarks>
/// <docs>fundamentals/identity/whizbang-ids#strong-id-columns</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/WhizbangIdEntityColumnTests.cs:MigrationsAdd_PairsEachValueColumnWithItsOwnId_NeverSwappingTwoOfOneShapeAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/WhizbangIdEntityColumnTests.cs:MigrationsAdd_ANewIdOfAnExistingIdsType_IsAdded_AndTheExistingIdKeepsItsValuesAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/WhizbangIdEntityColumnTests.cs:MigrationsAdd_RefusesToMoveAnIdsValuesToAnotherIdAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/WhizbangIdEntityColumnTests.cs:MigrationsAdd_RenamingAValueObjectWithAValueMember_IsARenameOfItsColumnsAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/WhizbangIdEntityColumnTests.cs:MigrationsAdd_FromASnapshot_ANewIdOfAnExistingIdsType_IsAdded_AndTheExistingIdKeepsItsColumnAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/WhizbangIdEntityColumnTests.cs:MigrationsAdd_FromASnapshot_RefusesToMoveAnIdsValuesToAnotherIdAsync</tests>
[SuppressMessage("Usage", "EF1001:Internal EF Core API usage",
  Justification = "The model differ has no public base; only the column pairing is changed, and each pair is diffed by Entity Framework.")]
internal sealed class WhizbangIdMigrationsModelDiffer(
    IRelationalTypeMappingSource typeMappingSource,
    IMigrationsAnnotationProvider migrationsAnnotationProvider,
    IRelationalAnnotationProvider relationalAnnotationProvider,
    IRowIdentityMapFactory rowIdentityMapFactory,
    CommandBatchPreparerDependencies commandBatchPreparerDependencies)
    : MigrationsModelDiffer(
      typeMappingSource, migrationsAnnotationProvider, relationalAnnotationProvider, rowIdentityMapFactory,
      commandBatchPreparerDependencies) {
  /// <summary>The suffix Entity Framework gives the column of a complex id's <c>Value</c>.</summary>
  private const string VALUE_SUFFIX = "_Value";

  /// <inheritdoc/>
  protected override IEnumerable<MigrationOperation> Diff(
      IEnumerable<IColumn> source, IEnumerable<IColumn> target, DiffContext diffContext) {
    var sources = source.ToList();
    var targets = target.ToList();
    var ids = new StrongIdTypes(targets);
    var pairs = _pairsByName(sources, targets, ids);
    foreach (var (was, becomes) in pairs) {
      sources.Remove(was);
      targets.Remove(becomes);
      diffContext.AddMapping(was, becomes);
    }
    var rest = base.Diff(sources, targets, diffContext).ToList();
    _refuseAMoveToAnotherColumn(rest, sources, ids);
    return [.. pairs.SelectMany(pair => base.Diff(pair.Was, pair.Becomes, diffContext)), .. rest];
  }

  /// <summary>
  /// Each complex id's <c>&lt;column&gt;_Value</c> with the strongly-typed id column <c>&lt;column&gt;</c>, where the
  /// current model has no <c>&lt;column&gt;_Value</c> and the earlier one no <c>&lt;column&gt;</c>.
  /// </summary>
  private static List<(IColumn Was, IColumn Becomes)> _pairsByName(
      List<IColumn> sources, List<IColumn> targets, StrongIdTypes ids) {
    var sourceNames = sources.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
    var targetsByName = targets.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
    var pairs = new List<(IColumn, IColumn)>();
    foreach (var was in sources.Where(c => ids.HeldTheValueOf(c) && !targetsByName.ContainsKey(c.Name))) {
      var ownName = was.Name[..^VALUE_SUFFIX.Length];
      if (!sourceNames.Contains(ownName) && targetsByName.TryGetValue(ownName, out var becomes) && _isStrongId(becomes)) {
        pairs.Add((was, becomes));
      }
    }
    return pairs;
  }

  /// <summary>
  /// Refuses a rename, left to Entity Framework's pairing, of a complex id's <c>Value</c> column. Only a strongly-typed
  /// id's: a value object of the application's own with a <c>Value</c> member, such as <c>Money { Value, Currency }</c>,
  /// is renamed as Entity Framework pairs it.
  /// </summary>
  private static void _refuseAMoveToAnotherColumn(List<MigrationOperation> rest, List<IColumn> unpaired, StrongIdTypes ids) {
    var valueColumns = unpaired.Where(ids.HeldTheValueOf).Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
    var move = rest.OfType<RenameColumnOperation>().FirstOrDefault(r => valueColumns.Contains(r.Name));
    if (move is not null) {
      throw new InvalidOperationException(
        $"Entity Framework paired {move.Table}.{move.Name} with {move.NewName}, but {move.Name} is a strongly-typed id's "
        + $"earlier column and its own column, {move.Name[..^VALUE_SUFFIX.Length]}, is not in the current model, so the "
        + "rename would move one id's values to another. Write this migration's renames by hand, each "
        + $"'<column>{VALUE_SUFFIX}' to '<column>', so no strongly-typed id takes another's values (#2518).");
    }
  }

  /// <summary>
  /// The strongly-typed id types a diff knows: those registered with <see cref="WhizbangIdProviderRegistry"/> and those
  /// the current table's columns hold. A model snapshot maps a complex type as a property bag named
  /// <c>&lt;owner&gt;.&lt;property&gt;#&lt;type&gt;</c>, so its id is known by the type's name alone.
  /// </summary>
  private sealed class StrongIdTypes(List<IColumn> targets) {
    private HashSet<string>? _names;

    /// <summary>
    /// A column named <c>&lt;column&gt;_Value</c> that held a strongly-typed id's <c>Value</c>: its complex type is an
    /// id, or, in a snapshot, a property bag named after an id type that holds <c>Value</c> and nothing else.
    /// </summary>
    public bool HeldTheValueOf(IColumn column) =>
      column.Name.Length > VALUE_SUFFIX.Length
      && column.Name.EndsWith(VALUE_SUFFIX, StringComparison.OrdinalIgnoreCase)
      && column.PropertyMappings.Any(m => m.Property.Name == "Value" && m.Property.DeclaringType is IComplexType type
                                          && _isAnId(type));

    private bool _isAnId(IComplexType type) {
      if (typeof(IWhizbangId).IsAssignableFrom(type.ClrType)) {
        return true;
      }
      if (!type.IsPropertyBag || type.GetProperties().Count() != 1 || type.GetComplexProperties().Any()) {
        return false;
      }
      var hash = type.Name.LastIndexOf('#');
      return hash >= 0 && _knownNames().Contains(type.Name[(hash + 1)..]);
    }

    [SuppressMessage("Naming", "WHIZ607:A type name is read outside the shared naming code",
      Justification = "Matched against the name Entity Framework gives a complex type in a model snapshot, its CLR type's short name; no message type is named (#2518)")]
    private HashSet<string> _knownNames() => _names ??= [.. WhizbangIdProviderRegistry.GetRegisteredIdTypes()
      .Concat(targets.SelectMany(c => c.PropertyMappings).Select(m => Nullable.GetUnderlyingType(m.Property.ClrType) ?? m.Property.ClrType)
        .Where(typeof(IWhizbangId).IsAssignableFrom))
      .Select(t => t.Name)];
  }

  /// <summary>A column that holds a strongly-typed id.</summary>
  private static bool _isStrongId(IColumn column) =>
    column.PropertyMappings.Any(m =>
      typeof(IWhizbangId).IsAssignableFrom(Nullable.GetUnderlyingType(m.Property.ClrType) ?? m.Property.ClrType));
}

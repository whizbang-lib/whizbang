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
/// Scaffolds the move of a strongly-typed id's column from the column an earlier release's complex id held its value in,
/// <c>&lt;column&gt;_Value</c> unless the application named it, to <c>&lt;column&gt;</c> as a rename of each column to its own id's (#2518).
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
/// So each table's id columns are paired first: a column that held a complex id's <c>Value</c> goes to the column of the
/// same member (<c>Route.Ta</c>), whatever either column is named, and, where no member matches, a
/// <c>&lt;column&gt;_Value</c> goes to the strongly-typed id column <c>&lt;column&gt;</c>. A column whose name both models
/// have is left to Entity Framework, which pairs it with itself. Entity Framework diffs each such pair as it diffs any
/// other, so a change of store type or nullability is an alteration after the rename, and pairs the rest as before. An id's
/// column left over, which the rest would rename to another column, fails <c>migrations add</c>, naming both, rather than
/// move one id's values to another.
/// </para>
/// <para>
/// Only a strongly-typed id's column counts, and it is known by what it is mapped to, never by its name, which the
/// application may have chosen (#2717). In the live model its complex type is the id; in the compiled model snapshot
/// <c>dotnet ef migrations add</c> diffs from, a complex type is a property bag named after a CLR type that may no longer
/// exist, so the id is known by its shape: <c>Value</c> alone, stored as <c>uuid</c>. A value object of the application's
/// own with a <c>Value</c> member, such as <c>Money { Value, Currency }</c> or a <c>{ string Value }</c> that shares an
/// id's name, is diffed as Entity Framework diffs it. One that holds only <c>{ Guid Value }</c> cannot be told from an id
/// in a snapshot, so renaming its member is refused as an id's is, and the message says so.
/// </para>
/// </remarks>
/// <docs>fundamentals/identity/whizbang-ids#strong-id-columns</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/WhizbangIdEntityColumnTests.cs:MigrationsAdd_PairsEachValueColumnWithItsOwnId_NeverSwappingTwoOfOneShapeAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/WhizbangIdEntityColumnTests.cs:MigrationsAdd_ANewIdOfAnExistingIdsType_IsAdded_AndTheExistingIdKeepsItsValuesAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/WhizbangIdEntityColumnTests.cs:MigrationsAdd_RefusesToMoveAnIdsValuesToAnotherIdAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/WhizbangIdEntityColumnTests.cs:MigrationsAdd_RenamingAValueObjectWithAValueMember_IsARenameOfItsColumnsAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/WhizbangIdEntityColumnTests.cs:MigrationsAdd_FromASnapshot_ANewIdOfAnExistingIdsType_IsAdded_AndTheExistingIdKeepsItsColumnAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/WhizbangIdEntityColumnTests.cs:MigrationsAdd_FromASnapshot_RefusesToMoveAnIdsValuesToAnotherIdAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/WhizbangIdEntityColumnTests.cs:MigrationsAdd_FromASnapshot_AnIdWhoseTypeWasDeleted_IsRefused_NotMovedToAnotherIdAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/WhizbangIdEntityColumnTests.cs:MigrationsAdd_FromASnapshot_IdsWhoseTypeWasRenamed_ArePairedByName_NeverSwappedAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/WhizbangIdEntityColumnTests.cs:MigrationsAdd_FromASnapshot_AValueObjectNamedLikeAnId_IsRenamed_NotRefusedAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/WhizbangIdEntityColumnTests.cs:MigrationsAdd_AnIdInAColumnTheApplicationNamed_IsRefused_NotMovedToAnotherIdAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/WhizbangIdEntityColumnTests.cs:MigrationsAdd_FromASnapshot_AnIdInAColumnTheApplicationNamed_IsRefused_NotMovedToAnotherIdAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/WhizbangIdEntityColumnTests.cs:MigrationsAdd_FromASnapshot_AnIdInAColumnTheApplicationNamed_GoesToItsOwnMembersColumnAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/WhizbangIdEntityColumnTests.cs:MigrationsAdd_FromASnapshot_AValueObjectStoredAsAnId_WhoseColumnNameChanges_IsRenamedAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/WhizbangIdEntityColumnTests.cs:MigrationsAdd_FromASnapshot_RenamingAValueObjectStoredAsAnId_IsRefused_InWordsThatFitItAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/WhizbangIdEntityColumnTests.cs:MigrationsAdd_TwoEntityTypesOfOneTableWithTheSameMember_AreRefused_NotSwappedAsync</tests>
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
  /// <summary>The member of a complex id that holds its value.</summary>
  private const string VALUE_MEMBER = "Value";

  /// <summary>The suffix Entity Framework gives the column of a complex id's <c>Value</c>.</summary>
  private const string VALUE_SUFFIX = "_Value";

  /// <inheritdoc/>
  protected override IEnumerable<MigrationOperation> Diff(
      IEnumerable<IColumn> source, IEnumerable<IColumn> target, DiffContext diffContext) {
    var sources = source.ToList();
    var targets = target.ToList();
    var pairs = _pairsOfOneId(sources, targets);
    foreach (var (was, becomes) in pairs) {
      sources.Remove(was);
      targets.Remove(becomes);
      diffContext.AddMapping(was, becomes);
    }
    var rest = base.Diff(sources, targets, diffContext).ToList();
    _refuseAMoveToAnotherColumn(rest, sources);
    return [.. pairs.SelectMany(pair => base.Diff(pair.Was, pair.Becomes, diffContext)), .. rest];
  }

  /// <summary>
  /// Leaves every read model out of the diff (#2773, owner decision D4): the framework creates its store and its
  /// contract view and changes them itself, so a scaffold has nothing to do for one. The current model already maps each
  /// row outside migrations; a snapshot an earlier release scaffolded still holds the row under the read model's name,
  /// and the store's rename would otherwise scaffold a drop or a rename of a table the framework owns.
  /// </summary>
  /// <docs>fundamentals/perspectives/read-contract#entity-framework-migrations</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReadModelMigrationsTests.cs:AScaffoldFromASnapshotThatHeldAReadModelsTable_DropsAndRenamesNothingAsync</tests>
  protected override IEnumerable<MigrationOperation> Diff(
      IEnumerable<ITable> source, IEnumerable<ITable> target, DiffContext diffContext) =>
    base.Diff(source.Where(static t => !_isReadModel(t)), target.Where(static t => !_isReadModel(t)), diffContext);

  private static bool _isReadModel(ITable table) => table.Name.StartsWith(READ_MODEL_PREFIX, StringComparison.Ordinal);

  /// <summary>The prefix every read model's name and store carries, a manual name included.</summary>
  private const string READ_MODEL_PREFIX = "wh_per_";

  /// <summary>
  /// Each complex id's column with the column that id has now: the one of the same member, else, for a
  /// <c>&lt;column&gt;_Value</c>, the strongly-typed id column <c>&lt;column&gt;</c>. Only between columns whose names the
  /// other model does not have.
  /// </summary>
  private static List<(IColumn Was, IColumn Becomes)> _pairsOfOneId(List<IColumn> sources, List<IColumn> targets) {
    var gone = _notNamedIn(sources, targets).Where(_heldAnId).ToList();
    // The column of a document maps no property of its own, so it is no member's and never an id's.
    var added = _notNamedIn(targets, sources).Where(c => c.PropertyMappings.Any()).ToList();
    var pairs = new List<(IColumn Was, IColumn Becomes)>();
    _pair(was => _columnOfTheSameMember(was, gone, added));
    _pair(was => added.Find(c => _isStrongId(c) && string.Equals(c.Name + VALUE_SUFFIX, was.Name, StringComparison.OrdinalIgnoreCase)));
    return pairs;

    void _pair(Func<IColumn, IColumn?> find) {
      var found = gone.ConvertAll(was => (Was: was, Becomes: find(was)));
      foreach (var (was, becomes) in found) {
        if (becomes is not null) {
          pairs.Add((was, becomes));
          gone.Remove(was);
          added.Remove(becomes);
        }
      }
    }
  }

  /// <summary>The columns whose name no column of <paramref name="others"/> has.</summary>
  private static IEnumerable<IColumn> _notNamedIn(List<IColumn> columns, List<IColumn> others) {
    var names = others.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
    return columns.Where(c => !names.Contains(c.Name));
  }

  /// <summary>
  /// The added column of <paramref name="was"/>'s own member: a strongly-typed id's, or one stored as it was. None when
  /// two columns of either model have that member, as two entity types of one table can.
  /// </summary>
  private static IColumn? _columnOfTheSameMember(IColumn was, List<IColumn> gone, List<IColumn> added) {
    var member = _memberOf(was);
    var same = added.FindAll(c => _memberOf(c) == member && (_isStrongId(c) || c.StoreType == was.StoreType));
    return same.Count == 1 && gone.Count(c => _memberOf(c) == member) == 1 ? same[0] : null;
  }

  /// <summary>
  /// The path from the entity to the member a column stores, such as <c>Route.Ta</c>. A complex type's <c>Value</c> is
  /// stored for the member that holds it, so an id has one path whether it is a complex type or a property.
  /// </summary>
  private static string _memberOf(IColumn column) {
    var property = column.PropertyMappings.First().Property;
    return property is { Name: VALUE_MEMBER, DeclaringType: IComplexType held }
      ? _pathOf(held)
      : _pathOf(property.DeclaringType) + "." + property.Name;
  }

  /// <summary>The path from the entity to a complex type, empty for the entity itself.</summary>
  private static string _pathOf(ITypeBase type) =>
    type is IComplexType complex ? _pathOf(complex.ComplexProperty.DeclaringType) + "." + complex.ComplexProperty.Name : string.Empty;

  /// <summary>
  /// Refuses a rename, left to Entity Framework's pairing, of a column that held a complex id's <c>Value</c>. A value
  /// object of the application's own with a <c>Value</c> member, such as <c>Money { Value, Currency }</c>, is renamed as
  /// Entity Framework pairs it.
  /// </summary>
  private static void _refuseAMoveToAnotherColumn(List<MigrationOperation> rest, List<IColumn> unpaired) {
    var idColumns = unpaired.Where(_heldAnId).Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
    var move = rest.OfType<RenameColumnOperation>().FirstOrDefault(r => idColumns.Contains(r.Name));
    if (move is not null) {
      throw new InvalidOperationException(
        $"Entity Framework paired {move.Table}.{move.Name} with {move.NewName}, but {move.Name} holds a strongly-typed id, "
        + "or a value object stored the same way (one Guid Value), and the current model has no column of that member, so "
        + $"the rename could move one id's values to another. If {move.NewName} is the same member under a new name, keep "
        + $"its column with HasColumnName(\"{move.Name}\"), or rename the column by hand in a migration of its own. If the "
        + $"member of {move.Name} is gone, scaffold its removal first and the new member in a second migration (#2518).");
    }
  }

  /// <summary>
  /// A column that held a strongly-typed id's <c>Value</c>, whatever its name. In the live model its complex type is the
  /// id. In a model snapshot every complex type is a property bag known only by name, and the name may be one no type has
  /// any more (an id type deleted or renamed since), so the id is known by its shape: a property bag whose only member is
  /// <c>Value</c>, stored as <c>uuid</c>. A value object that shares an id's name but holds anything else, such as a string
  /// <c>Value</c>, is not one.
  /// </summary>
  private static bool _heldAnId(IColumn column) =>
    column.PropertyMappings.Any(m => m.Property is { Name: VALUE_MEMBER, DeclaringType: IComplexType type }
                                     && (typeof(IWhizbangId).IsAssignableFrom(type.ClrType) || _hasAnIdsShape(type, column)));

  /// <summary>A snapshot's property bag holding <c>Value</c> alone, stored as <c>uuid</c>.</summary>
  private static bool _hasAnIdsShape(IComplexType type, IColumn column) =>
    type.IsPropertyBag
    && type.GetProperties().Count() == 1
    && !type.GetComplexProperties().Any()
    && string.Equals(column.StoreType, "uuid", StringComparison.OrdinalIgnoreCase);

  /// <summary>A column that holds a strongly-typed id.</summary>
  private static bool _isStrongId(IColumn column) =>
    column.PropertyMappings.Any(m =>
      typeof(IWhizbangId).IsAssignableFrom(Nullable.GetUnderlyingType(m.Property.ClrType) ?? m.Property.ClrType));
}

// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Reflection;
using HotChocolate.Configuration;
using HotChocolate.Data.Filters;
using HotChocolate.Data.Sorting;
using HotChocolate.Types.Descriptors.Configurations;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;

namespace Whizbang.Transports.HotChocolate;

/// <summary>
/// Leaves a perspective row's soft-delete key (<c>PerspectiveRow.StorageOnlyLifeKey</c>, #3319) out of every GraphQL
/// type: no output field, no filter field and no sort field names it, so the live record's sentinel never reaches a
/// client. The key is a public property only so native AOT can map it; the row's public surface is <c>deletedId</c>,
/// <c>deletedAt</c> and <c>isDeleted</c>.
/// </summary>
/// <remarks>
/// <c>AddWhizbangLenses()</c> registers it, so it covers a row type HotChocolate binds implicitly (a resolver that returns
/// <c>IQueryable&lt;PerspectiveRow&lt;T&gt;&gt;</c>) and a host's own filter or sort input type over the row. The
/// generated lens types bind their fields explicitly and never name the key.
/// </remarks>
/// <docs>fundamentals/perspectives/perspectives-with-actions#soft-delete</docs>
/// <tests>tests/Whizbang.Transports.HotChocolate.Tests/Unit/PerspectiveRowStorageKeySchemaTests.cs</tests>
public sealed class PerspectiveRowStorageKeyTypeInterceptor : TypeInterceptor {
  /// <inheritdoc />
  public override void OnAfterInitialize(ITypeDiscoveryContext discoveryContext, TypeSystemConfiguration configuration) {
    switch (configuration) {
      case ObjectTypeConfiguration objectType:
        _ignoreKey(objectType.Fields.Select(static f => (Field: (FieldConfiguration)f, f.Member)));
        break;
      case FilterInputTypeConfiguration filterType:
        _ignoreKey(filterType.Fields.OfType<FilterFieldConfiguration>().Select(static f => (Field: (FieldConfiguration)f, f.Member)));
        break;
      case SortInputTypeConfiguration sortType:
        _ignoreKey(sortType.Fields.OfType<SortFieldConfiguration>().Select(static f => (Field: (FieldConfiguration)f, f.Member)));
        break;
    }
  }

  private static void _ignoreKey(IEnumerable<(FieldConfiguration Field, MemberInfo? Member)> fields) {
    foreach (var (field, _) in fields.Where(static f => IsStorageKey(f.Member))) {
      field.Ignore = true;
    }
  }

  /// <summary>Whether a member is a perspective row's storage-only soft-delete key.</summary>
  /// <param name="member">The member a field is bound to, if any.</param>
  /// <returns>True for <c>PerspectiveRow&lt;T&gt;.StorageOnlyLifeKey</c> of any model.</returns>
  public static bool IsStorageKey(MemberInfo? member) =>
    member is PropertyInfo { Name: PerspectiveLives.KEY_MEMBER, DeclaringType: { IsGenericType: true } declaring }
      && declaring.GetGenericTypeDefinition() == typeof(PerspectiveRow<>);
}

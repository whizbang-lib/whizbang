// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Whizbang.Core.Lineage;
using Whizbang.Core.Startup;

namespace Whizbang.Transports.HotChocolate.Tests.Unit;

/// <summary>
/// HotChocolate builds the GraphQL output type of a field's result from that type's public properties, read by
/// reflection. A native or trimmed publish keeps a property only when something says it is used, so the report types
/// the transport's own fields return lost theirs and a consumer's schema failed to build ("The object type
/// `ApplyStackReport` has to at least define one field", #3142). Each registration declares a
/// <see cref="DynamicDependencyAttribute"/> on the public properties of every Whizbang type its fields can return; these
/// tests derive that set from the field result types, so a property that adds a new type fails here until it is declared.
/// Reflection is fine here: this is a test.
/// </summary>
/// <code-under-test>src/Whizbang.Transports.HotChocolate/Extensions/HotChocolateApplyStackExtensions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Transports.HotChocolate/Extensions/HotChocolateStartupStatusExtensions.cs</code-under-test>
public class TrimmedOutputTypesTests {
  [Test]
  public async Task AddWhizbangApplyStacks_KeepsThePropertiesOfEveryTypeItsFieldsReturnAsync() {
    var declared = _declaredBy(typeof(HotChocolateApplyStackExtensions), nameof(HotChocolateApplyStackExtensions.AddWhizbangApplyStacks));

    await Assert.That(declared).IsEquivalentTo(_reachedFrom(typeof(ApplyStackReport), typeof(ApplyStackStreamsReport)));
  }

  [Test]
  public async Task AddWhizbangStartupStatus_KeepsThePropertiesOfEveryTypeItsFieldReturnsAsync() {
    var declared = _declaredBy(typeof(HotChocolateStartupStatusExtensions), nameof(HotChocolateStartupStatusExtensions.AddWhizbangStartupStatus));

    await Assert.That(declared).IsEquivalentTo(_reachedFrom(typeof(StartupStatusReport)));
  }

  [Test]
  public async Task AddWhizbangLenses_KeepsTheConstructorsOfTheConventionsHotChocolateActivatesAsync() {
    // AddFiltering<TConvention>() and AddSorting<TConvention>() register the convention by Type and HotChocolate creates
    // it with ActivatorUtilities, so a native publish that trims the constructor fails schema creation ("Unable to
    // create a convention instance from Whizbang.Transports.HotChocolate.WhizbangFilterConvention").
    var declared = typeof(HotChocolateWhizbangExtensions).GetMethods()
      .Where(static m => m.Name == nameof(HotChocolateWhizbangExtensions.AddWhizbangLenses) && m.GetParameters().Length == 2)
      .SelectMany(static m => m.GetCustomAttributes<DynamicDependencyAttribute>())
      .Where(static a => a.MemberTypes.HasFlag(DynamicallyAccessedMemberTypes.PublicConstructors))
      .Select(static a => a.Type!)
      .ToHashSet();

    await Assert.That(declared).IsEquivalentTo([typeof(WhizbangFilterConvention), typeof(WhizbangSortConvention)]);
  }

  private static HashSet<Type> _declaredBy(Type extensions, string method) =>
    [.. extensions.GetMethod(method)!.GetCustomAttributes<DynamicDependencyAttribute>()
      .Where(static a => a.MemberTypes.HasFlag(DynamicallyAccessedMemberTypes.PublicProperties))
      .Select(static a => a.Type!)];

  /// <summary>Every Whizbang object type a value of the given types can hold, through properties, lists and nullables.</summary>
  private static HashSet<Type> _reachedFrom(params Type[] roots) {
    var found = new HashSet<Type>();
    foreach (var root in roots) {
      _walk(root, found);
    }
    return found;
  }

  private static void _walk(Type type, HashSet<Type> found) {
    type = Nullable.GetUnderlyingType(type) ?? type;
    if (type.IsArray) {
      _walk(type.GetElementType()!, found);
      return;
    }
    if (type.IsGenericType && type.Namespace?.StartsWith("System", StringComparison.Ordinal) == true) {
      foreach (var argument in type.GetGenericArguments()) {
        _walk(argument, found);
      }
      return;
    }
    if (type.IsEnum || type.Namespace?.StartsWith("Whizbang", StringComparison.Ordinal) != true || !found.Add(type)) {
      return;
    }
    foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance)) {
      _walk(property.PropertyType, found);
    }
  }
}

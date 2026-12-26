// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Assembly = System.Reflection.Assembly;

namespace Whizbang.Packages.Component.Tests;

/// <summary>
/// A member an older release never wrote reads as its declared default on every framework the packages ship for (#3277).
/// The .NET 10 System.Text.Json source generator creates an object with an initializer that assigns every init-only
/// member, passing the type's default (0, false, null) for one the JSON leaves out, so a declared default such as
/// <c>FormatVersion { get; init; } = 1</c> was lost on net10.0 and data written before the member existed was misread.
/// The .NET 11 generator assigns an init-only member only when the JSON names it, so no net11.0 test can see the loss by
/// reading JSON. This test finds every such member in every package's JSON contexts and repeats the .NET 10 assignment,
/// so it fails on either framework.
/// </summary>
/// <remarks>
/// <para>
/// The fix for a finding is an <c>init</c> accessor that keeps the default when it is given the type's default, as
/// <c>MessageEnvelope.DispatchContext</c> does, or, where the type's default is a value a writer can mean (an enum's
/// zero), a <c>[JsonConstructor]</c> whose parameter declares the same default, which the .NET 10 generator passes for a
/// member the JSON leaves out.
/// </para>
/// <para>
/// A type its context reads with a converter (<c>MessageHop</c>) is not checked: no generated creator builds it.
/// </para>
/// </remarks>
[Category("Component")]
[Category("Serialization")]
public sealed class JsonAbsentMemberDefaultTests {
  // Lists in the answers of the integrity operator endpoints. No Whizbang code reads these answers from JSON, and every
  // writer writes the list, so a default lost on read reaches only a consumer that deserializes one written without it.
  // Take a member off this list when its accessor keeps its default.
  private static readonly string[] _knownToLoseTheirDefault = [
    "Whizbang.Core.Messaging.IntegrityExclusionResult.Outcomes",
    "Whizbang.Core.Messaging.IntegrityExclusionSummary.Origins",
    "Whizbang.Core.Messaging.LegacyCompositeChildReport.Counts",
    "Whizbang.Core.Messaging.LegacyCompositeChildReport.TruncatedOrigins",
    "Whizbang.Core.Messaging.LegacyDuplicateCleanupResult.Outcomes",
  ];

  [Test]
  public async Task EveryInitOnlyMemberOfASerializedType_KeepsItsDefault_WhenTheJsonLeavesItOutAsync() {
    var lost = new Dictionary<string, string>(StringComparer.Ordinal);
    var checkedMembers = 0;
    foreach (var type in _serializedTypes()) {
      foreach (var member in _initOnlyMembers(type)) {
        checkedMembers++;
        if (_lostDefault(type, member) is { } change) {
          lost.Add($"{type.FullName}.{member.Name}", change);
        }
      }
    }

    await Assert.That(checkedMembers).IsGreaterThan(100).Because("an enumeration that finds too few would pass");
    await Assert.That(lost.Keys.Except(_knownToLoseTheirDefault)).IsEmpty()
      .Because("on net10.0 these members lose their declared default when the JSON leaves them out:\n"
        + string.Join("\n", lost.Select(l => $"{l.Key}: {l.Value}")));
    await Assert.That(_knownToLoseTheirDefault.Except(lost.Keys)).IsEmpty()
      .Because("a member that keeps its default now is taken off the list of known ones");
  }

  [Test]
  public async Task TheCheck_ReportsAnInitOnlyMemberThatLosesItsDefault_AndNoOtherAsync() {
    var lost = _initOnlyMembers(typeof(AbsentMemberSample)).Where(m => _lostDefault(typeof(AbsentMemberSample), m) is not null).Select(m => m.Name);

    await Assert.That(lost).IsEquivalentTo([nameof(AbsentMemberSample.InitWithDefault), nameof(AbsentMemberSample.InitCollection)]);
  }

  // What the .NET 10 generator's object creator does to a member the JSON left out, or null when its default survives.
  private static string? _lostDefault(Type type, PropertyInfo member) {
    var constructor = _constructor(type);
    var parameters = constructor?.GetParameters() ?? [];
    var arguments = parameters.Select(p => p.HasDefaultValue ? p.DefaultValue : _default(p.ParameterType)).ToArray();
    object instance;
    try {
      instance = constructor is null ? Activator.CreateInstance(type)! : constructor.Invoke(arguments);
    } catch (TargetInvocationException) {
      return null;   // The type refuses to be built from absent members, so reading throws instead of losing a default.
    }

    // A member a constructor parameter supplies is assigned that argument again; any other, its type's default.
    var parameter = Array.FindIndex(parameters, p => string.Equals(p.Name, member.Name, StringComparison.OrdinalIgnoreCase));
    var assigned = parameter >= 0 ? arguments[parameter] : _default(member.PropertyType);
    var before = member.GetValue(instance);
    member.SetValue(instance, assigned);
    var after = member.GetValue(instance);
    return Equals(before, after) || !Equals(after, assigned) ? null : $"{before ?? "null"} becomes {after ?? "null"}";
  }

  private static ConstructorInfo? _constructor(Type type) {
#pragma warning disable S3011 // A generated context calls an internal [JsonConstructor] in its own assembly; the check repeats its call.
    var annotated = type.GetConstructors(BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)
      .FirstOrDefault(c => c.GetCustomAttribute<JsonConstructorAttribute>() is not null);
#pragma warning restore S3011
    var constructors = type.GetConstructors(BindingFlags.Public | BindingFlags.Instance);
    return annotated
      ?? constructors.FirstOrDefault(c => c.GetParameters().Length == 0)
      ?? (constructors.Length == 1 ? constructors[0] : null);
  }

  private static object? _default(Type type) =>
    type.IsValueType && Nullable.GetUnderlyingType(type) is null ? RuntimeHelpers.GetUninitializedObject(type) : null;

  // The init-only members the serializer reads. A required one the JSON leaves out is an error, not a default, unless the
  // constructor sets every required member.
  private static IEnumerable<PropertyInfo> _initOnlyMembers(Type type) {
    var setsRequired = _constructor(type)?.GetCustomAttribute<SetsRequiredMembersAttribute>() is not null;
    return type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
      .Where(p => p.GetIndexParameters().Length == 0 && p.CanRead
        && p.SetMethod?.ReturnParameter.GetRequiredCustomModifiers().Contains(typeof(IsExternalInit)) == true
        && p.SetMethod.IsPublic
        && p.GetCustomAttribute<JsonIgnoreAttribute>() is not { Condition: JsonIgnoreCondition.Always }
        && (setsRequired || p.GetCustomAttribute<RequiredMemberAttribute>() is null));
  }

  // Every type a package's System.Text.Json contexts generate an object reader for, the ones reached through a member
  // included: the generated context declares a JsonTypeInfo<T> property for each.
  private static IEnumerable<Type> _serializedTypes() =>
    ShippedPackages.RuntimePackageNames()
      .SelectMany(package => ShippedPackages.LoadableTypes(Assembly.Load(new AssemblyName(package))))
      .Where(t => typeof(JsonSerializerContext).IsAssignableFrom(t)
        && t.GetCustomAttributesData().Any(a => a.AttributeType == typeof(JsonSerializableAttribute)))
      .Select(t => (JsonSerializerContext)t.GetProperty("Default", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!)
      .SelectMany(context => context.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(p => p.PropertyType.IsGenericType && p.PropertyType.GetGenericTypeDefinition() == typeof(JsonTypeInfo<>))
        .Select(p => p.PropertyType.GetGenericArguments()[0])
        .Where(t => t is { IsAbstract: false, IsInterface: false }
          && t.Assembly.GetName().Name!.StartsWith("Whizbang.", StringComparison.Ordinal)
          && context.GetTypeInfo(t)?.Kind == JsonTypeInfoKind.Object))
      .Distinct();
}

/// <summary>Every shape the check tells apart: only the two init-only members whose default is not the type's lose it.</summary>
internal sealed record AbsentMemberSample(string Positional) {
  public int InitWithDefault { get; init; } = 1;
  public List<string> InitCollection { get; init; } = [];
  public int InitWithoutDefault { get; init; }
  public int SetWithDefault { get; set; } = 1;
  [JsonIgnore] public int Ignored { get; init; } = 1;
  private readonly string _kept = "kept";
  public string InitThatKeepsItsDefault { get => _kept; init => _kept = value ?? "kept"; }
}

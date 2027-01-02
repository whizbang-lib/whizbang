// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.CodeAnalysis;
using Whizbang.Generators.Shared.Utilities;
using Whizbang.Generators.Utilities;

namespace Whizbang.Generators.Contracts;

/// <summary>The versions of its message a member is in, and its name in each, as its <c>[InVersions]</c> attributes say.</summary>
/// <docs>fundamentals/events/message-contract-versions</docs>
/// <tests>tests/Whizbang.Generators.Tests/Analyzers/MessageContractFieldVersionTests.cs</tests>
internal sealed class MemberVersions {
  // A version is one change to one message. Past this it is a typing error, and each version costs work in every build.
  private const int HIGHEST_VERSION = 1000;

  private const string IN_VERSIONS_ATTRIBUTE = "global::Whizbang.Core.Attributes.InVersionsAttribute";

  private const string FORMER_NAME_ATTRIBUTE = "global::Whizbang.Core.Attributes.FormerNameAttribute";

  private readonly List<Range> _ranges;

  private MemberVersions(IPropertySymbol property, List<Range> ranges) {
    Property = property;
    _ranges = ranges;
  }

  /// <summary>One attribute: its first and last version, both inclusive, and the name the member had in them, if another.</summary>
  private sealed record Range(int From, int Through, string? Name, string? Reason);

  /// <summary>The member.</summary>
  public IPropertySymbol Property { get; }

  /// <summary>Why the attributes can't be right, or null.</summary>
  public string? Problem { get; private set; }

  /// <summary>Whether the member has the attribute at all.</summary>
  public bool IsGiven => _ranges.Count > 0 || Problem is not null;

  /// <summary>
  /// Each version these attributes make, with the reason given: the first with the member, and the first without it or its
  /// name. An attribute that makes both has one reason, which is about the later one: it was rewritten when that was made.
  /// </summary>
  public IEnumerable<(int Version, string? Reason, bool IsItsOwn)> Makes => _ranges.SelectMany(_madeBy).Where(static m => m.Version > 1);

  private static IEnumerable<(int Version, string? Reason, bool IsItsOwn)> _madeBy(Range range) => range.Through == int.MaxValue
    ? [(range.From, range.Reason, true)]
    : [(range.From, range.Reason, false), (range.Through + 1, range.Reason, true)];

  /// <summary>The JSON names the member had, oldest first, leaving out its own.</summary>
  public IEnumerable<string> FormerNames => _ranges.Select(static r => r.Name).OfType<string>().Concat(NamesGiven).Distinct()
    .Where(name => name != OwnName && !string.IsNullOrWhiteSpace(name));

  /// <summary>The member's JSON name.</summary>
  public string OwnName => JsonMemberRules.PropertyName(Property) ?? Property.Name;

  /// <summary>The names <c>[FormerName]</c> gives it, as written: it is for a type messages carry, which has no versions.</summary>
  public IReadOnlyList<string> NamesGiven { get; private set; } = [];

  /// <summary>Reads the attributes on <paramref name="property"/>, or on the constructor parameter it comes from.</summary>
  public static MemberVersions Read(INamedTypeSymbol owner, IPropertySymbol property) {
    var parameters = owner.InstanceConstructors.SelectMany(static c => c.Parameters)
      .Where(p => string.Equals(p.Name, property.Name, System.StringComparison.OrdinalIgnoreCase));
    var all = property.GetAttributes().Concat(parameters.SelectMany(static p => p.GetAttributes())).ToList();
    var attributes = all.Where(static a => TypeNameUtilities.IsFullyQualifiedNamed(a.AttributeClass, IN_VERSIONS_ATTRIBUTE)).ToList();
    IReadOnlyList<string> names = [.. all.Where(static a => TypeNameUtilities.IsFullyQualifiedNamed(a.AttributeClass, FORMER_NAME_ATTRIBUTE))
      .Select(static a => a.ConstructorArguments.FirstOrDefault().Value as string ?? "")];
    var ranges = new List<Range>();
    foreach (var attribute in attributes) {
      var from = AttributeUtilities.GetIntValue(attribute, "From", 0);
      var through = AttributeUtilities.GetIntValue(attribute, "Through", 0);
      var name = AttributeUtilities.GetStringValue(attribute, "Name");
      if (_problemOf(from, through, name) is { } problem) {
        return new(property, []) { Problem = problem, NamesGiven = names };
      }
      ranges.Add(new(from == 0 ? 1 : from, through == 0 ? int.MaxValue : through, name, AttributeUtilities.GetStringValue(attribute, "Reason")));
    }
    ranges.Sort(static (a, b) => a.From.CompareTo(b.From));
    var twice = ranges.Zip(ranges.Skip(1), static (first, second) => (first, second)).FirstOrDefault(static pair => pair.second.From <= pair.first.Through);
    return twice.second is null
      ? new(property, ranges) { NamesGiven = names }
      : new(property, []) { Problem = $"version {_number(twice.second.From)} is given twice.", NamesGiven = names };
  }

  /// <summary>The member's JSON name in <paramref name="version"/>, or null when it isn't in it.</summary>
  public string? NameIn(int version) {
    var own = JsonMemberRules.PropertyName(Property) ?? Property.Name;
    if (_ranges.Find(r => r.From <= version && version <= r.Through) is { } range) {
      return range.Name ?? own;
    }
    // With former names only, the member is there from the first of them on, under its own name wherever none is given.
    return _ranges.Count == 0 || (_ranges.TrueForAll(static r => r.Name is not null) && version > _ranges[0].From) ? own : null;
  }

  private static string? _problemOf(int from, int through, string? name) {
    if (from == 0 && through == 0 && name is null) {
      return "it says nothing. Give the first version the member is in, or the last.";
    }
    if (from < 0 || through < 0) {
      return "versions count from 1 up.";
    }
    if (from > HIGHEST_VERSION || through > HIGHEST_VERSION) {
      return $"a message can't have more than {_number(HIGHEST_VERSION)} versions.";
    }
    if (name is not null && string.IsNullOrWhiteSpace(name)) {
      return "the name is blank.";
    }
    if (name is not null && through == 0) {
      return "a former name needs Through, the last version that used it.";
    }
    return through != 0 && through < from ? $"it ends in version {_number(through)}, before it starts in version {_number(from)}." : null;
  }

  private static string _number(int number) => number.ToString(CultureInfo.InvariantCulture);
}

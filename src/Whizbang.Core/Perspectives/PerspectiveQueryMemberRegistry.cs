// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;

namespace Whizbang.Core.Perspectives;

/// <summary>What a perspective model member holds, as a query sees it.</summary>
/// <docs>apis/graphql/filtering</docs>
public enum PerspectiveQueryMemberShape {
  /// <summary>A single value: a string, a number, a date or time, a Guid, an enumeration, a strong id.</summary>
  Scalar = 0,

  /// <summary>A value with members of its own (a class, a record, a struct), stored as a nested document.</summary>
  Composite = 1,

  /// <summary>A list, stored as a JSON array; <see cref="PerspectiveQueryMember.Element"/> describes its elements.</summary>
  List = 2,

  /// <summary>
  /// A dictionary, stored as a JSON object keyed by the dictionary's keys; <see cref="PerspectiveQueryMember.Element"/>
  /// describes its values.
  /// </summary>
  Dictionary = 3,
}

/// <summary>
/// A member of a perspective model as a query translates it: the member's name, the key its value is stored under, its
/// type, its shape, and what it holds (its members, its elements, the subtypes an abstract member can be stored as).
/// </summary>
/// <remarks>
/// Built by generated code for every model a request can query (#3166), so a translator reads the stored key of a member
/// and the shape of its value without reading the model's attributes at run time.
/// </remarks>
/// <docs>apis/graphql/filtering</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveQueryMemberRegistryTests.cs</tests>
public sealed record PerspectiveQueryMember {
  /// <summary>Describes one member; an object's members, a list's element and the rest are set as properties.</summary>
  /// <param name="name">The member's name in the model; empty for a list's element or a dictionary's value.</param>
  /// <param name="jsonKey">The key the member is stored under; empty for a list's element or a dictionary's value.</param>
  /// <param name="type">The member's declared type.</param>
  /// <param name="shape">What the member holds.</param>
  public PerspectiveQueryMember(string name, string jsonKey, Type type, PerspectiveQueryMemberShape shape) {
    ArgumentNullException.ThrowIfNull(name);
    ArgumentNullException.ThrowIfNull(jsonKey);
    ArgumentNullException.ThrowIfNull(type);
    Name = name;
    JsonKey = jsonKey;
    Type = type;
    Shape = shape;
  }

  /// <summary>The member's name in the model.</summary>
  public string Name { get; init; }

  /// <summary>The key the member is stored under.</summary>
  public string JsonKey { get; init; }

  /// <summary>The member's declared type.</summary>
  public Type Type { get; init; }

  /// <summary>What the member holds.</summary>
  public PerspectiveQueryMemberShape Shape { get; init; }

  /// <summary>A composite's members (for an abstract member, its base type's); empty for any other shape.</summary>
  public IReadOnlyList<PerspectiveQueryMember> Members { get; init; } = [];

  /// <summary>A list's element or a dictionary's value; null for any other shape.</summary>
  public PerspectiveQueryMember? Element { get; init; }

  /// <summary>For an abstract member, the key its stored subtype is named under; otherwise null.</summary>
  public string? Discriminator { get; init; }

  /// <summary>For an abstract member, the subtypes it can be stored as; otherwise empty.</summary>
  public IReadOnlyList<PerspectiveQueryMemberSubtype> Subtypes { get; init; } = [];

  /// <summary>For an enumeration, whether it is stored as its name rather than its number.</summary>
  public bool EnumAsName { get; init; }

  /// <summary>The member of this composite named <paramref name="name"/>, or null.</summary>
  /// <param name="name">The member's name in the model.</param>
  /// <returns>The member, or null when this member has none by that name.</returns>
  public PerspectiveQueryMember? Member(string name) => Find(Members, name);

  // The member of a list named <paramref name="name"/>, or null.
  internal static PerspectiveQueryMember? Find(IReadOnlyList<PerspectiveQueryMember> members, string name) =>
    members.FirstOrDefault(member => string.Equals(member.Name, name, StringComparison.Ordinal));
}

/// <summary>A subtype an abstract member can be stored as.</summary>
/// <param name="Discriminator">The value its discriminator key holds for this subtype.</param>
/// <param name="Type">The subtype.</param>
/// <param name="Members">The subtype's members, its base type's included.</param>
/// <docs>apis/graphql/filtering</docs>
public sealed record PerspectiveQueryMemberSubtype(string Discriminator, Type Type, IReadOnlyList<PerspectiveQueryMember> Members);

/// <summary>
/// The members of every perspective model a request can query, as a query translates them, registered by generated code
/// at assembly load (#3166).
/// </summary>
/// <remarks>
/// A registry rather than a lookup for the reason <see cref="QueryExposureRegistry"/> is one: the surface that exposes a
/// model is often declared in another assembly than the model, so each assembly registers the models it exposes. No
/// reflection, so it survives trimming and native compilation.
/// </remarks>
/// <docs>apis/graphql/filtering</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveQueryMemberRegistryTests.cs</tests>
public static class PerspectiveQueryMemberRegistry {
  private static readonly ConcurrentDictionary<Type, IReadOnlyList<PerspectiveQueryMember>> _members = new();

  /// <summary>Registers the members of <typeparamref name="TModel"/>, replacing any registered before.</summary>
  /// <typeparam name="TModel">The perspective model.</typeparam>
  /// <param name="members">Its members.</param>
  public static void Register<TModel>(IReadOnlyList<PerspectiveQueryMember> members) where TModel : class {
    ArgumentNullException.ThrowIfNull(members);
    _members[typeof(TModel)] = members;
  }

  /// <summary>The registered members of <paramref name="model"/>, or null when none are registered.</summary>
  /// <param name="model">The perspective model.</param>
  /// <returns>Its members, or null.</returns>
  public static IReadOnlyList<PerspectiveQueryMember>? MembersOf(Type model) {
    ArgumentNullException.ThrowIfNull(model);
    return _members.TryGetValue(model, out var members) ? members : null;
  }

  /// <summary>
  /// The member a path of names reaches from <paramref name="model"/>: through an object's members, and through a list's
  /// element or a dictionary's value to its members. Null when the model is not registered or the path leads nowhere.
  /// </summary>
  /// <param name="model">The perspective model.</param>
  /// <param name="path">Member names, outermost first.</param>
  /// <returns>The member, or null.</returns>
  public static PerspectiveQueryMember? Resolve(Type model, IReadOnlyList<string> path) {
    ArgumentNullException.ThrowIfNull(model);
    ArgumentNullException.ThrowIfNull(path);
    if (path.Count == 0 || MembersOf(model) is not { } members) {
      return null;
    }

    var current = PerspectiveQueryMember.Find(members, path[0]);
    for (var i = 1; i < path.Count && current is not null; i++) {
      current = PerspectiveQueryMember.Find(_membersWithin(current), path[i]);
    }
    return current;
  }

  // The members a path continues into: an object's own, or a list's or dictionary's element's.
  private static IReadOnlyList<PerspectiveQueryMember> _membersWithin(PerspectiveQueryMember member) =>
    member.Element is { } element ? element.Members : member.Members;
}

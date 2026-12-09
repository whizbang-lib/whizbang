// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text.Json;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.DataProtection;

/// <summary>
/// One protected member of a message type, as the generator registered it: its CLR name, its class and purpose, and which
/// of the type's <see cref="Attributes.DataSubjectIdAttribute"/> members names its subject.
/// </summary>
/// <param name="Name">The member's CLR name.</param>
/// <param name="DataClass">The member's data class.</param>
/// <param name="Purpose">The member's purpose, or <see langword="null"/> for the class's default key.</param>
/// <param name="SubjectIndex">The index of its subject among the type's subject id members, in declaration order.</param>
/// <docs>fundamentals/security/subject-data-protection#declaring-protected-data</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/ProtectedTypesTests.cs</tests>
public sealed record ProtectedMember(string Name, string DataClass, string? Purpose, int SubjectIndex) {
  /// <summary>
  /// How the member is stored in a projection row, as declared (<see cref="Attributes.ProtectedAttribute.Storage"/>);
  /// <see cref="Attributes.ProtectedStorage.ServiceDefault"/> when the declaration names none.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Tests/DataProtection/ProtectedStorageTests.cs</tests>
  public Attributes.ProtectedStorage Storage { get; init; }

  /// <summary>Whether the member also stores a keyed hash for equality lookups (<see cref="Attributes.ProtectedAttribute.Indexed"/>).</summary>
  /// <tests>tests/Whizbang.Core.Tests/DataProtection/ProtectedIndexTests.cs</tests>
  public bool Indexed { get; init; }

  /// <summary>The (class, purpose) the member's index key belongs to.</summary>
  /// <tests>tests/Whizbang.Core.Tests/DataProtection/ProtectedIndexTests.cs</tests>
  public ProtectedIndexSlice Slice => new(DataClass, Purpose);

  /// <summary>How the member is stored under a service whose default is <paramref name="serviceDefault"/>.</summary>
  /// <param name="serviceDefault">The service's <c>Whizbang:DataProtection:DefaultProjectionStorage</c>.</param>
  /// <returns><see cref="Attributes.ProtectedStorage.Plaintext"/> or <see cref="Attributes.ProtectedStorage.Ciphertext"/>.</returns>
  /// <tests>tests/Whizbang.Core.Tests/DataProtection/ProtectedStorageTests.cs</tests>
  public Attributes.ProtectedStorage StorageUnder(Attributes.ProtectedStorage serviceDefault) {
    if (Storage != Attributes.ProtectedStorage.ServiceDefault) {
      return Storage;
    }
    // A default that is itself unset is the shipped one.
    return serviceDefault == Attributes.ProtectedStorage.Plaintext ? Attributes.ProtectedStorage.Plaintext : Attributes.ProtectedStorage.Ciphertext;
  }
}

/// <summary>
/// The message types with protected members, each with how to read its subject ids, registered by every assembly's
/// generated JSON context when the assembly loads. The pipeline reads them here, without reflection, to know which keys a
/// message needs before it is serialized or read.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#how-it-works</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/ProtectedTypesTests.cs</tests>
public static class ProtectedTypes {
  private sealed record Registration(
    Type Type, Func<object, Guid?[]> ReadSubjects, string[] SubjectJsonNames, ProtectedMember[] Members,
    (string DataClass, string? Purpose)[] Slices) {
    public bool Document { get; init; }

    // #2980: the subject id members' own names, which a physical field is registered by; the JSON names when not given.
    public string[] SubjectMemberNames { get; init; } = SubjectJsonNames;
  }

  private static readonly ConcurrentDictionary<Type, Registration> _byType = new();
  private static readonly ConcurrentDictionary<string, Registration> _byName = new(StringComparer.Ordinal);

  /// <summary>Registers a protected type. Called by generated code; the first registration of a type is kept.</summary>
  /// <param name="type">The message type.</param>
  /// <param name="subjectIdsOf">Reads the type's subject ids, one per subject id member in declaration order (null when unset).</param>
  /// <param name="subjectJsonNames">The JSON names the subject id members are written under, in the same order.</param>
  /// <param name="members">The protected members.</param>
  [EditorBrowsable(EditorBrowsableState.Never)]
  public static void Register(Type type, Func<object, Guid?[]> subjectIdsOf, string[] subjectJsonNames, ProtectedMember[] members) {
    ArgumentNullException.ThrowIfNull(type);
    ArgumentNullException.ThrowIfNull(subjectIdsOf);
    ArgumentNullException.ThrowIfNull(subjectJsonNames);
    ArgumentNullException.ThrowIfNull(members);
    var slices = members.Select(static m => (m.DataClass, string.IsNullOrEmpty(m.Purpose) ? null : m.Purpose)).Distinct().ToArray();
    var registration = new Registration(type, subjectIdsOf, subjectJsonNames, members, slices);
    if (_byType.TryAdd(type, registration)) {
      _byName.TryAdd(TypeNameFormatter.FormatClrTypeName(type), registration);
    }
  }

  /// <summary>
  /// Registers a perspective model with protected members (#2918): stored as a document, whose protected members are kept
  /// in their projection storage. Called by generated code; the first registration of a type is kept.
  /// </summary>
  /// <param name="type">The model type.</param>
  /// <param name="subjectIdsOf">Reads the model's subject ids, one per subject id member in declaration order.</param>
  /// <param name="subjectJsonNames">The JSON names the subject id members are written under, in the same order.</param>
  /// <param name="members">The protected members.</param>
  [EditorBrowsable(EditorBrowsableState.Never)]
  public static void RegisterDocument(Type type, Func<object, Guid?[]> subjectIdsOf, string[] subjectJsonNames, ProtectedMember[] members) {
    ArgumentNullException.ThrowIfNull(type);
    ArgumentNullException.ThrowIfNull(subjectIdsOf);
    ArgumentNullException.ThrowIfNull(subjectJsonNames);
    ArgumentNullException.ThrowIfNull(members);
    var slices = members.Select(static m => (m.DataClass, string.IsNullOrEmpty(m.Purpose) ? null : m.Purpose)).Distinct().ToArray();
    var registration = new Registration(type, subjectIdsOf, subjectJsonNames, members, slices) { Document = true };
    if (_byType.TryAdd(type, registration)) {
      _byName.TryAdd(TypeNameFormatter.FormatClrTypeName(type), registration);
    }
  }

  /// <summary>
  /// Registers a perspective model with protected members, naming its subject id members as well as their JSON names, so
  /// a subject id stored as a physical field is found in its column (#2980). Called by generated code; the first
  /// registration of a type is kept.
  /// </summary>
  /// <param name="type">The model type.</param>
  /// <param name="subjectIdsOf">Reads the model's subject ids, one per subject id member in declaration order.</param>
  /// <param name="subjectJsonNames">The JSON names the subject id members are written under, in the same order.</param>
  /// <param name="members">The protected members.</param>
  /// <param name="subjectMemberNames">The subject id members' own names, in the same order.</param>
  [EditorBrowsable(EditorBrowsableState.Never)]
  public static void RegisterDocument(
      Type type, Func<object, Guid?[]> subjectIdsOf, string[] subjectJsonNames, ProtectedMember[] members, string[] subjectMemberNames) {
    ArgumentNullException.ThrowIfNull(type);
    ArgumentNullException.ThrowIfNull(subjectIdsOf);
    ArgumentNullException.ThrowIfNull(subjectJsonNames);
    ArgumentNullException.ThrowIfNull(members);
    ArgumentNullException.ThrowIfNull(subjectMemberNames);
    var slices = members.Select(static m => (m.DataClass, string.IsNullOrEmpty(m.Purpose) ? null : m.Purpose)).Distinct().ToArray();
    var registration = new Registration(type, subjectIdsOf, subjectJsonNames, members, slices) {
      Document = true,
      SubjectMemberNames = subjectMemberNames,
    };
    if (_byType.TryAdd(type, registration)) {
      _byName.TryAdd(TypeNameFormatter.FormatClrTypeName(type), registration);
    }
  }

  /// <summary>Whether <paramref name="type"/> is a perspective model with protected members.</summary>
  /// <param name="type">The type.</param>
  /// <returns>Whether it is registered as a protected document.</returns>
  public static bool IsDocument(Type type) {
    ArgumentNullException.ThrowIfNull(type);
    return _byType.TryGetValue(type, out var registration) && registration.Document;
  }

  /// <summary>Every (class, purpose) a protected perspective model registered in this process seals a member under.</summary>
  /// <returns>The distinct slices.</returns>
  public static IReadOnlyList<ProtectedIndexSlice> DocumentSlices() =>
    [.. _byType.Values.Where(static r => r.Document).SelectMany(static r => r.Slices)
      .Select(static s => new ProtectedIndexSlice(s.DataClass, s.Purpose)).Distinct()];

  /// <summary>Every (class, purpose) an indexed member of a protected perspective model needs an index key for.</summary>
  /// <returns>The distinct slices.</returns>
  public static IReadOnlyList<ProtectedIndexSlice> IndexedSlices() =>
    [.. _byType.Values.Where(static r => r.Document).SelectMany(static r => r.Members)
      .Where(static m => m.Indexed).Select(static m => m.Slice).Distinct()];

  /// <summary>The protected member <paramref name="name"/> of <paramref name="type"/>, or <see langword="null"/>.</summary>
  /// <param name="type">The type.</param>
  /// <param name="name">The member's CLR name.</param>
  /// <returns>The member, or <see langword="null"/>.</returns>
  public static ProtectedMember? MemberOf(Type type, string name) {
    ArgumentNullException.ThrowIfNull(type);
    return _byType.TryGetValue(type, out var registration)
      ? Array.Find(registration.Members, m => string.Equals(m.Name, name, StringComparison.Ordinal))
      : null;
  }

  /// <summary>Whether any protected type is registered in this process.</summary>
  public static bool Any => !_byType.IsEmpty;

  /// <summary>Whether <paramref name="type"/> has protected members.</summary>
  /// <param name="type">The type.</param>
  /// <returns>Whether it is registered as protected.</returns>
  public static bool IsProtected(Type type) {
    ArgumentNullException.ThrowIfNull(type);
    return _byType.ContainsKey(type);
  }

  /// <summary>Every registered protected type, as a snapshot.</summary>
  /// <returns>The types.</returns>
  public static IReadOnlyList<Type> Types() => [.. _byType.Keys];

  /// <summary>The protected members of <paramref name="type"/>, empty when it has none.</summary>
  /// <param name="type">The type.</param>
  /// <returns>The members.</returns>
  public static IReadOnlyList<ProtectedMember> MembersOf(Type type) {
    ArgumentNullException.ThrowIfNull(type);
    return _byType.TryGetValue(type, out var registration) ? registration.Members : [];
  }

  /// <summary>
  /// A subject id member's value as a subject id: a <see cref="Guid"/>, a nullable one or a Whizbang id; <see langword="null"/>
  /// for an unset or empty id, and for any other type (which the analyzer refuses, WHIZ148).
  /// </summary>
  /// <typeparam name="T">The member's type.</typeparam>
  /// <param name="value">The value.</param>
  /// <returns>The subject id, or <see langword="null"/>.</returns>
  [EditorBrowsable(EditorBrowsableState.Never)]
  public static Guid? SubjectIdOf<T>(T value) => value switch {
    Guid id when id != Guid.Empty => id,
    IWhizbangId id when id.ToGuid() != Guid.Empty => id.ToGuid(),
    _ => null,
  };

  /// <summary>
  /// The distinct subject ids <paramref name="payload"/> is tagged with (stamped in its metadata and stored in
  /// <c>wh_event_store.subject_ids</c>), or <see langword="null"/> when its type is not protected or it names none.
  /// </summary>
  /// <param name="payload">A typed payload.</param>
  /// <returns>The subject ids, or <see langword="null"/>.</returns>
  public static List<Guid>? SubjectIdsOf(object? payload) =>
    payload is not null && _byType.TryGetValue(payload.GetType(), out var registration)
      ? _distinct(registration.ReadSubjects(payload))
      : null;

  /// <summary>
  /// The distinct subject ids a received or stored payload is tagged with: a <see cref="JsonElement"/> payload's type is found
  /// by <paramref name="wireTypeName"/> and its subject ids read by their JSON names (a subject id is never protected).
  /// </summary>
  /// <param name="payload">The payload, typed or a <see cref="JsonElement"/>.</param>
  /// <param name="wireTypeName">The payload's type name as the transport carried it.</param>
  /// <returns>The subject ids, or <see langword="null"/>.</returns>
  public static List<Guid>? SubjectIdsOf(object? payload, string? wireTypeName) {
    if (payload is not JsonElement json) {
      return SubjectIdsOf(payload);
    }
    return EventFlagsDeriver.ToClrTypeName(wireTypeName) is { } clrTypeName && _byName.TryGetValue(clrTypeName, out var registration)
      ? _distinct(_jsonSubjects(registration, json))
      : null;
  }

  /// <summary>The subject ids of a stored payload of <paramref name="type"/>, read from its JSON.</summary>
  /// <param name="type">The payload's type.</param>
  /// <param name="payload">The payload as JSON.</param>
  /// <returns>The distinct subject ids found, empty when none.</returns>
  public static IReadOnlyList<Guid> SubjectIdsOf(Type type, JsonElement payload) =>
    _byType.TryGetValue(type, out var registration) ? _distinct(_jsonSubjects(registration, payload)) ?? [] : [];

  /// <summary>The keys writing <paramref name="payload"/> needs: each protected member's (subject, class, purpose).</summary>
  /// <param name="payload">A typed payload of a protected type.</param>
  /// <returns>The distinct key references, empty for a type that is not protected.</returns>
  /// <exception cref="ProtectedDataException">A protected member's subject id is unset.</exception>
  public static IReadOnlyList<SubjectKeyRef> WriteRefsOf(object payload) {
    ArgumentNullException.ThrowIfNull(payload);
    if (!_byType.TryGetValue(payload.GetType(), out var registration)) {
      return [];
    }
    var subjects = registration.ReadSubjects(payload);
    var refs = new HashSet<SubjectKeyRef>();
    foreach (var member in registration.Members) {
      var subject = SubjectAt(subjects, member.SubjectIndex) ?? throw SubjectMissing(payload.GetType(), member.Name);
      refs.Add(new SubjectKeyRef(subject, member.DataClass, member.Purpose));
    }
    return [.. refs];
  }

  /// <summary>The keys reading a payload of <paramref name="type"/> tagged with <paramref name="subjectIds"/> may need.</summary>
  /// <param name="type">The payload's type.</param>
  /// <param name="subjectIds">The subject ids the payload names.</param>
  /// <returns>Every subject crossed with every (class, purpose) the type declares; empty for a type that is not protected.</returns>
  public static IReadOnlyList<SubjectKeyRef> ReadRefsFor(Type type, IReadOnlyCollection<Guid> subjectIds) {
    if (!_byType.TryGetValue(type, out var registration)) {
      return [];
    }
    List<SubjectKeyRef> refs = [];
    foreach (var subject in subjectIds) {
      foreach (var (dataClass, purpose) in registration.Slices) {
        refs.Add(new SubjectKeyRef(subject, dataClass, purpose));
      }
    }
    return refs;
  }

  /// <summary>The subject id of each subject id member of <paramref name="payload"/>, in declaration order.</summary>
  internal static Guid?[]? SubjectSlotsOf(object payload) =>
    _byType.TryGetValue(payload.GetType(), out var registration) ? registration.ReadSubjects(payload) : null;

  /// <summary>
  /// The subject at <paramref name="index"/>, or <see langword="null"/> when it is unset or the index names no subject (a
  /// declaration the analyzer refuses, WHIZ149 or WHIZ146, whose error was suppressed).
  /// </summary>
  internal static Guid? SubjectAt(Guid?[] subjects, int index) =>
    index >= 0 && index < subjects.Length ? subjects[index] : null;

  /// <summary>The exception for a protected member whose subject is unset.</summary>
  /// <summary>The names the subject id members of <paramref name="type"/> are stored under, in order; empty when it has none.</summary>
  internal static IReadOnlyList<string> SubjectJsonNamesOf(Type type) =>
    _byType.TryGetValue(type, out var registration) ? registration.SubjectJsonNames : [];

  /// <summary>
  /// Where each subject id of a perspective model is stored, in order (#2980): its column, when it is a physical field kept
  /// out of the document, otherwise its name in the document.
  /// </summary>
  internal static IReadOnlyList<SubjectSource> SubjectSourcesOf(Type type) {
    if (!_byType.TryGetValue(type, out var registration)) {
      return [];
    }
    var sources = new SubjectSource[registration.SubjectJsonNames.Length];
    for (var i = 0; i < sources.Length; i++) {
      sources[i] = Perspectives.PerspectivePhysicalFieldRegistry.TryResolve(type, registration.SubjectMemberNames[i], out var field)
        && !field.InDocument
        ? new SubjectSource(registration.SubjectJsonNames[i], field.ColumnName)
        : new SubjectSource(registration.SubjectJsonNames[i], null);
    }
    return sources;
  }

  internal static ProtectedDataException SubjectMissing(Type type, string member) =>
    new($"{TypeNameFormatter.DisplayName(type)}.{member} is protected, but its subject id is not set: a protected value is "
      + "sealed under its subject's key, so the subject id must be set before the message is sent or stored.");

  private static IEnumerable<Guid?> _jsonSubjects(Registration registration, JsonElement payload) {
    if (payload.ValueKind != JsonValueKind.Object) {
      yield break;
    }
    foreach (var name in registration.SubjectJsonNames) {
      yield return payload.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
        && value.TryGetGuid(out var id)
        ? SubjectIdOf(id)
        : null;
    }
  }

  private static List<Guid>? _distinct(IEnumerable<Guid?> ids) {
    List<Guid>? distinct = null;
    foreach (var id in ids) {
      if (id is { } subject && !(distinct ??= []).Contains(subject)) {
        distinct.Add(subject);
      }
    }
    return distinct;
  }
}

/// <summary>Where one subject id of a perspective model is stored (#2980).</summary>
/// <param name="JsonName">Its name in the document (and in a snapshot of the model).</param>
/// <param name="Column">Its column, when it is a physical field kept out of the document; otherwise null.</param>
internal readonly record struct SubjectSource(string JsonName, string? Column);

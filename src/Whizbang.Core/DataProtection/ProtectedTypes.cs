// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.ComponentModel;
using System.Text.Json;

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
public sealed record ProtectedMember(string Name, string DataClass, string? Purpose, int SubjectIndex);

/// <summary>
/// The message types with protected members, each with how to read its subject ids, registered by every assembly's
/// generated JSON context when the assembly loads. The pipeline reads them here, without reflection, to know which keys a
/// message needs before it is serialized or read.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#how-it-works</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/ProtectedTypesTests.cs</tests>
public static class ProtectedTypes {
  /// <summary>Registers a protected type. Called by generated code; the first registration of a type is kept.</summary>
  /// <param name="type">The message type.</param>
  /// <param name="subjectIdsOf">Reads the type's subject ids, one per subject id member in declaration order (null when unset).</param>
  /// <param name="subjectJsonNames">The JSON names the subject id members are written under, in the same order.</param>
  /// <param name="members">The protected members.</param>
  [EditorBrowsable(EditorBrowsableState.Never)]
  public static void Register(Type type, Func<object, Guid?[]> subjectIdsOf, string[] subjectJsonNames, ProtectedMember[] members) =>
    throw new NotImplementedException();

  /// <summary>Whether any protected type is registered in this process.</summary>
  public static bool Any => throw new NotImplementedException();

  /// <summary>Whether <paramref name="type"/> has protected members.</summary>
  /// <param name="type">The type.</param>
  /// <returns>Whether it is registered as protected.</returns>
  public static bool IsProtected(Type type) => throw new NotImplementedException();

  /// <summary>Every registered protected type, as a snapshot.</summary>
  /// <returns>The types.</returns>
  public static IReadOnlyList<Type> Types() => throw new NotImplementedException();

  /// <summary>The protected members of <paramref name="type"/>, empty when it has none.</summary>
  /// <param name="type">The type.</param>
  /// <returns>The members.</returns>
  public static IReadOnlyList<ProtectedMember> MembersOf(Type type) => throw new NotImplementedException();

  /// <summary>A subject id member's value as a subject id: <see langword="null"/> for an unset or empty id.</summary>
  /// <param name="value">The value.</param>
  /// <returns>The subject id, or <see langword="null"/>.</returns>
  [EditorBrowsable(EditorBrowsableState.Never)]
  public static Guid? SubjectIdOf(Guid value) => throw new NotImplementedException();

  /// <summary>A subject id member's value as a subject id: <see langword="null"/> for an unset or empty id.</summary>
  /// <param name="value">The value.</param>
  /// <returns>The subject id, or <see langword="null"/>.</returns>
  [EditorBrowsable(EditorBrowsableState.Never)]
  public static Guid? SubjectIdOf(Guid? value) => throw new NotImplementedException();

  /// <summary>A subject id member's value as a subject id: <see langword="null"/> for an unset or empty id.</summary>
  /// <param name="value">The value.</param>
  /// <returns>The subject id, or <see langword="null"/>.</returns>
  [EditorBrowsable(EditorBrowsableState.Never)]
  public static Guid? SubjectIdOf(IWhizbangId? value) => throw new NotImplementedException();

  /// <summary>
  /// The distinct subject ids <paramref name="payload"/> is tagged with (stamped in its metadata and stored in
  /// <c>wh_event_store.subject_ids</c>), or <see langword="null"/> when its type is not protected or it names none.
  /// </summary>
  /// <param name="payload">A typed payload.</param>
  /// <returns>The subject ids, or <see langword="null"/>.</returns>
  public static List<Guid>? SubjectIdsOf(object? payload) => throw new NotImplementedException();

  /// <summary>
  /// The distinct subject ids a received or stored payload is tagged with: a <see cref="JsonElement"/> payload's type is found
  /// by <paramref name="wireTypeName"/> and its subject ids read by their JSON names (a subject id is never protected).
  /// </summary>
  /// <param name="payload">The payload, typed or a <see cref="JsonElement"/>.</param>
  /// <param name="wireTypeName">The payload's type name as the transport carried it.</param>
  /// <returns>The subject ids, or <see langword="null"/>.</returns>
  public static List<Guid>? SubjectIdsOf(object? payload, string? wireTypeName) => throw new NotImplementedException();

  /// <summary>The subject ids of a stored payload of <paramref name="type"/>, read from its JSON.</summary>
  /// <param name="type">The payload's type.</param>
  /// <param name="payload">The payload as JSON.</param>
  /// <returns>The distinct subject ids found, empty when none.</returns>
  public static IReadOnlyList<Guid> SubjectIdsOf(Type type, JsonElement payload) => throw new NotImplementedException();

  /// <summary>The keys writing <paramref name="payload"/> needs: each protected member's (subject, class, purpose).</summary>
  /// <param name="payload">A typed payload of a protected type.</param>
  /// <returns>The distinct key references, empty for a type that is not protected.</returns>
  /// <exception cref="ProtectedDataException">A protected member's subject id is unset.</exception>
  public static IReadOnlyList<SubjectKeyRef> WriteRefsOf(object payload) => throw new NotImplementedException();

  /// <summary>The keys reading a payload of <paramref name="type"/> tagged with <paramref name="subjectIds"/> may need.</summary>
  /// <param name="type">The payload's type.</param>
  /// <param name="subjectIds">The subject ids the payload names.</param>
  /// <returns>Every subject crossed with every (class, purpose) the type declares; empty for a type that is not protected.</returns>
  public static IReadOnlyList<SubjectKeyRef> ReadRefsFor(Type type, IReadOnlyCollection<Guid> subjectIds) =>
    throw new NotImplementedException();

  /// <summary>The subject id of each subject id member of <paramref name="payload"/>, in declaration order.</summary>
  internal static Guid?[] SubjectSlotsOf(object payload) => throw new NotImplementedException();
}

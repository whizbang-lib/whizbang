// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Whizbang.Core.Attributes;
using Whizbang.Core.Serialization;
using Whizbang.Core.Temporal;

namespace Whizbang.Core.DataProtection;

/// <summary>
/// The occurrence a scheduled erasure fires (#3009): erase <paramref name="Subject"/>, or one class of it, or one purpose
/// of one class. The built-in <c>ScheduledSubjectErasureReceptor</c> reacts to it by erasing through
/// <see cref="ISubjectEraser"/> with <see cref="ToSelector"/>, the on-demand path, so its feed entry, cascade and
/// tombstone are those of an erasure asked for directly, recorded as <see cref="SubjectErasureOrigin.Scheduled"/>.
/// </summary>
/// <remarks>
/// A command, not an event: the subject is a payload value, not the message's own stream. It rides the temporal
/// engine's occurrences on <see cref="SubjectErasureSchedule.ControlStreamId"/> and names the subject by id only.
/// </remarks>
/// <param name="Subject">The subject to erase.</param>
/// <param name="DataClass">The class to erase, or <see langword="null"/> for every class.</param>
/// <param name="Purpose">The purpose of <paramref name="DataClass"/> to erase, or <see langword="null"/> for every purpose.</param>
/// <docs>fundamentals/security/subject-data-protection#scheduled-erasure</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectErasureSchedulerTests.cs</tests>
[PinnedId("0d6f46b4-c57d-4107-b54a-3725d91b3295")]
public sealed record ScheduledSubjectErasure(Guid Subject, string? DataClass, string? Purpose) : ICommand {
  /// <summary>
  /// The selector the occurrence erases with: the one <see cref="ISubjectEraser"/>'s entry point of the same level
  /// uses, recorded as scheduled.
  /// </summary>
  /// <returns>The selector.</returns>
  public SubjectKeySelector ToSelector() {
    SubjectKeySelector selector;
    if (DataClass is null) {
      selector = SubjectKeySelector.ForSubject(Subject);
    } else if (Purpose is null) {
      selector = SubjectKeySelector.ForClass(Subject, DataClass);
    } else {
      selector = SubjectKeySelector.ForPurpose(Subject, DataClass, Purpose);
    }
    return selector with { Origin = SubjectErasureOrigin.Scheduled };
  }
}

/// <summary>A scheduled erasure that has not fired yet (#3009).</summary>
/// <param name="Id">The schedule's id: what <see cref="ISubjectErasureScheduler.RescheduleAsync"/> and
/// <see cref="ISubjectErasureScheduler.CancelAsync"/> take.</param>
/// <param name="Subject">The subject to erase.</param>
/// <param name="DataClass">The class to erase, or <see langword="null"/> for every class.</param>
/// <param name="Purpose">The purpose to erase, or <see langword="null"/> for every purpose of the class.</param>
/// <param name="DueAt">When it fires.</param>
/// <docs>fundamentals/security/subject-data-protection#scheduled-erasure</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectErasureSchedulerTests.cs</tests>
public sealed record PendingSubjectErasure(Guid Id, Guid Subject, string? DataClass, string? Purpose, DateTimeOffset DueAt);

/// <summary>
/// How a scheduled erasure is stored on the temporal engine (#3009): a keyed one-shot schedule per target (subject,
/// class, purpose), whose key and id are derived from the target, so scheduling the same target again moves the one
/// pending erasure instead of stacking a second.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#scheduled-erasure</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectErasureSchedulerTests.cs</tests>
public static class SubjectErasureSchedule {
  private const string KEY_PREFIX = "whizbang:subject-erasure:";

  /// <summary>The control stream every scheduled erasure's occurrence is routed on; no application stream.</summary>
  public static Guid ControlStreamId { get; } = Guid.Parse("ca9ed894-213b-4553-903e-6a3bcdd899bc");

  /// <summary>The occurrence's stored type name.</summary>
  public static string EventType { get; } = TypeNameFormatter.Format(typeof(ScheduledSubjectErasure));

  /// <summary>
  /// What the key of every scheduled erasure of <paramref name="subject"/> starts with, or of every scheduled erasure
  /// when it is <see langword="null"/>: how a storage driver lists them.
  /// </summary>
  /// <param name="subject">The subject, or <see langword="null"/> for all.</param>
  /// <returns>The prefix.</returns>
  public static string KeyPrefixOf(Guid? subject) =>
    subject is { } id ? string.Create(CultureInfo.InvariantCulture, $"{KEY_PREFIX}{id:N}:") : KEY_PREFIX;

  /// <summary>
  /// The schedule key of <paramref name="target"/>. The class is length-prefixed, so no class or purpose text makes two
  /// targets share a key.
  /// </summary>
  /// <param name="target">The target.</param>
  /// <returns>The key.</returns>
  public static string KeyOf(ScheduledSubjectErasure target) {
    ArgumentNullException.ThrowIfNull(target);
    return string.Create(CultureInfo.InvariantCulture,
      $"{KeyPrefixOf(target.Subject)}{target.DataClass?.Length ?? -1}:{target.DataClass}:{target.Purpose}");
  }

  /// <summary>The schedule id of <paramref name="target"/>, derived from its key (stable, not a security boundary).</summary>
  /// <param name="target">The target.</param>
  /// <returns>The id.</returns>
  public static Guid IdOf(ScheduledSubjectErasure target) => new(SHA256.HashData(Encoding.UTF8.GetBytes(KeyOf(target))).AsSpan(0, 16));

  /// <summary>The occurrence's payload, serialized with the framework's source-generated type info.</summary>
  /// <param name="target">The target.</param>
  /// <returns>The JSON.</returns>
  public static string PayloadOf(ScheduledSubjectErasure target) {
    ArgumentNullException.ThrowIfNull(target);
    return JsonSerializer.Serialize(target, JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(typeof(ScheduledSubjectErasure)));
  }

  /// <summary>The target a stored occurrence payload names.</summary>
  /// <param name="payload">The stored JSON.</param>
  /// <returns>The target.</returns>
  /// <exception cref="JsonException">The payload does not read as a scheduled erasure.</exception>
  public static ScheduledSubjectErasure TargetOf(string payload) =>
    (ScheduledSubjectErasure?)JsonSerializer.Deserialize(payload, JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(typeof(ScheduledSubjectErasure)))
    ?? throw new JsonException("A scheduled erasure's stored payload is null.");

  /// <summary>The keyed one-shot schedule that erases <paramref name="target"/> at <paramref name="at"/>.</summary>
  /// <param name="target">The target.</param>
  /// <param name="at">When it fires.</param>
  /// <param name="authorityPrincipalId">The principal the occurrence runs as.</param>
  /// <returns>The definition.</returns>
  public static ScheduleDefinition DefinitionOf(ScheduledSubjectErasure target, DateTimeOffset at, Guid authorityPrincipalId) => new() {
    ScheduleId = IdOf(target),
    Key = KeyOf(target),
    StreamId = ControlStreamId,
    Kind = RecurrenceKind.OneShot,
    StartAt = at,
    EventType = EventType,
    EventDataJson = PayloadOf(target),
    AuthorityPrincipalId = authorityPrincipalId,
  };
}

// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;

namespace Whizbang.Core.Perspectives;

/// <summary>
/// What a perspective's rows promise about the order their events were folded in, when a writer asks for a rewind while
/// the worker is applying the stream (#2788): a late event the receive chain judges a straggler, or an origin position
/// that moves an event elsewhere in the replay.
/// </summary>
/// <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveOrderGuaranteeTests.cs</tests>
public enum PerspectiveOrderGuarantee {
  /// <summary>
  /// The default. A row written while a rewind was being asked for can show its events folded in arrival order until
  /// the rewind runs, and the rewind repairs it. The row write reads nothing extra.
  /// </summary>
  RepairsAfter = 0,

  /// <summary>
  /// Opt-in. Each row write checks, in its own statement, that the cursor is still at the generation the worker read
  /// (one read of the cursor's key per row). A write made stale by a rewind asked for meanwhile lands nowhere, and the
  /// worker redoes the stream through the rewind, so the row never shows an order the stream has been told is wrong.
  /// </summary>
  NeverShowsStaleOrder = 1,
}

/// <summary>
/// Overrides the service's order guarantee (<see cref="PerspectiveOrderGuarantee"/>) for one perspective. The
/// generator reads it and registers the perspective's guarantee, so the worker knows it without reflection.
/// </summary>
/// <param name="guarantee">The perspective's guarantee.</param>
/// <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
/// <tests>tests/Whizbang.Generators.Tests/PerspectiveOrderGuaranteeGeneratorTests.cs</tests>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class PerspectiveOrderGuaranteeAttribute(PerspectiveOrderGuarantee guarantee) : Attribute {
  /// <summary>The perspective's guarantee.</summary>
  public PerspectiveOrderGuarantee Guarantee { get; } = guarantee;
}

/// <summary>
/// The order guarantee each perspective declares with <see cref="PerspectiveOrderGuaranteeAttribute"/>, registered by
/// its generated runner when its assembly loads.
/// </summary>
/// <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveOrderGuaranteeTests.cs</tests>
public static class PerspectiveOrderGuarantees {
  private static readonly ConcurrentDictionary<string, PerspectiveOrderGuarantee> _declared = new(StringComparer.Ordinal);
  private static readonly ConcurrentDictionary<string, Type> _models = new(StringComparer.Ordinal);

  /// <summary>Registers a perspective's declared guarantee.</summary>
  /// <param name="perspectiveName">The perspective's name, as cursors are keyed by.</param>
  /// <param name="declared">The guarantee it declares.</param>
  public static void Register(string perspectiveName, PerspectiveOrderGuarantee declared) {
    ArgumentException.ThrowIfNullOrWhiteSpace(perspectiveName);
    _declared[perspectiveName] = declared;
  }

  /// <summary>
  /// Registers a perspective's model and its declared guarantee, or none (null) to take the service's. Every generated
  /// runner registers its perspective this way.
  /// </summary>
  /// <param name="perspectiveName">The perspective's name, as cursors are keyed by.</param>
  /// <param name="modelType">The perspective's model.</param>
  /// <param name="declared">The guarantee it declares, or null.</param>
  public static void Register(string perspectiveName, Type modelType, PerspectiveOrderGuarantee? declared) {
    ArgumentException.ThrowIfNullOrWhiteSpace(perspectiveName);
    ArgumentNullException.ThrowIfNull(modelType);
    _models[perspectiveName] = modelType;
    if (declared is { } guarantee) {
      Register(perspectiveName, guarantee);
    }
  }

  /// <summary>
  /// The registered perspectives of <paramref name="modelType"/> that never show a stale order: those that declare it, and
  /// those that declare nothing when the service's guarantee is <see cref="PerspectiveOrderGuarantee.NeverShowsStaleOrder"/>.
  /// </summary>
  /// <param name="modelType">The model.</param>
  /// <param name="serviceDefault">The service's guarantee.</param>
  /// <returns>Their names, in name order.</returns>
  public static IReadOnlyList<string> StrictPerspectivesOf(Type modelType, PerspectiveOrderGuarantee serviceDefault) =>
    [.. _models
      .Where(m => m.Value == modelType && NeverShowsStaleOrder(m.Key, serviceDefault))
      .Select(static m => m.Key)
      .Order(StringComparer.Ordinal)];

  /// <summary>Whether the perspective's row writes are fenced by the cursor generation: its declared guarantee, else the service's.</summary>
  /// <param name="perspectiveName">The perspective's name.</param>
  /// <param name="serviceDefault">The service's guarantee (<c>PerspectiveWorkerOptions.OrderGuarantee</c>).</param>
  /// <returns>True for <see cref="PerspectiveOrderGuarantee.NeverShowsStaleOrder"/>.</returns>
  public static bool NeverShowsStaleOrder(string perspectiveName, PerspectiveOrderGuarantee serviceDefault) =>
    (_declared.TryGetValue(perspectiveName, out var declared) ? declared : serviceDefault)
      == PerspectiveOrderGuarantee.NeverShowsStaleOrder;
}

/// <summary>
/// A row write's cursor fence (#2788): the stream and perspective whose cursor it checks, and the generation the worker
/// read. The write lands only while the cursor is still at that generation.
/// </summary>
/// <param name="StreamId">The stream, which is the row's id.</param>
/// <param name="PerspectiveName">The perspective whose cursor is checked.</param>
/// <param name="Generation">The cursor generation the worker read (0 for a pair with no cursor).</param>
/// <param name="Holder">
/// The rebuild hold the write is made under (<see cref="IPerspectiveRebuildHolds"/>), or null for a worker's write. A
/// worker's write lands only while no rebuild holds the cursor; a rebuild's lands only while its own hold is live.
/// </param>
/// <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveOrderGuaranteeTests.cs</tests>
public readonly record struct PerspectiveCursorFence(Guid StreamId, string PerspectiveName, long Generation, Guid? Holder = null);

/// <summary>
/// The cursor fence of the apply in progress (#2788): set by the perspective worker around a strict pair's apply, read
/// by every row write it makes. A write prepared for a set-based batch carries it
/// (<see cref="PendingPerspectiveWrite.CursorFence"/>); a per-pair write reads it here. Only the pair's own row is
/// fenced: a fan-out write of another stream's row is not.
/// </summary>
/// <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveOrderGuaranteeTests.cs</tests>
public static class PerspectiveCursorFences {
  private static readonly AsyncLocal<PerspectiveCursorFence?> _current = new();

  /// <summary>The fence in scope, or null.</summary>
  public static PerspectiveCursorFence? Current => _current.Value;

  /// <summary>Puts <paramref name="fence"/> in scope until the returned scope is disposed; null puts none.</summary>
  /// <param name="fence">The fence.</param>
  /// <returns>The scope, which restores the fence that was in scope before.</returns>
  public static IDisposable Enter(PerspectiveCursorFence? fence) {
    var scope = new Scope(_current.Value);
    _current.Value = fence;
    return scope;
  }

  /// <summary>The fence in scope when it is for <paramref name="streamId"/>'s row, else null.</summary>
  /// <param name="streamId">The row's stream.</param>
  /// <returns>The fence, or null.</returns>
  public static PerspectiveCursorFence? For(Guid streamId) =>
    _current.Value is { } fence && fence.StreamId == streamId ? fence : null;

  private sealed class Scope(PerspectiveCursorFence? previous) : IDisposable {
    public void Dispose() => _current.Value = previous;
  }
}

/// <summary>
/// A strict perspective's row write landed nowhere (#2788): a writer asked for a rewind after the worker read the
/// cursor, so the fold it was writing is in an order the stream has been told is wrong. The worker reads the cursor again
/// and redoes the stream through the rewind.
/// </summary>
/// <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveOrderGuaranteeTests.cs</tests>
public sealed class PerspectiveCursorMovedException : Exception {
  /// <summary>Creates the exception for a stream and perspective.</summary>
  /// <param name="streamId">The stream.</param>
  /// <param name="perspectiveName">The perspective.</param>
  public PerspectiveCursorMovedException(Guid streamId, string perspectiveName)
    : base($"The cursor of {perspectiveName} for stream {streamId} moved on: a rewind was asked for while it was applied.") {
    StreamId = streamId;
    PerspectiveName = perspectiveName;
  }

  /// <summary>Creates the exception for a stream and perspective, with the database's refusal.</summary>
  /// <param name="streamId">The stream.</param>
  /// <param name="perspectiveName">The perspective.</param>
  /// <param name="innerException">What the database raised.</param>
  public PerspectiveCursorMovedException(Guid streamId, string perspectiveName, Exception innerException)
    : base($"The cursor of {perspectiveName} for stream {streamId} moved on: a rewind was asked for while it was applied.", innerException) {
    StreamId = streamId;
    PerspectiveName = perspectiveName;
  }

  /// <summary>Creates the exception.</summary>
  public PerspectiveCursorMovedException() : this(Guid.Empty, string.Empty) { }

  /// <summary>Creates the exception with a message.</summary>
  /// <param name="message">The message.</param>
  public PerspectiveCursorMovedException(string message) : base(message) => PerspectiveName = string.Empty;

  /// <summary>Creates the exception with a message and an inner exception.</summary>
  /// <param name="message">The message.</param>
  /// <param name="innerException">The inner exception.</param>
  public PerspectiveCursorMovedException(string message, Exception innerException) : base(message, innerException) =>
    PerspectiveName = string.Empty;

  /// <summary>The stream whose write landed nowhere.</summary>
  public Guid StreamId { get; }

  /// <summary>The perspective whose cursor moved on.</summary>
  public string PerspectiveName { get; }
}

// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Perspectives;

/// <summary>
/// Facts about the event a perspective's <c>Apply</c> is applying, read inside the <c>Apply</c> through
/// <see cref="Current"/> (#1878). Every fact comes from the event's own place in its stream, never from the row, so a
/// live apply, a rewind, a rebuild and a replay of the stream all reach the same answer.
/// </summary>
/// <remarks>
/// <para>
/// The runner never passes <c>Apply</c> a null model (a stream with no row gets an empty one), so
/// <c>current is null</c> cannot tell a stream's first event, and the analyzer reports it (WHIZ107). Row state is the
/// wrong signal anyway: a purge, an eviction, a rebuild or a replay changes it. Set first-seen values from
/// <see cref="IsFirstEventInStream"/>:
/// </para>
/// <code>
/// public OrderView Apply(OrderView current, OrderPlaced @event) =>
///   ApplyContext.Current.IsFirstEventInStream
///     ? current with { CreatedAt = @event.PlacedAt }
///     : current;
/// </code>
/// <para>
/// The generated runner sets the facts for the duration of each <c>Apply</c>, on the thread the <c>Apply</c> runs on
/// (an <c>Apply</c> is synchronous). Outside an <c>Apply</c> the context is empty and
/// <see cref="IsFirstEventInStream"/> is <see langword="false"/>. A unit test that calls an <c>Apply</c> directly sets
/// the facts it needs with <see cref="Enter(bool)"/>.
/// </para>
/// <para>
/// <see cref="BodyMarker"/> says the event is a marker (#2435): its own body was given up to a newer copy of its key, and
/// the event the <c>Apply</c> receives carries that newer copy's value at the older position. A superseding type is
/// latest-wins, so most perspectives need not look; one that counts events, or records when a value first appeared, does:
/// </para>
/// <code>
/// public EmbeddingStats Apply(EmbeddingStats current, DocumentEmbeddingUpdated @event) =>
///   ApplyContext.Current.BodyMarker is null
///     ? current with { Updates = current.Updates + 1 }
///     : current;
/// </code>
/// </remarks>
/// <docs>fundamentals/perspectives/perspectives-with-actions#no-row-contract</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/ApplyContextTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/FirstEventInStreamTests.cs</tests>
public readonly struct ApplyContext {
  [ThreadStatic]
  private static bool _isFirstEventInStream;

  [ThreadStatic]
  private static Messaging.EventBodyMarker? _bodyMarker;

  private ApplyContext(bool isFirstEventInStream, Messaging.EventBodyMarker? bodyMarker) {
    IsFirstEventInStream = isFirstEventInStream;
    BodyMarker = bodyMarker;
  }

  /// <summary>The facts for the <c>Apply</c> running on this thread; empty outside an <c>Apply</c>.</summary>
  /// <docs>fundamentals/perspectives/perspectives-with-actions#no-row-contract</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/ApplyContextTests.cs:OutsideAnApply_NoEventIsTheFirstInItsStreamAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/FirstEventInStreamTests.cs:TheEventThatOpensAStream_IsTheFirstEventInStreamAsync</tests>
  public static ApplyContext Current => new(_isFirstEventInStream, _bodyMarker);

  /// <summary>
  /// True when the event is the first in its stream. It is decided by the event's position in its stream, so every
  /// replay of the stream gives the same answer, whatever row the perspective holds at the time. A stream's first
  /// event is the one at its first position: version 1, or version 0 for a stream whose numbering began there, so a
  /// version-1 event of a stream that also holds a version 0 is not first. An event read from a store that does not
  /// record stream positions is never first.
  /// </summary>
  /// <docs>fundamentals/perspectives/perspectives-with-actions#no-row-contract</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/FirstEventInStreamTests.cs:ALaterEventOnAStreamWithNoRow_IsNotTheFirstEventInStreamAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/FirstEventInStreamTests.cs:ARewind_ReproducesTheFirstEventFactAsync</tests>
  public bool IsFirstEventInStream { get; }

  /// <summary>
  /// The marker context of the event being applied (#2435), or <see langword="null"/> for an event applied with its own
  /// body. Non-null when the stored event gave up its body to a newer copy of its key
  /// (<see cref="Lifecycle.SupersedeLayout.EnvelopeOnly"/>): the <c>Apply</c> then receives that newer copy's value, at
  /// the older event's position, and the marker names the copy it came from. It comes from how the event is stored, so a
  /// live apply sees none (an event is converted only after every perspective has applied it) and a rewind, a rebuild or
  /// a replay of the stream sees it for each converted event.
  /// </summary>
  /// <docs>fundamentals/events/body-locator#marker-replay</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/ApplyContextTests.cs:Enter_WithAMarker_MakesItCurrentUntilTheScopeIsDisposed_AndWithoutOneThereIsNoneAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/RebuildCreatedAtIntegrationTests.Markers.cs:ARebuild_AppliesAMarkerAsTheNewerValue_WithTheMarkerContext_AndGivesTheModelTheLiveRunGaveAsync</tests>
  public Messaging.EventBodyMarker? BodyMarker { get; }

  /// <summary>
  /// Sets the facts for one <c>Apply</c> on this thread until the returned scope is disposed, which restores the
  /// facts that were current before. The generated runner calls it around every <c>Apply</c>; a test calls it to
  /// drive an <c>Apply</c> directly.
  /// </summary>
  /// <param name="isFirstEventInStream">Whether the event being applied is the first in its stream.</param>
  /// <returns>The scope to dispose when the <c>Apply</c> returns.</returns>
  /// <docs>fundamentals/perspectives/perspectives-with-actions#no-row-contract</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/ApplyContextTests.cs:Enter_MakesTheFactCurrentUntilTheScopeIsDisposedAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/ApplyContextTests.cs:ANestedScope_RestoresTheEnclosingFactOnDisposeAsync</tests>
  public static Scope Enter(bool isFirstEventInStream) => Enter(isFirstEventInStream, null);

  /// <summary>
  /// Sets the facts for one <c>Apply</c> on this thread, with the event's marker context (#2435), until the returned
  /// scope is disposed, which restores the facts that were current before.
  /// </summary>
  /// <param name="isFirstEventInStream">Whether the event being applied is the first in its stream.</param>
  /// <param name="bodyMarker">The event's marker context, or <see langword="null"/> for an event applied with its own body.</param>
  /// <returns>The scope to dispose when the <c>Apply</c> returns.</returns>
  /// <docs>fundamentals/events/body-locator#marker-replay</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/ApplyContextTests.cs:Enter_WithAMarker_MakesItCurrentUntilTheScopeIsDisposed_AndWithoutOneThereIsNoneAsync</tests>
  public static Scope Enter(bool isFirstEventInStream, Messaging.EventBodyMarker? bodyMarker) {
    var previous = _isFirstEventInStream;
    var previousMarker = _bodyMarker;
    _isFirstEventInStream = isFirstEventInStream;
    _bodyMarker = bodyMarker;
    return new Scope(previous, previousMarker);
  }

  /// <summary>Restores, when disposed, the facts that were current before <see cref="Enter(bool)"/>.</summary>
  /// <docs>fundamentals/perspectives/perspectives-with-actions#no-row-contract</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/ApplyContextTests.cs:ANestedScope_RestoresTheEnclosingFactOnDisposeAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/ApplyContextTests.cs:ADefaultScope_DisposesToNotFirstAsync</tests>
  public readonly struct Scope : IDisposable {
    private readonly bool _previous;
    private readonly Messaging.EventBodyMarker? _previousMarker;

    internal Scope(bool previous, Messaging.EventBodyMarker? previousMarker) {
      _previous = previous;
      _previousMarker = previousMarker;
    }

    /// <summary>Restores the enclosing facts.</summary>
    /// <docs>fundamentals/perspectives/perspectives-with-actions#no-row-contract</docs>
    /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/ApplyContextTests.cs:Enter_MakesTheFactCurrentUntilTheScopeIsDisposedAsync</tests>
    public void Dispose() => _restore(_previous, _previousMarker);

    private static void _restore(bool isFirstEventInStream, Messaging.EventBodyMarker? bodyMarker) {
      _isFirstEventInStream = isFirstEventInStream;
      _bodyMarker = bodyMarker;
    }
  }
}

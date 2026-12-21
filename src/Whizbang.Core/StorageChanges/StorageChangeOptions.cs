// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable S1144, RCS1213, S2325, CS9113, RCS1163 // RED: stubs until the GREEN commit

using Microsoft.Extensions.Configuration;

namespace Whizbang.Core.StorageChanges;

/// <summary>
/// One watch for storage changes (#3241): which source, which containers, an optional path prefix, and which kinds of
/// change. Bound from <c>Whizbang:StorageChanges:Watches:&lt;name&gt;</c>. A change any watch matches is dispatched once,
/// however many watches match it.
/// </summary>
/// <docs>fundamentals/storage/storage-change-events#watching-for-changes</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeWatchTests.cs</tests>
public sealed class StorageChangeWatch {
  /// <summary>
  /// The source's <see cref="IStorageChangeSource.Name"/> (<c>Source</c>); <see langword="null"/> for the service's only
  /// source. Required when more than one source is registered.
  /// </summary>
  public string? Source { get; set; }

  /// <summary>The containers watched (<c>Containers:&lt;n&gt;</c>); empty for every container of the account.</summary>
  public IList<string> Containers { get; } = [];

  /// <summary>
  /// Only objects whose path starts with this (<c>PathPrefix</c>, compared exactly, case included); <see langword="null"/>
  /// or empty for every object. A container's own changes are not narrowed by it.
  /// </summary>
  public string? PathPrefix { get; set; }

  /// <summary>
  /// The kinds of change watched, and what the watch needs of its source (<c>Kinds</c>, for example
  /// <c>ObjectCreated, ObjectDeleted</c>, or with <c>Ordered</c> to require that the source keeps each object's changes in
  /// order). <see cref="StorageChangeCapabilities.None"/>, the default, watches every kind the source reports. Asking for
  /// what the source cannot report refuses the start.
  /// </summary>
  public StorageChangeCapabilities Kinds { get; set; }

  /// <summary>The kinds this watch dispatches from <paramref name="source"/>: those it asks for, or all the source reports.</summary>
  /// <param name="source">The watch's source.</param>
  /// <returns>The kinds.</returns>
  /// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeWatchTests.cs:KindsFrom_IsWhatTheWatchAsks_OrEveryKindTheSourceReportsAsync</tests>
  public StorageChangeCapabilities KindsFrom(IStorageChangeSource source) => throw new NotImplementedException();

  /// <summary>
  /// Whether <paramref name="change"/> is one this watch wants: of one of <paramref name="kinds"/>, in a watched container,
  /// under the prefix. A rename matches when either its new or its previous location does.
  /// </summary>
  /// <param name="change">The change.</param>
  /// <param name="kinds">The kinds the watch dispatches (<see cref="KindsFrom"/>).</param>
  /// <returns>Whether it matches.</returns>
  /// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeWatchTests.cs</tests>
  public bool Matches(StorageChange change, StorageChangeCapabilities kinds) => throw new NotImplementedException();
}

/// <summary>
/// Storage change events (#3241), bound from <c>Whizbang:StorageChanges</c>: the watches, and how the reader reads.
/// With no watch, nothing is read. Every watch is checked against its source when the host starts, and one that asks for
/// what its source cannot report stops the start (<see cref="Refusal"/>).
/// </summary>
/// <docs>fundamentals/storage/storage-change-events#configuration</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeOptionsTests.cs</tests>
public sealed class StorageChangeOptions {
  /// <summary>The configuration section.</summary>
  public const string SECTION = "Whizbang:StorageChanges";

  /// <summary>The watches, by name (<c>Whizbang:StorageChanges:Watches:&lt;name&gt;</c>).</summary>
  public IDictionary<string, StorageChangeWatch> Watches { get; } = new Dictionary<string, StorageChangeWatch>(StringComparer.OrdinalIgnoreCase);

  /// <summary>The most changes one read takes (<c>BatchSize</c>, default 100).</summary>
  public int BatchSize { get; set; } = 100;

  /// <summary>
  /// How long the reader waits after a read that found nothing before it reads again, and before an instance that does
  /// not hold a source's lock asks for it again (<c>PollInterval</c>, default 10 seconds). A push source is read again at
  /// once, since its read waits for a change itself.
  /// </summary>
  public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(10);

  /// <summary>
  /// How long a dispatched change's provider id is remembered, so a redelivery of it is not dispatched again
  /// (<c>DeduplicationWindow</c>, default 7 days). Longer than the longest a provider redelivers a change.
  /// </summary>
  public TimeSpan DeduplicationWindow { get; set; } = TimeSpan.FromDays(7);

  /// <summary>
  /// Why these options cannot run with <paramref name="sources"/>, or <see langword="null"/> when they can: a setting out
  /// of range; a watch that names no registered source, or names none when several are registered; a watch that asks
  /// for a capability its source does not declare, naming the provider, what is missing and the fix.
  /// </summary>
  /// <param name="sources">The registered sources.</param>
  /// <returns>The refusal, or <see langword="null"/>.</returns>
  /// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeOptionsTests.cs</tests>
  public string? Refusal(IReadOnlyCollection<IStorageChangeSource> sources) => throw new NotImplementedException();

  /// <summary>The source <paramref name="watch"/> reads, or <see langword="null"/> when it names none that is registered.</summary>
  /// <param name="watch">The watch.</param>
  /// <param name="sources">The registered sources.</param>
  /// <returns>The source.</returns>
  /// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeOptionsTests.cs:SourceFor_IsTheNamedSource_OrTheOnlyOneAsync</tests>
  public static IStorageChangeSource? SourceFor(StorageChangeWatch watch, IReadOnlyCollection<IStorageChangeSource> sources) =>
    throw new NotImplementedException();

  /// <summary>
  /// Binds every key of <c>Whizbang:StorageChanges</c> in <paramref name="configuration"/> into these options: a key that
  /// is present overrides what code set, one that is absent leaves it.
  /// </summary>
  /// <param name="configuration">The configuration (its root).</param>
  /// <exception cref="InvalidOperationException">A value cannot be read, naming the key.</exception>
  /// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeOptionsTests.cs</tests>
  public void Bind(IConfiguration configuration) => throw new NotImplementedException();
}

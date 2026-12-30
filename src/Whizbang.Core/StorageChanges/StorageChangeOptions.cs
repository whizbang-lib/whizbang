// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Whizbang.Core.StorageChanges;

/// <summary>How a watch receives a write its source tells apart (#3241): <see cref="StorageChangeWatch.Writes"/>.</summary>
/// <docs>fundamentals/storage/storage-change-events#watching-for-writes</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeOptionsTests.cs</tests>
public enum StorageWriteEvents {
  /// <summary>As what it was: <see cref="StorageObjectCreated"/> or <see cref="StorageObjectContentUpdated"/>.</summary>
  Specific = 0,

  /// <summary>As <see cref="StorageObjectWritten"/>, whichever it was.</summary>
  Written = 1,
}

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

  /// <summary>
  /// How a write arrives when the source tells a new object from an overwrite (<c>Writes</c>, default <c>Specific</c>): as
  /// <see cref="StorageObjectCreated"/> or <see cref="StorageObjectContentUpdated"/>, or, with <c>Written</c>, as
  /// <see cref="StorageObjectWritten"/> for both. A source that cannot tell them apart always reports
  /// <see cref="StorageObjectWritten"/>. A write is dispatched once, as one event, so two watches that can match the same
  /// write must agree; ones that do not refuse the start.
  /// </summary>
  public StorageWriteEvents Writes { get; set; }

  /// <summary><paramref name="change"/> as this watch receives it: a write as <see cref="Writes"/> says, any other change as it is.</summary>
  /// <param name="change">The change, one this watch matches.</param>
  /// <returns>The change to dispatch.</returns>
  /// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeWatchTests.cs:AsWatched_IsTheWriteAsTheWatchWantsIt_AndAnyOtherChangeAsItIsAsync</tests>
  public StorageChange AsWatched(StorageChange change) {
    ArgumentNullException.ThrowIfNull(change);
    return Writes == StorageWriteEvents.Written && (change.Capability & StorageChangeCapabilityNames.CLASSIFIED_WRITES) != 0
      ? change with { Kind = StorageChangeKind.ObjectWritten }
      : change;
  }

  /// <summary>Whether some object is in both this watch's containers and prefix and <paramref name="other"/>'s.</summary>
  /// <param name="other">The other watch.</param>
  /// <returns>Whether they overlap.</returns>
  internal bool Overlaps(StorageChangeWatch other) {
    if (Containers.Count > 0 && other.Containers.Count > 0 && !Containers.Any(c => other.Containers.Contains(c, StringComparer.Ordinal))) {
      return false;
    }
    var (mine, theirs) = (PathPrefix ?? "", other.PathPrefix ?? "");
    return mine.StartsWith(theirs, StringComparison.Ordinal) || theirs.StartsWith(mine, StringComparison.Ordinal);
  }

  /// <summary>
  /// The kinds this watch dispatches from <paramref name="source"/>: those it asks for, or all the source reports. One that
  /// asks for <see cref="StorageChangeCapabilities.ObjectWritten"/> takes the creates and the overwrites of a source that
  /// tells them apart.
  /// </summary>
  /// <param name="source">The watch's source.</param>
  /// <returns>The kinds.</returns>
  /// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeWatchTests.cs:KindsFrom_IsWhatTheWatchAsks_OrEveryKindTheSourceReportsAsync</tests>
  public StorageChangeCapabilities KindsFrom(IStorageChangeSource source) {
    ArgumentNullException.ThrowIfNull(source);
    var asked = StorageChangeCapabilityNames.Kinds(Kinds);
    if (asked == StorageChangeCapabilities.None) {
      return StorageChangeCapabilityNames.Kinds(source.Capabilities);
    }
    return asked.HasFlag(StorageChangeCapabilities.ObjectWritten) ? asked | (source.Capabilities & StorageChangeCapabilityNames.CLASSIFIED_WRITES) : asked;
  }

  /// <summary>
  /// Whether <paramref name="change"/> is one this watch wants: of one of <paramref name="kinds"/>, in a watched container,
  /// under the prefix. A rename matches when either its new or its previous location does.
  /// </summary>
  /// <param name="change">The change.</param>
  /// <param name="kinds">The kinds the watch dispatches (<see cref="KindsFrom"/>).</param>
  /// <returns>Whether it matches.</returns>
  /// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeWatchTests.cs</tests>
  public bool Matches(StorageChange change, StorageChangeCapabilities kinds) {
    ArgumentNullException.ThrowIfNull(change);
    if ((kinds & change.Capability) == 0) {
      return false;
    }
    return _watches(change.Location) || (change.PreviousLocation is { } previous && _watches(previous));
  }

  // Whether a location is in a watched container and, for an object, under the prefix.
  private bool _watches(StorageObjectLocation location) {
    if (Containers.Count > 0 && !Containers.Contains(location.Container, StringComparer.Ordinal)) {
      return false;
    }
    return location.IsContainer || string.IsNullOrEmpty(PathPrefix) || location.Path.StartsWith(PathPrefix, StringComparison.Ordinal);
  }
}

/// <summary>
/// Storage change events (#3241), bound from <c>Whizbang:StorageChanges</c>: the watches, and how the sources are read.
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
  /// How often a polled source, such as a change feed, is read (<c>PollInterval</c>, default 60 seconds): the interval of its
  /// schedule. A source that pushes its changes is not polled.
  /// </summary>
  public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(60);

  /// <summary>
  /// The most batches of <see cref="BatchSize"/> one poll reads before it leaves the rest to the next
  /// (<c>MaxBatchesPerPoll</c>, default 50): what bounds a poll that starts far behind. Whatever else its instance's outbox
  /// drain took together with the tick is published only after the poll, so keep it to what is read in seconds.
  /// </summary>
  public int MaxBatchesPerPoll { get; set; } = 50;

  /// <summary>
  /// How long the runs of a polled source's schedule are kept in the run history (<c>PollRunRetention</c>, default 60 days).
  /// </summary>
  public TimeSpan PollRunRetention { get; set; } = TimeSpan.FromDays(60);

  /// <summary>
  /// How long an instance waits after a failed receive from a source that pushes its changes before it receives again
  /// (<c>ReceiveRetryDelay</c>, default 10 seconds).
  /// </summary>
  public TimeSpan ReceiveRetryDelay { get; set; } = TimeSpan.FromSeconds(10);

  /// <summary>
  /// How long a dispatched change's provider id is remembered, so a redelivery of it is not dispatched again
  /// (<c>DeduplicationWindow</c>, default 7 days). Longer than the longest a provider redelivers a change.
  /// </summary>
  public TimeSpan DeduplicationWindow { get; set; } = TimeSpan.FromDays(7);

  /// <summary>
  /// Why these options cannot run with <paramref name="sources"/>, or <see langword="null"/> when they can: a setting out
  /// of range; a watch that names no registered source, or names none when several are registered; a watch that asks
  /// for a capability its source cannot serve, naming the provider, what is missing and the fix; two watches that can match
  /// one write and want it as different events.
  /// </summary>
  /// <param name="sources">The registered sources.</param>
  /// <param name="inactive">Why each provider that selected no source has none, quoted when a watch has no source.</param>
  /// <returns>The refusal, or <see langword="null"/>.</returns>
  /// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeOptionsTests.cs</tests>
  public string? Refusal(IReadOnlyCollection<IStorageChangeSource> sources, IReadOnlyCollection<string>? inactive = null) {
    ArgumentNullException.ThrowIfNull(sources);
    if (_settingsRefusal() is { } setting) {
      return setting;
    }
    foreach (var (name, watch) in Watches) {
      if (_refusal(name, watch, sources, inactive ?? []) is { } refusal) {
        return refusal;
      }
    }
    return _writesRefusal(sources);
  }

  // The first setting that is out of range, or null.
  private string? _settingsRefusal() {
    foreach (var (key, count) in ((string, int)[])[(nameof(BatchSize), BatchSize), (nameof(MaxBatchesPerPoll), MaxBatchesPerPoll)]) {
      if (count <= 0) {
        return _notPositive(key, count.ToString(CultureInfo.InvariantCulture), COUNT);
      }
    }
    foreach (var (key, span) in ((string, TimeSpan)[])[
        (nameof(PollInterval), PollInterval), (nameof(PollRunRetention), PollRunRetention), (nameof(ReceiveRetryDelay), ReceiveRetryDelay),
        (nameof(DeduplicationWindow), DeduplicationWindow)]) {
      if (span <= TimeSpan.Zero) {
        return _notPositive(key, span.ToString("c", CultureInfo.InvariantCulture), TIME_SPAN);
      }
    }
    return null;
  }

  // Why two watches cannot run together, or null: a write is dispatched once, as one event, so two that can match the same
  // write must want the same one. Every watch has its source by now.
  private string? _writesRefusal(IReadOnlyCollection<IStorageChangeSource> sources) {
    var writes = Watches
      .Select(w => (w.Key, Watch: w.Value, Source: SourceFor(w.Value, sources)!))
      .Select(static w => (w.Key, w.Watch, w.Source, Kinds: w.Watch.KindsFrom(w.Source) & w.Source.Capabilities & StorageChangeCapabilityNames.CLASSIFIED_WRITES))
      .ToList();
    foreach (var (first, i) in writes.Select(static (w, i) => (w, i))) {
      var (conflictingKey, _, _, _) = writes.Skip(i + 1).FirstOrDefault(second => ReferenceEquals(second.Source, first.Source)
        && (second.Kinds & first.Kinds) != 0 && second.Watch.Writes != first.Watch.Writes && first.Watch.Overlaps(second.Watch));
      if (conflictingKey is not null) {
        return $"{_keyOf(first.Key)} and {_keyOf(conflictingKey)} both match some of the same writes of the storage change source "
          + $"'{first.Source.Name}', and one wants them as {nameof(StorageObjectWritten)} while the other wants {nameof(StorageObjectCreated)} or "
          + $"{nameof(StorageObjectContentUpdated)}. A write is dispatched once, as one event: give both watches the same "
          + $"{nameof(StorageChangeWatch.Writes)} setting, or containers and prefixes that do not overlap.";
      }
    }
    return null;
  }

  private static string _keyOf(string watch) => $"{SECTION}:{nameof(Watches)}:{watch}";

  // Why one watch cannot run with the registered sources, or null.
  private static string? _refusal(
      string name, StorageChangeWatch watch, IReadOnlyCollection<IStorageChangeSource> sources, IReadOnlyCollection<string> inactive) {
    var key = _keyOf(name);
    if (sources.Count == 0) {
      return $"{key} watches for storage changes, and no storage change source is registered. Reference a storage provider that "
        + "reports changes (Whizbang.Storage.AzureBlob, with an account under Whizbang:Storage:AzureBlob), or register an "
        + $"{nameof(IStorageChangeSource)}." + (inactive.Count == 0 ? "" : $" Not active: {string.Join("; ", inactive)}.");
    }
    var registered = string.Join(", ", sources.Select(static s => s.Name));
    if (SourceFor(watch, sources) is not { } source) {
      return watch.Source is null
        ? $"{key} names no {nameof(StorageChangeWatch.Source)}, and {sources.Count} storage change sources are registered ({registered}). "
          + $"Set {key}:{nameof(StorageChangeWatch.Source)} to one of them."
        : $"{key}:{nameof(StorageChangeWatch.Source)} is '{watch.Source}', and no storage change source of that name is registered "
          + $"(registered: {registered}).";
    }
    var asked = StorageChangeCapabilityNames.Kinds(watch.Kinds);
    if (watch.Writes == StorageWriteEvents.Written && asked != StorageChangeCapabilities.None && !asked.HasFlag(StorageChangeCapabilities.ObjectWritten)) {
      return $"{key}:{nameof(StorageChangeWatch.Writes)} is {nameof(StorageWriteEvents.Written)}, and the watch's {nameof(StorageChangeWatch.Kinds)} do not "
        + $"include {nameof(StorageChangeCapabilities.ObjectWritten)}, so it asks for no {nameof(StorageObjectWritten)}. Add "
        + $"{nameof(StorageChangeCapabilities.ObjectWritten)} to its {nameof(StorageChangeWatch.Kinds)}, or remove {nameof(StorageChangeWatch.Writes)}.";
    }
    var missing = watch.Kinds & ~StorageChangeCapabilityNames.Served(source.Capabilities);
    return missing == StorageChangeCapabilities.None
      ? null
      : $"{key} asks for {StorageChangeCapabilityNames.Describe(missing)}, which the storage change source '{source.Name}' (provider "
        + $"{source.Provider}, account {source.Account}) cannot report. {source.DescribeFix(missing)}";
  }

  /// <summary>The source <paramref name="watch"/> reads, or <see langword="null"/> when it names none that is registered.</summary>
  /// <param name="watch">The watch.</param>
  /// <param name="sources">The registered sources.</param>
  /// <returns>The source.</returns>
  /// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeOptionsTests.cs:SourceFor_IsTheNamedSource_OrTheOnlyOneAsync</tests>
  public static IStorageChangeSource? SourceFor(StorageChangeWatch watch, IReadOnlyCollection<IStorageChangeSource> sources) {
    ArgumentNullException.ThrowIfNull(watch);
    ArgumentNullException.ThrowIfNull(sources);
    if (watch.Source is null) {
      return sources.Count == 1 ? sources.First() : null;
    }
    return sources.FirstOrDefault(s => string.Equals(s.Name, watch.Source, StringComparison.Ordinal));
  }

  /// <summary>
  /// Binds every key of <c>Whizbang:StorageChanges</c> in <paramref name="configuration"/> into these options: a key that
  /// is present overrides what code set, one that is absent leaves it.
  /// </summary>
  /// <param name="configuration">The configuration (its root).</param>
  /// <exception cref="InvalidOperationException">A value cannot be read, naming the key.</exception>
  /// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeOptionsTests.cs</tests>
  public void Bind(IConfiguration configuration) {
    ArgumentNullException.ThrowIfNull(configuration);
    var section = configuration.GetSection(SECTION);
    BatchSize = _count(section, nameof(BatchSize), BatchSize);
    MaxBatchesPerPoll = _count(section, nameof(MaxBatchesPerPoll), MaxBatchesPerPoll);
    PollInterval = _timeSpan(section, nameof(PollInterval), PollInterval);
    PollRunRetention = _timeSpan(section, nameof(PollRunRetention), PollRunRetention);
    ReceiveRetryDelay = _timeSpan(section, nameof(ReceiveRetryDelay), ReceiveRetryDelay);
    DeduplicationWindow = _timeSpan(section, nameof(DeduplicationWindow), DeduplicationWindow);
    foreach (var child in section.GetSection(nameof(Watches)).GetChildren()) {
      if (!Watches.TryGetValue(child.Key, out var watch)) {
        watch = new StorageChangeWatch();
        Watches[child.Key] = watch;
      }
      _bindWatch(child, watch);
    }
  }

  // One watch's keys over what code set: a key present replaces the value, a key absent leaves it.
  private static void _bindWatch(IConfigurationSection section, StorageChangeWatch watch) {
    if (section[nameof(StorageChangeWatch.Source)] is { Length: > 0 } source) {
      watch.Source = source;
    }
    var containers = section.GetSection(nameof(StorageChangeWatch.Containers)).GetChildren()
      .Select(static c => c.Value).OfType<string>().Where(static c => c.Length > 0).ToList();
    if (containers.Count > 0) {
      watch.Containers.Clear();
      foreach (var container in containers) {
        watch.Containers.Add(container);
      }
    }
    if (section[nameof(StorageChangeWatch.PathPrefix)] is { Length: > 0 } prefix) {
      watch.PathPrefix = prefix;
    }
    if (section[nameof(StorageChangeWatch.Kinds)] is { Length: > 0 } kinds) {
      watch.Kinds = StorageChangeCapabilityNames.TryParse(kinds, out var read)
        ? read
        : throw new InvalidOperationException(
          $"{section.Path}:{nameof(StorageChangeWatch.Kinds)} is '{kinds}'; it is a comma-separated list of {StorageChangeCapabilityNames.AcceptedNames}.");
    }
    if (section[nameof(StorageChangeWatch.Writes)] is { Length: > 0 } writes) {
      watch.Writes = _writeEvents(section, writes);
    }
  }

  // By name, in any case; a number is not a name.
  private static StorageWriteEvents _writeEvents(IConfigurationSection section, string text) {
    if (string.Equals(text, nameof(StorageWriteEvents.Written), StringComparison.OrdinalIgnoreCase)) {
      return StorageWriteEvents.Written;
    }
    return string.Equals(text, nameof(StorageWriteEvents.Specific), StringComparison.OrdinalIgnoreCase)
      ? StorageWriteEvents.Specific
      : throw new InvalidOperationException(
        $"{section.Path}:{nameof(StorageChangeWatch.Writes)} is '{text}'; it is {nameof(StorageWriteEvents.Specific)} or {nameof(StorageWriteEvents.Written)}.");
  }

  private const string COUNT = "count";
  private const string TIME_SPAN = "time span";

  private static int _count(IConfigurationSection section, string key, int current) {
    if (section[key] is not { Length: > 0 } text) {
      return current;
    }
    return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0
      ? value
      : throw new InvalidOperationException(_notPositive(key, text, COUNT));
  }

  private static TimeSpan _timeSpan(IConfigurationSection section, string key, TimeSpan current) {
    if (section[key] is not { Length: > 0 } text) {
      return current;
    }
    return TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var value) && value > TimeSpan.Zero
      ? value
      : throw new InvalidOperationException(_notPositive(key, text, TIME_SPAN));
  }

  private static string _notPositive(string key, string value, string what) => $"{SECTION}:{key} is '{value}', which is not a positive {what}.";
}

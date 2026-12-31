// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Tests.SourceGuards;

namespace Whizbang.Core.Tests.Observability;

/// <summary>
/// #3372: every place that builds an envelope from one that was stored, received or copied names every member it copies, so
/// a member it doesn't know is dropped without a word. The version a payload was written as must not be: years later it
/// decides how the payload is read. Each such place copies it, or is listed here as making a new message, whose version is
/// said when it is serialized.
/// </summary>
/// <docs>fundamentals/events/message-contract-versions</docs>
public partial class EnvelopeContractGuardTests {
  // How many envelopes a file makes that have nothing to copy it from, and why.
  private static readonly Dictionary<string, (int Count, string Why)> _newMessages = new(StringComparer.Ordinal) {
    ["src/Whizbang.Core/Addressing/AddressedDeliveryHandshake.cs"] = (1, "a new control message"),
    ["src/Whizbang.Core/Addressing/AddressedDeliveryWorker.cs"] = (1, "hands a control payload to the serializer to read; the envelope goes no further"),
    ["src/Whizbang.Core/DataProtection/SubjectErasureNotice.cs"] = (1, "a new control message, one number written by hand"),
    ["src/Whizbang.Core/Dispatcher.cs"] = (8, "new messages, serialized later"),
    ["src/Whizbang.Core/Messaging/CompositeInboxFanout.cs"] = (1, "hands a child's payload to the serializer to read; the envelope goes no further"),
    ["src/Whizbang.Core/Messaging/InMemoryEventStore.cs"] = (1, "a bare message appended"),
    ["src/Whizbang.Core/Messaging/IntegrityWire.cs"] = (1, "a new control message"),
    ["src/Whizbang.Core/Messaging/RedeliveryPump.cs"] = (2, "new messages of the integrity traffic"),
    ["src/Whizbang.Core/Messaging/SecurityContextEventStoreDecorator.cs"] = (1, "a bare message appended"),
    ["src/Whizbang.Core/Messaging/SyncTrackingEventStoreDecorator.cs"] = (1, "a bare message appended"),
    ["src/Whizbang.Core/OperatingMode/Fleet/OperatingModeControlTopicTransport.cs"] = (2, "a new control message, and one handed to the serializer to read"),
    ["src/Whizbang.Core/SystemEvents/AuditingEventStoreDecorator.cs"] = (1, "a new audit record, serialized below"),
    ["src/Whizbang.Core/SystemEvents/SystemEventEmitter.cs"] = (1, "a new system event"),
    ["src/Whizbang.Core/Transports/DispatcherTransportBridge.cs"] = (1, "a new message"),
    ["src/Whizbang.Core/Transports/TransportManager.cs"] = (1, "a new message"),
    ["src/Whizbang.Core/Workers/CoalesceShipWorker.cs"] = (1, "a new composite"),
    ["src/Whizbang.Core/Workers/PerspectiveWorker.cs"] = (1, "a fan-out, a new payload made of an event"),
    ["src/Whizbang.Data.Dapper.Postgres/DapperPostgresEventStore.cs"] = (1, "a bare message appended"),
    ["src/Whizbang.Data.Dapper.Sqlite/DapperSqliteEventStore.cs"] = (2, "a store for tests that keeps no type name either"),
    ["src/Whizbang.Data.EFCore.Postgres/EFCoreDirectAppendRowBuilder.cs"] = (1, "a bare message appended"),
    ["src/Whizbang.Data.Postgres/Collective/CollectiveReplayApplier.cs"] = (2, "new payloads made of an event, folded and never stored"),
    ["src/Whizbang.Data.Postgres/Collective/CollectiveReplayApplier.Redecision.cs"] = (1, "a new payload made of an event, folded and never stored"),
  };

  [GeneratedRegex(@"new MessageEnvelope<[^;(){]*>\s*(\([^)]*\))?\s*\{|MessageEnvelope<[^;(){=]*>\s+\w+(<\w+>)?\([^;{]*\)\s*(where [^=]*)?=>\s*new\(\)\s*\{",
    RegexOptions.None, matchTimeoutMilliseconds: 20000)]
  private static partial Regex _made();

  [Test]
  public async Task EveryEnvelopeMadeOfAnother_CarriesTheVersionItsPayloadWasWrittenAsAsync() {
    var silent = SourceTree.Repository.Read("src", "*.cs", static path => !path.Contains("/.whizbang/", StringComparison.Ordinal)
        && !path.Contains("/Templates/", StringComparison.Ordinal) && !path.StartsWith("src/Whizbang.Testing/", StringComparison.Ordinal))
      .Select(static file => (file.Path, Count: _made().Matches(file.Text).Count(match => !_namesIt(file.Text, match))))
      .Where(static file => file.Count > 0).ToDictionary(static file => file.Path, static file => file.Count, StringComparer.Ordinal);

    await Assert.That(silent.Count).IsGreaterThan(10).Because("a scan that finds nothing proves nothing");
    await Assert.That(silent.Where(static file => _newMessages.GetValueOrDefault(file.Key).Count != file.Value).Select(static file => $"{file.Key}: {file.Value}").ToArray())
      .IsEmpty().Because("each copies Contract from the envelope or metadata it is made of, or is listed above with what new message it makes");
    await Assert.That(_newMessages.Keys.Where(path => !silent.ContainsKey(path)).ToArray()).IsEmpty().Because("the list names only what is there");
  }

  // Whether the initializer that starts at the match, up to its own closing brace, sets the member.
  private static bool _namesIt(string text, Match match) {
    var lineStart = text.LastIndexOf('\n', match.Index) + 1;
    if (text[lineStart..match.Index].TrimStart().StartsWith("//", StringComparison.Ordinal)) {
      return true;
    }
    var depth = 1;
    var end = match.Index + match.Length;
    for (; depth > 0 && end < text.Length; end++) {
      depth += text[end] switch { '{' => 1, '}' => -1, _ => 0 };
    }
    return text.AsSpan(match.Index, end - match.Index).Contains("Contract =", StringComparison.Ordinal);
  }
}

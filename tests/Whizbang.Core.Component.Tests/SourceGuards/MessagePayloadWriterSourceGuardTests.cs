// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Core.Tests.SourceGuards;

/// <summary>
/// #3375: a renamed member is written under its old names too, or a service that is a version behind finds nothing. That happens
/// only inside the scope a payload is written in, so every place that writes JSON is listed here, as one that writes messages and
/// enters that scope, or with what it writes instead. A new one fails until it is listed.
/// </summary>
/// <docs>fundamentals/events/message-contract-versions</docs>
[Category("Core")]
public partial class MessagePayloadWriterSourceGuardTests {
  private static readonly string[] _payloadWriters = [
    "src/Whizbang.Core/Dispatcher.cs",
    "src/Whizbang.Core/Messaging/EnvelopeSerializer.cs",
    "src/Whizbang.Core/Minting/CompositeBatches.cs",
    "src/Whizbang.Core/Serialization/WireEnvelopeSerializer.cs",
    "src/Whizbang.Core/Transports/JsonMessageSerializer.cs",
    "src/Whizbang.Data.Dapper.Postgres/EventEnvelopeJsonbAdapter.cs",
    "src/Whizbang.Data.Dapper.Sqlite/DapperSqliteEventStore.cs",
    "src/Whizbang.Data.EFCore.Postgres/EFCoreDirectAppendRowBuilder.cs",
    "src/Whizbang.Data.EFCore.Postgres/EFCoreEventStore.cs",
  ];

  private static readonly Dictionary<string, string[]> _others = new(StringComparer.Ordinal) {
    ["a payload that was written before, as the JSON it is"] = [
      "src/Whizbang.Core/Messaging/InboxMessageData.cs",
      "src/Whizbang.Core/Messaging/OutboxMessageData.cs",
      "src/Whizbang.Core/Workers/TransportConsumerWorker.cs",
      "src/Whizbang.Data.Dapper.Postgres/DapperWorkCoordinator.cs",
      "src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs",
      "src/Whizbang.Testing/MultiService/InMemoryWireTransport.cs",
    ],
    ["the library's own messages and records, which have no renamed member"] = [
      "src/Whizbang.Central/PostgresCentralDirectory.cs",
      "src/Whizbang.Core/Archival/ArchiveChunk.cs",
      "src/Whizbang.Core/Archival/PrefixTruncateSchedule.cs",
      "src/Whizbang.Core/DataProtection/ScheduledSubjectErasure.cs",
      "src/Whizbang.Core/Messaging/IntegrityDeferringReceptor.cs",
      "src/Whizbang.Core/Messaging/RedeliveryPump.cs",
      "src/Whizbang.Core/MultiStream/MultiStreamJson.cs",
      "src/Whizbang.Core/Observability/MessageHop.cs",
      "src/Whizbang.Core/Offloads/BodyOffloadPostSerializeHook.cs",
      "src/Whizbang.Core/Offloads/MessageBodyCipherDescriptorCodec.cs",
      "src/Whizbang.Data.EFCore.Postgres/IntegritySweepScheduler.cs",
      "src/Whizbang.Testing/Observability/TraceTree.cs",
    ],
    ["one value, within a document somebody else writes"] = [
      "src/Whizbang.Core/AutoPopulate/AutoPopulateProcessor.cs",
      "src/Whizbang.Core/DataProtection/ProtectedDocuments.cs",
      "src/Whizbang.Core/DataProtection/ProtectedFieldConverter.cs",
      "src/Whizbang.Core/DataProtection/ProtectedIndex.cs",
      "src/Whizbang.Core/Perspectives/DictionaryMemberForm.cs",
      "src/Whizbang.Core/Perspectives/WhizbangIdDocumentForm.cs",
      "src/Whizbang.Core/Serialization/StoredVectorConverters.cs",
    ],
    ["a read model, an audit record, a tag or an answer, which only ever have the names of today"] = [
      "src/Whizbang.Core/Perspectives/PerspectiveRunnerBase.cs",
      "src/Whizbang.Core/SystemEvents/AuditJsonSerializer.cs",
      "src/Whizbang.Core/Tags/TagPayloadWriter.cs",
      "src/Whizbang.Data.Dapper.Custom/DapperRequestResponseStoreBase.cs",
      "src/Whizbang.Data.Dapper.Postgres/Collective/DapperCollectiveSpecCompiler.cs",
      "src/Whizbang.Data.Dapper.Postgres/DapperPostgresPerspectiveStore.cs",
      "src/Whizbang.Data.EFCore.Postgres/BaseUpsertStrategy.cs",
      "src/Whizbang.Data.EFCore.Postgres/Collective/CollectiveSettersRewriter.cs",
      "src/Whizbang.Data.EFCore.Postgres/Configuration/InfrastructureDocumentSerialization.cs",
      "src/Whizbang.Data.EFCore.Postgres/EFCorePostgresKeyedPerspectiveStore.cs",
      "src/Whizbang.Data.EFCore.Postgres/Perspectives/PerspectiveDocumentSerialization.cs",
    ],
  };

  [GeneratedRegex(@"^(?!\s*//).*JsonSerializer\.Serialize(ToUtf8Bytes|ToElement|ToDocument|ToNode)?\(", RegexOptions.Multiline)]
  private static partial Regex _writesJson();

  [GeneratedRegex(@"\.(EnterForWrite|ForPayload)\(")]
  private static partial Regex _entersThePayloadScope();

  [GeneratedRegex(@"\.AcquireForWriteAsync\(")]
  private static partial Regex _resolvesKeysToWrite();

  private static IReadOnlyList<SourceFile> _sources() => SourceTree.Repository.Read("src", "*.cs",
    static path => !path.Contains("Generators", StringComparison.Ordinal) && !path.Contains("/.whizbang/", StringComparison.Ordinal));

  [Test]
  public async Task EveryPlaceThatWritesJson_IsListed_WithWhatItWritesAsync() {
    var writing = _sources().Where(static f => _writesJson().IsMatch(f.Text)).Select(static f => f.Path);

    await Assert.That(string.Join('\n', writing.Order(StringComparer.Ordinal)))
      .IsEqualTo(string.Join('\n', _payloadWriters.Concat(_others.Values.SelectMany(static files => files)).Order(StringComparer.Ordinal)))
      .Because("one that writes a message's payload has to enter the payload scope, and any other is listed with what it writes");
  }

  [Test]
  public async Task EveryWriterOfMessages_EntersThePayloadScopeAsync() {
    var byPath = _sources().ToDictionary(static f => f.Path, static f => f.Text, StringComparer.Ordinal);

    await Assert.That(_payloadWriters.Where(path => !_entersThePayloadScope().IsMatch(byPath[path]))).IsEmpty();
    // Keys resolved for a write are entered for one: entered as for a read, the old names would be left out.
    var resolving = byPath.Where(static f => !f.Key.EndsWith("/ProtectedPayloadLeases.cs", StringComparison.Ordinal) && _resolvesKeysToWrite().IsMatch(f.Value)).ToList();
    await Assert.That(resolving.Count).IsGreaterThanOrEqualTo(2);
    await Assert.That(resolving.Where(static f => _resolvesKeysToWrite().Count(f.Value) > _entersThePayloadScope().Count(f.Value)).Select(static f => f.Key)).IsEmpty();
  }

  /// <summary>Whether old names are written is known to the thread that writes. An await in the scope could end it on another.</summary>
  [Test]
  public async Task NothingIsAwaited_WhileAPayloadIsWrittenAsync() {
    var scopes = _payloadWriters.SelectMany(path => {
      var text = SourceTree.Repository.Read("src", "*.cs", p => p == path).Single().Text;
      return _entersThePayloadScope().Matches(text).Select(match => (Path: path, Body: _blockAfter(text, match.Index)));
    }).ToList();

    await Assert.That(scopes.Count).IsGreaterThanOrEqualTo(_payloadWriters.Length);
    await Assert.That(scopes.Where(static s => s.Body.Contains("await ", StringComparison.Ordinal)).Select(static s => s.Path)).IsEmpty();
  }

  private static string _blockAfter(string text, int index) {
    var start = text.IndexOf('{', index);
    var depth = 0;
    for (var i = start; i < text.Length; i++) {
      depth += text[i] switch { '{' => 1, '}' => -1, _ => 0 };
      if (depth == 0) {
        return text[start..i];
      }
    }
    throw new InvalidOperationException("The scope has no end.");
  }
}

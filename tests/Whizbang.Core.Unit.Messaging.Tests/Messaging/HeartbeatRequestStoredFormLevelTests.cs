// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// #2323: every heartbeat says which stored forms its instance reads (<c>stored_form_level</c> in the registry row's
/// metadata), so the trim gate opens only once every live instance reads trimmed rows. The drivers write
/// <see cref="HeartbeatRequest.MetadataJson(long)"/>, so no caller can leave the marker out.
/// </summary>
/// <docs>data/event-store#trim-gate</docs>
/// <docs>data/event-store#packing-gate</docs>
public class HeartbeatRequestStoredFormLevelTests {
  private static readonly Guid _instance = Guid.Parse("01900000-0000-7000-8000-000000002323");

  [Test]
  public async Task MetadataJson_WithoutMetadata_IsTheMarkerAloneAsync() {
    var request = new HeartbeatRequest(_instance, "svc", "host", 1);

    using var json = JsonDocument.Parse(request.MetadataJson());

    await Assert.That(json.RootElement.EnumerateObject().Select(p => p.Name))
      .IsEquivalentTo([HeartbeatRequest.STORED_FORM_LEVEL_KEY, HeartbeatRequest.PARTITION_OWNERSHIP_LEVEL_KEY,
        HeartbeatRequest.STRONG_ID_DOCUMENT_LEVEL_KEY, HeartbeatRequest.SHARED_VECTOR_FIELDS_OBSERVED_KEY,
        HeartbeatRequest.READ_CONTRACT_LEVEL_KEY, HeartbeatRequest.STREAM_ORDER_LEVEL_KEY, HeartbeatRequest.PERSPECTIVE_LIVES_LEVEL_KEY,
        HeartbeatRequest.COLLECTIVE_STAMPING_LEVEL_KEY, HeartbeatRequest.INTEGRITY_LEVEL_KEY]);
    await Assert.That(json.RootElement.GetProperty(HeartbeatRequest.STORED_FORM_LEVEL_KEY).GetInt32())
      .IsEqualTo(HeartbeatRequest.STORED_FORM_LEVEL);
  }

  [Test]
  public async Task MetadataJson_KeepsTheCallersKeys_AndTheMarkerIsAlwaysThisBuildsAsync() {
    using var given = JsonDocument.Parse("""{"zone":"a","stored_form_level":0}""");
    var request = new HeartbeatRequest(_instance, "svc", "host", 1, Metadata: given.RootElement);

    using var json = JsonDocument.Parse(request.MetadataJson());

    await Assert.That(json.RootElement.GetProperty("zone").GetString()).IsEqualTo("a");
    await Assert.That(json.RootElement.GetProperty(HeartbeatRequest.STORED_FORM_LEVEL_KEY).GetInt32())
      .IsEqualTo(HeartbeatRequest.STORED_FORM_LEVEL).Because("the marker says what this build reads; a caller cannot lower it");
    await Assert.That(json.RootElement.EnumerateObject().Count()).IsEqualTo(10).Because("each marker is written once");
  }

  [Test]
  public async Task MetadataJson_MetadataThatIsNotAnObject_IsReplacedByTheMarkerAsync() {
    using var given = JsonDocument.Parse("[1,2]");
    var request = new HeartbeatRequest(_instance, "svc", "host", 1, Metadata: given.RootElement);

    using var json = JsonDocument.Parse(request.MetadataJson());

    await Assert.That(json.RootElement.GetProperty(HeartbeatRequest.STORED_FORM_LEVEL_KEY).GetInt32())
      .IsEqualTo(HeartbeatRequest.STORED_FORM_LEVEL).Because("the registry row's metadata is an object; the marker must be in it");
  }

  [Test]
  public async Task StoredFormLevel_IsTwo_AndFrozen_AtTheLevelThatReadsPackedVectorsAsync() {
    using var json = JsonDocument.Parse(new HeartbeatRequest(_instance, "svc", "host", 1).MetadataJson());

    await Assert.That(json.RootElement.GetProperty("stored_form_level").GetInt32()).IsEqualTo(2)
      .Because("migration 537's trim gate opens for level 1 or higher (#2323) and migrations 720 and 750 for level 2 or "
        + "higher (#2625), under this key; it is frozen there, and a later stored form announces itself under a marker of its own");
  }

  /// <summary>
  /// #2518: strong ids gate on their own marker, not on <c>stored_form_level</c>, so the strong-id switch neither waits for
  /// nor opens with an unrelated feature's stored form.
  /// </summary>
  [Test]
  public async Task StrongIdDocumentLevel_IsOne_TheLevelThatReadsStrongIdsAsUuidStringsAsync() {
    using var given = JsonDocument.Parse("""{"strong_id_document_level":0}""");
    using var json = JsonDocument.Parse(new HeartbeatRequest(_instance, "svc", "host", 1, Metadata: given.RootElement).MetadataJson());

    await Assert.That(json.RootElement.GetProperty("strong_id_document_level").GetInt32()).IsEqualTo(1)
      .Because("migration 562's strong-id gate opens only once every live instance says level 1 or higher under this key; "
        + "a caller cannot lower it");
    await Assert.That(json.RootElement.EnumerateObject().Count(p => p.Name == HeartbeatRequest.STRONG_ID_DOCUMENT_LEVEL_KEY)).IsEqualTo(1);
  }

  /// <summary>
  /// #2518: the heartbeat says the process writes strongly-typed ids as UUID strings only once it does, so the
  /// stored-form rewrite waits for every live instance to have switched.
  /// </summary>
  [Test]
  public async Task MetadataJson_SaysItWritesUuidStrings_OnlyOnceItDoesAsync() {
    var request = new HeartbeatRequest(_instance, "svc", "host", 1,
      JsonElement.Parse("""{"strong_id_document_form":"uuid-string","zone":"a"}"""));

    using var before = JsonDocument.Parse(request.MetadataJson(0, writesUuidStrings: false));
    using var after = JsonDocument.Parse(request.MetadataJson(0, writesUuidStrings: true));

    await Assert.That(before.RootElement.TryGetProperty(HeartbeatRequest.STRONG_ID_DOCUMENT_FORM_KEY, out _)).IsFalse()
      .Because("a caller cannot claim the form; only the process's own switch says it");
    await Assert.That(before.RootElement.GetProperty("zone").GetString()).IsEqualTo("a");
    await Assert.That(after.RootElement.GetProperty("strong_id_document_form").GetString()).IsEqualTo("uuid-string")
      .Because("migration 562's rewrite readiness reads this key and value");
    await Assert.That(after.RootElement.EnumerateObject().Select(p => p.Name).Order().ToList()).IsEquivalentTo([
      HeartbeatRequest.PARTITION_OWNERSHIP_LEVEL_KEY, HeartbeatRequest.SHARED_VECTOR_FIELDS_OBSERVED_KEY,
      HeartbeatRequest.STORED_FORM_LEVEL_KEY, HeartbeatRequest.STRONG_ID_DOCUMENT_FORM_KEY,
      HeartbeatRequest.STRONG_ID_DOCUMENT_LEVEL_KEY, HeartbeatRequest.READ_CONTRACT_LEVEL_KEY,
      HeartbeatRequest.STREAM_ORDER_LEVEL_KEY, HeartbeatRequest.PERSPECTIVE_LIVES_LEVEL_KEY,
      HeartbeatRequest.COLLECTIVE_STAMPING_LEVEL_KEY, HeartbeatRequest.INTEGRITY_LEVEL_KEY, "zone"])
      .Because("each marker is written once, beside the caller's keys");
  }

  [Test]
  public async Task PartitionOwnershipLevel_IsOne_TheLevelThatSupportsOwnershipByMapAsync() {
    using var given = JsonDocument.Parse("""{"partition_ownership_level":0}""");
    using var json = JsonDocument.Parse(new HeartbeatRequest(_instance, "svc", "host", 1, Metadata: given.RootElement).MetadataJson());

    await Assert.That(json.RootElement.GetProperty("partition_ownership_level").GetInt32()).IsEqualTo(1)
      .Because("migration 565's switch turns ownership by map on only once every live instance says level 1 or higher under this key (#2555)");
    await Assert.That(json.RootElement.EnumerateObject().Count(p => p.Name == HeartbeatRequest.PARTITION_OWNERSHIP_LEVEL_KEY)).IsEqualTo(1);
  }

  [Test]
  public async Task ReadContractLevel_IsOne_TheLevelThatReadsReadContractsAsync() {
    using var given = JsonDocument.Parse("""{"read_contract_level":0}""");
    using var json = JsonDocument.Parse(new HeartbeatRequest(_instance, "svc", "host", 1, Metadata: given.RootElement).MetadataJson());

    await Assert.That(json.RootElement.GetProperty("read_contract_level").GetInt32()).IsEqualTo(1)
      .Because("migration 898 closes the read contract window only once every live instance says level 1 or higher under this key (#2773)");
    await Assert.That(json.RootElement.EnumerateObject().Count(p => p.Name == HeartbeatRequest.READ_CONTRACT_LEVEL_KEY)).IsEqualTo(1);
  }

  /// <summary>
  /// Every marker a caller sets is replaced by this build's, and only the markers are: a caller's key that differs from a
  /// marker by one character, at the marker's own length, is the caller's and kept as given.
  /// </summary>
  [Test]
  public async Task MetadataJson_ReplacesEveryMarkerTheCallerSets_AndKeepsAKeyOfAMarkersLengthThatIsNotOneAsync() {
    string[] markers = [HeartbeatRequest.STORED_FORM_LEVEL_KEY, HeartbeatRequest.PARTITION_OWNERSHIP_LEVEL_KEY,
      HeartbeatRequest.STRONG_ID_DOCUMENT_LEVEL_KEY, HeartbeatRequest.SHARED_VECTOR_FIELDS_OBSERVED_KEY,
      HeartbeatRequest.STRONG_ID_DOCUMENT_FORM_KEY, HeartbeatRequest.READ_CONTRACT_LEVEL_KEY, HeartbeatRequest.STREAM_ORDER_LEVEL_KEY,
      HeartbeatRequest.PERSPECTIVE_LIVES_LEVEL_KEY, HeartbeatRequest.COLLECTIVE_STAMPING_LEVEL_KEY,
      HeartbeatRequest.INTEGRITY_LEVEL_KEY, HeartbeatRequest.PERSPECTIVE_READS_KEY];
    var lookalikes = markers.Select(m => "x" + m[1..]).ToArray();
    var given = new System.Text.Json.Nodes.JsonObject();
    foreach (var marker in markers) {
      given[marker] = -1;
    }
    foreach (var lookalike in lookalikes) {
      given[lookalike] = "caller";
    }
    var request = new HeartbeatRequest(_instance, "svc", "host", 1, JsonElement.Parse(given.ToJsonString()));

    using var json = JsonDocument.Parse(request.MetadataJson(7, writesUuidStrings: false));

    foreach (var lookalike in lookalikes) {
      await Assert.That(json.RootElement.GetProperty(lookalike).GetString()).IsEqualTo("caller")
        .Because($"{lookalike} is not a marker: only an exact marker name is the build's to write");
    }
    await Assert.That(json.RootElement.GetProperty(HeartbeatRequest.SHARED_VECTOR_FIELDS_OBSERVED_KEY).GetInt64()).IsEqualTo(7L)
      .Because("the number the driver passes replaces the caller's");
    await Assert.That(json.RootElement.TryGetProperty(HeartbeatRequest.STRONG_ID_DOCUMENT_FORM_KEY, out _)).IsFalse()
      .Because("a caller cannot claim the form; this process does not write it");
    await Assert.That(json.RootElement.TryGetProperty(HeartbeatRequest.PERSPECTIVE_READS_KEY, out _)).IsFalse()
      .Because("a caller cannot say what this instance's perspectives read; the request names no set here");
    await Assert.That(json.RootElement.EnumerateObject().Count()).IsEqualTo(markers.Length - 2 + lookalikes.Length)
      .Because("each marker this build writes appears once, and none of the caller's values for them survives");
    await Assert.That(json.RootElement.EnumerateObject().Where(p => markers.Contains(p.Name)).Select(p => p.Value.GetInt64()))
      .DoesNotContain(-1L);
  }

  [Test]
  public async Task StreamOrderLevel_IsOne_TheLevelThatOrdersByOriginStreamVersionAsync() {
    using var given = JsonDocument.Parse("""{"stream_order_level":0}""");
    using var json = JsonDocument.Parse(new HeartbeatRequest(_instance, "svc", "host", 1, Metadata: given.RootElement).MetadataJson());

    await Assert.That(json.RootElement.GetProperty("stream_order_level").GetInt32()).IsEqualTo(1)
      .Because("migration 1200 puts stream order rule 2 in force only once every live instance says level 1 or higher under this key (#2994)");
    await Assert.That(json.RootElement.EnumerateObject().Count(p => p.Name == HeartbeatRequest.STREAM_ORDER_LEVEL_KEY)).IsEqualTo(1)
      .Because("a caller cannot set or leave out the marker");
  }

  [Test]
  public async Task PerspectiveLivesLevel_IsOne_TheLevelThatKeepsPerspectiveLivesAsync() {
    using var given = JsonDocument.Parse("""{"perspective_lives_level":0}""");
    using var json = JsonDocument.Parse(new HeartbeatRequest(_instance, "svc", "host", 1, Metadata: given.RootElement).MetadataJson());

    await Assert.That(json.RootElement.GetProperty(HeartbeatRequest.PERSPECTIVE_LIVES_LEVEL_KEY).GetInt32()).IsEqualTo(1)
      .Because("the perspective lives gate opens only once every live instance says level 1 or higher under this key (#3063)");
    await Assert.That(json.RootElement.EnumerateObject().Count(p => p.Name == HeartbeatRequest.PERSPECTIVE_LIVES_LEVEL_KEY)).IsEqualTo(1)
      .Because("a caller cannot set or leave out the marker");
  }

  [Test]
  public async Task CollectiveStampingLevel_IsOne_TheLevelThatStampsCollectiveAppliesAsync() {
    using var given = JsonDocument.Parse("""{"collective_stamping_level":0}""");
    using var json = JsonDocument.Parse(new HeartbeatRequest(_instance, "svc", "host", 1, Metadata: given.RootElement).MetadataJson());

    await Assert.That(json.RootElement.GetProperty(HeartbeatRequest.COLLECTIVE_STAMPING_LEVEL_KEY).GetInt32()).IsEqualTo(1)
      .Because("the collective stamping gate opens only once every live instance says level 1 or higher under this key (#3028)");
    await Assert.That(json.RootElement.EnumerateObject().Count(p => p.Name == HeartbeatRequest.COLLECTIVE_STAMPING_LEVEL_KEY)).IsEqualTo(1)
      .Because("a caller cannot set or leave out the marker");
  }

  /// <summary>
  /// #3478: the heartbeat says what the instance's perspectives read, when it has any. A caller's value never survives: the
  /// removal of rows nobody reads trusts it.
  /// </summary>
  [Test]
  public async Task PerspectiveReads_AreAnnouncedWhenTheInstanceHasSome_AndNeverTheCallersAsync() {
    using var given = JsonDocument.Parse("""{"perspective_reads":"the caller's"}""");
    var request = new HeartbeatRequest(_instance, "svc", "host", 1, Metadata: given.RootElement);

    using var none = JsonDocument.Parse(request.MetadataJson());
    using var some = JsonDocument.Parse((request with { PerspectiveReads = "digest" }).MetadataJson());

    await Assert.That(none.RootElement.TryGetProperty(HeartbeatRequest.PERSPECTIVE_READS_KEY, out _)).IsFalse();
    await Assert.That(some.RootElement.GetProperty(HeartbeatRequest.PERSPECTIVE_READS_KEY).GetString()).IsEqualTo("digest");
    await Assert.That(some.RootElement.EnumerateObject().Count(p => p.Name == HeartbeatRequest.PERSPECTIVE_READS_KEY)).IsEqualTo(1);
  }

  /// <summary>
  /// #3087: the heartbeat says this instance's integrity capability level, the one its driver passes (the level
  /// <see cref="Whizbang.Core.Addressing.IntegrityCapability.LevelOf"/> reads from the registered announcement), as this
  /// release negotiates it. A caller's value for the key never survives, and without a level the instance says level 0.
  /// </summary>
  [Test]
  public async Task IntegrityLevel_IsTheLevelTheDriverPasses_NegotiatedAndNeverTheCallersAsync() {
    using var given = JsonDocument.Parse("""{"integrity_level":5}""");
    var request = new HeartbeatRequest(_instance, "svc", "host", 1, Metadata: given.RootElement);

    using var none = JsonDocument.Parse(request.MetadataJson());
    using var names = JsonDocument.Parse(request.MetadataJson(0, writesUuidStrings: false,
      Whizbang.Core.Addressing.IntegrityCapability.NAMES_COMPOSITE_CHILD_IDS));
    using var above = JsonDocument.Parse(request.MetadataJson(0, writesUuidStrings: false, 99));
    using var below = JsonDocument.Parse(request.MetadataJson(0, writesUuidStrings: false, -3));

    await Assert.That(none.RootElement.GetProperty("integrity_level").GetInt32())
      .IsEqualTo(Whizbang.Core.Addressing.IntegrityCapability.NONE)
      .Because("a driver that passes no level announces none, whatever the caller's metadata says");
    await Assert.That(none.RootElement.EnumerateObject().Count(p => p.Name == HeartbeatRequest.INTEGRITY_LEVEL_KEY)).IsEqualTo(1);
    await Assert.That(names.RootElement.GetProperty("integrity_level").GetInt32())
      .IsEqualTo(Whizbang.Core.Addressing.IntegrityCapability.NAMES_COMPOSITE_CHILD_IDS)
      .Because("the level the driver registered is the one the heartbeat says, as the hello does");
    await Assert.That(names.RootElement.EnumerateObject().Count(p => p.Name == HeartbeatRequest.INTEGRITY_LEVEL_KEY)).IsEqualTo(1);
    await Assert.That(above.RootElement.GetProperty("integrity_level").GetInt32())
      .IsEqualTo(Whizbang.Core.Addressing.IntegrityCapability.MAX).Because("never a level this release does not know");
    await Assert.That(below.RootElement.GetProperty("integrity_level").GetInt32())
      .IsEqualTo(Whizbang.Core.Addressing.IntegrityCapability.NONE).Because("never below none");
  }

  /// <summary>
  /// Every key this build writes is this build's, whichever of them a caller's metadata also sets, and a key of the
  /// caller's own is kept as given, even one a single character away from a key this build writes: the keys are matched
  /// exactly, never by length or by a shared prefix.
  /// </summary>
  [Test]
  public async Task MetadataJson_EveryKeyThisBuildWrites_ReplacesTheCallersValue_AndANearMissKeyIsKeptAsync() {
    string[] written = [HeartbeatRequest.STORED_FORM_LEVEL_KEY, HeartbeatRequest.PARTITION_OWNERSHIP_LEVEL_KEY,
      HeartbeatRequest.STRONG_ID_DOCUMENT_LEVEL_KEY, HeartbeatRequest.SHARED_VECTOR_FIELDS_OBSERVED_KEY,
      HeartbeatRequest.STRONG_ID_DOCUMENT_FORM_KEY, HeartbeatRequest.READ_CONTRACT_LEVEL_KEY, HeartbeatRequest.STREAM_ORDER_LEVEL_KEY,
      HeartbeatRequest.PERSPECTIVE_LIVES_LEVEL_KEY, HeartbeatRequest.COLLECTIVE_STAMPING_LEVEL_KEY, HeartbeatRequest.INTEGRITY_LEVEL_KEY];
    // Each written key with its first, middle or last character changed: the caller's own keys, of the same length.
    var nearMisses = written.SelectMany(key => new[] { 0, key.Length / 2, key.Length - 1 }
      .Select(at => $"{key[..at]}Z{key[(at + 1)..]}")).Distinct().ToArray();
    var given = new Dictionary<string, int>(StringComparer.Ordinal);
    foreach (var key in written.Concat(nearMisses)) {
      given[key] = -7;
    }
    using var caller = JsonDocument.Parse(JsonSerializer.Serialize(given));
    var request = new HeartbeatRequest(_instance, "svc", "host", 1, Metadata: caller.RootElement);

    using var json = JsonDocument.Parse(request.MetadataJson(0, writesUuidStrings: true));

    foreach (var key in written) {
      await Assert.That(json.RootElement.EnumerateObject().Count(p => p.Name == key)).IsEqualTo(1).Because($"{key} is written once");
      await Assert.That(json.RootElement.GetProperty(key).ToString()).IsNotEqualTo("-7")
        .Because($"{key} says what this build does; the caller's value never survives");
    }
    foreach (var key in nearMisses) {
      await Assert.That(json.RootElement.GetProperty(key).GetInt32()).IsEqualTo(-7)
        .Because($"{key} is the caller's own key, kept as given");
    }
  }
}

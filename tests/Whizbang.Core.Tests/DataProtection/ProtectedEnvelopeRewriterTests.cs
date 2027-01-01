// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Whizbang.Core.DataProtection;

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>
/// #3089: re-sealing a stored document under the current version of its keys. Every sealed value under an earlier version
/// of a key being re-encrypted, at any depth, is opened with the version it pins and sealed again under the current one,
/// keeping whatever else it carries; every other value is left exactly as it was.
/// </summary>
/// <code-under-test>src/Whizbang.Core/DataProtection/ProtectedEnvelopeRewriter.cs</code-under-test>
public class ProtectedEnvelopeRewriterTests {
  private static readonly AesGcmFieldCipher _cipher = new();
  private static readonly Guid _dek = Guid.CreateVersion7();
  private static readonly SubjectKey _v1 = new(_dek, 1, RandomNumberGenerator.GetBytes(32));
  private static readonly SubjectKey _v2 = new(_dek, 2, RandomNumberGenerator.GetBytes(32));
  private static readonly SubjectKey _v3 = new(_dek, 3, RandomNumberGenerator.GetBytes(32));
  private static readonly SubjectKey _other = new(Guid.CreateVersion7(), 1, RandomNumberGenerator.GetBytes(32));

  private static JsonObject _sealed(SubjectKey key, string value, Action<JsonObject>? more = null) {
    var envelope = _cipher.Encrypt(key, JsonSerializer.SerializeToUtf8Bytes(value));
    var node = new JsonObject {
      ["dek"] = envelope.DekId,
      ["ver"] = envelope.KeyVersion,
      ["alg"] = envelope.Algorithm,
      ["nonce"] = Convert.ToBase64String(envelope.Nonce),
      ["ct"] = Convert.ToBase64String(envelope.Ciphertext),
    };
    more?.Invoke(node);
    return node;
  }

  private static string _open(JsonNode? value, params SubjectKey[] keys) {
    var envelope = new ProtectedFieldEnvelope(value!["dek"]!.GetValue<Guid>(), value["ver"]!.GetValue<int>(), value["alg"]!.GetValue<string>(),
      Convert.FromBase64String(value["nonce"]!.GetValue<string>()), Convert.FromBase64String(value["ct"]!.GetValue<string>()));
    return JsonSerializer.Deserialize<string>(_cipher.Decrypt(keys.Single(k => k.Version == envelope.KeyVersion), envelope))!;
  }

  private static Dictionary<Guid, SubjectKeyVersions> _keys(SubjectKey current, params SubjectKey[] previous) =>
    new() { [_dek] = new SubjectKeyVersions(current, previous.ToDictionary(static k => k.Version)) };

  [Test]
  public async Task EveryValueUnderAnEarlierVersion_AtAnyDepth_IsResealedUnderTheCurrentOne_KeepingWhatElseItCarriesAsync() {
    var document = new JsonObject {
      ["Email"] = _sealed(_v1, "ada@example.com", static n => {
        n["sub"] = Guid.Empty;
        n["cls"] = "PersonalData";
        n["h"] = "hash";
      }),
      ["Phones"] = new JsonArray(_sealed(_v2, "+1-555-0100"), _sealed(_v3, "+1-555-0101"), 7),
      ["Nested"] = new JsonObject { ["Name"] = _sealed(_v1, "Ada"), ["Note"] = "plain" },
      ["Other"] = _sealed(_other, "untouched"),
      ["Region"] = "GB",
    };

    var resealed = ProtectedEnvelopeRewriter.Reseal(document.ToJsonString(), _keys(_v3, _v1, _v2), _cipher);
    var after = JsonNode.Parse(resealed.Json!)!;

    await Assert.That(resealed.Resealed).IsEqualTo(3);
    await Assert.That(resealed.Unreadable).IsEqualTo(0);
    await Assert.That(after["Email"]!["ver"]!.GetValue<int>()).IsEqualTo(3);
    await Assert.That(_open(after["Email"], _v3)).IsEqualTo("ada@example.com");
    await Assert.That(after["Email"]!["h"]!.GetValue<string>()).IsEqualTo("hash").Because("an index key is not rotated, so the hash stands");
    await Assert.That(after["Email"]!["cls"]!.GetValue<string>()).IsEqualTo("PersonalData");
    await Assert.That(_open(after["Phones"]![0], _v3)).IsEqualTo("+1-555-0100");
    await Assert.That(after["Phones"]![1]!.ToJsonString()).IsEqualTo(document["Phones"]![1]!.ToJsonString())
      .Because("a value under the current version is left exactly as it was");
    await Assert.That(after["Phones"]![2]!.GetValue<int>()).IsEqualTo(7);
    await Assert.That(_open(after["Nested"]!["Name"], _v3)).IsEqualTo("Ada");
    await Assert.That(after["Nested"]!["Note"]!.GetValue<string>()).IsEqualTo("plain");
    await Assert.That(after["Other"]!.ToJsonString()).IsEqualTo(document["Other"]!.ToJsonString()).Because("another key's value is left");
    await Assert.That(after["Region"]!.GetValue<string>()).IsEqualTo("GB");
  }

  [Test]
  public async Task ADocumentWithNothingUnderAnEarlierVersion_IsLeft_AndAVersionTheStoreNoLongerKeeps_IsCountedUnreadableAsync() {
    var current = new JsonObject { ["Email"] = _sealed(_v2, "ada@example.com"), ["Region"] = "GB" }.ToJsonString();
    var retired = new JsonObject {
      ["Email"] = _sealed(_v1, "ada@example.com"),
      ["Note"] = new JsonObject { ["ct"] = 1 },
      ["Partial"] = new JsonObject { ["dek"] = "not-sealed" }
    }.ToJsonString();

    var untouched = ProtectedEnvelopeRewriter.Reseal(current, _keys(_v2, _v1), _cipher);
    var unreadable = ProtectedEnvelopeRewriter.Reseal(retired, _keys(_v2), _cipher);
    var plain = ProtectedEnvelopeRewriter.Reseal("[1, \"two\", null]", _keys(_v2, _v1), _cipher);

    await Assert.That(untouched.Json).IsNull();
    await Assert.That(untouched.Resealed).IsEqualTo(0);
    await Assert.That(unreadable.Json).IsNull().Because("a value whose version is gone cannot be opened, and is left as it is");
    await Assert.That(unreadable.Unreadable).IsEqualTo(1);
    await Assert.That(plain.Json).IsNull();
  }
}

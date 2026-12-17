// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Serialization;

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>
/// The options a response or a push to a caller is written with (<see cref="ProtectedClientOutput"/>): each protected
/// member carries the value the caller was given, inside a keyed flow and outside one, while the framework's combined
/// options, which every store and transport writes with, keep sealing it.
/// </summary>
/// <code-under-test>src/Whizbang.Core/DataProtection/ProtectedClientOutput.cs</code-under-test>
public class ProtectedClientOutputTests {
  private static readonly GeneratedProtectionRegistered _event = new(Guid.CreateVersion7(), "Ada Lovelace", "TAX-9", 42, "GB");

  private static ProtectedPayloadLeases _leases() =>
    new(new SubjectKeyCache(new FakeSubjectKeyStore(), Options.Create(new SubjectKeyCacheOptions()), new FakeTimeProvider()), new AesGcmFieldCipher());

  [Test]
  public async Task TheClientOptions_WriteEachProtectedValue_OutsideAKeyedFlowAsync() {
    var json = JsonSerializer.Serialize(_event, ProtectedClientOutput.CreateOptions());

    await Assert.That(json).Contains("Ada Lovelace").And.Contains("TAX-9").And.DoesNotContain("\"dek\"");
  }

  [Test]
  public async Task TheClientOptions_WriteEachProtectedValue_InsideAKeyedFlow_WhileTheCombinedOptionsSealItAsync() {
    var leases = _leases();
    string client;
    string stored;
    await using (var write = await leases.AcquireForWriteAsync(_event)) {
      using (write.Enter()) {
        client = JsonSerializer.Serialize(_event, ProtectedClientOutput.CreateOptions());
        stored = JsonSerializer.Serialize(_event, JsonContextRegistry.CreateCombinedOptions());
      }
    }

    await Assert.That(client).Contains("Ada Lovelace").And.DoesNotContain("\"dek\"");
    await Assert.That(stored).DoesNotContain("Ada Lovelace").And.Contains("\"dek\"");
  }

  [Test]
  public async Task TheClientOptions_ReadAValueACallerSends_AsWrittenAsync() {
    var json = JsonSerializer.Serialize(_event, ProtectedClientOutput.CreateOptions());

    await Assert.That(JsonSerializer.Deserialize<GeneratedProtectionRegistered>(json, ProtectedClientOutput.CreateOptions())).IsEqualTo(_event);
  }

  [Test]
  public async Task ForClients_KeepsTheOptionsResolver_AndLeavesAnUnprotectedContractAsItIsAsync() {
    var options = new JsonSerializerOptions { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

    var same = options.ForClients();

    await Assert.That(same).IsSameReferenceAs(options);
    await Assert.That(JsonSerializer.Serialize(new Plain("x"), options)).IsEqualTo("""{"Value":"x"}""");
  }

  [Test]
  public async Task ForClients_OptionsWithoutAResolver_ThrowsAsync() {
    await Assert.That(() => new JsonSerializerOptions().ForClients()).Throws<InvalidOperationException>();
    await Assert.That(() => ProtectedClientOutput.ForClients(null!)).Throws<ArgumentNullException>();
  }

  internal sealed record Plain(string Value);
}

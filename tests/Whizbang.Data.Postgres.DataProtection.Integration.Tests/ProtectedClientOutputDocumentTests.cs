// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Serialization;

namespace Whizbang.Data.Postgres.DataProtection.Integration.Tests;

/// <summary>
/// A perspective model a lens read opened, written for a caller with the client options: each protected member carries
/// its value, inside a flow that names the service's keys and outside one, never the stored envelope, key ids or lookup
/// hash. The persistence options the perspective pipeline writes rows with still seal it.
/// </summary>
/// <code-under-test>src/Whizbang.Core/DataProtection/ProtectedClientOutput.cs</code-under-test>
[Category("Integration")]
[Category("Postgres")]
[ClassDataSource<GraphQLLensHost>(Shared = SharedType.PerClass)]
public sealed class ProtectedClientOutputDocumentTests(GraphQLLensHost host) {
  private static readonly ProfileModel _profile = new() {
    ProfileId = GraphQLLensHost.Ada.ProfileId,
    Name = "one",
    Nickname = "ada",
    Secret = "secret-1",
    Email = "ada@example.com",
    Score = 11,
  };

  [Test]
  public async Task AnOpenedModel_WrittenForACaller_CarriesItsValues_OutsideAKeyedFlowAsync() {
    var json = await Task.Run(() => JsonSerializer.Serialize(_profile, ProtectedClientOutput.CreateOptions()));

    await _assertOpenedAsync(json);
  }

  [Test]
  public async Task AnOpenedModel_WrittenForACaller_CarriesItsValues_InsideAKeyedFlowAsync() {
    var json = await _inKeyedFlowAsync(ProtectedClientOutput.CreateOptions());

    await _assertOpenedAsync(json);
  }

  [Test]
  public async Task ThePersistenceOptions_StillSealIt_InsideAKeyedFlowAsync() {
    var json = await _inKeyedFlowAsync(JsonContextRegistry.CreateCombinedOptions(SerializationProfile.Persistence));

    using var stored = JsonDocument.Parse(json);
    await Assert.That(stored.RootElement.GetProperty("Email").TryGetProperty("h", out _)).IsTrue().Because(json);
    await Assert.That(stored.RootElement.GetProperty("Secret").TryGetProperty("ct", out _)).IsTrue();
    await Assert.That(json).DoesNotContain("ada@example.com").And.DoesNotContain("secret-1");
  }

  // A flow that names the service's keys, as a lens read or a perspective worker does.
  private Task<string> _inKeyedFlowAsync(JsonSerializerOptions options) => Task.Run(() => {
    ProtectedDocuments.Use(host.Services.GetRequiredService<ProtectedPayloadLeases>());
    return JsonSerializer.Serialize(_profile, options);
  });

  private static async Task _assertOpenedAsync(string json) {
    using var written = JsonDocument.Parse(json);
    await Assert.That(written.RootElement.GetProperty("Secret").GetString()).IsEqualTo("secret-1").Because(json);
    await Assert.That(written.RootElement.GetProperty("Email").GetString()).IsEqualTo("ada@example.com");
    await Assert.That(written.RootElement.GetProperty("Score").GetInt32()).IsEqualTo(11);
    await Assert.That(json).DoesNotContain("\"dek\"").And.DoesNotContain("\"h\"");
  }
}

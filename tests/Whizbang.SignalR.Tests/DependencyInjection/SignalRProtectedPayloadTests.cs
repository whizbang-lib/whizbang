// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Serialization;
using Whizbang.Core.Tags;
using Whizbang.SignalR.DependencyInjection;

namespace Whizbang.SignalR.Tests.DependencyInjection;

/// <summary>A protected event a hub sends to its clients.</summary>
public sealed record SignalRCustomerRegistered(
    [DataSubjectId, StreamId] Guid CustomerId,
    [Protected(DataClass.PersonalData)] string FullName,
    string Country) : IEvent;

/// <summary>
/// A hub payload leaves the service toward a caller, so it carries the value the caller was given: never the envelope a
/// protected member is stored and transported in, inside a keyed flow or outside one. The framework's combined options,
/// which every store and transport writes with, still seal it.
/// </summary>
/// <code-under-test>src/Whizbang.SignalR/DependencyInjection/SignalRServiceCollectionExtensions.cs</code-under-test>
[Category("Unit")]
[Category("SignalR")]
public class SignalRProtectedPayloadTests {
  private const string NAME = "Ada Lovelace";
  private static readonly SignalRCustomerRegistered _event = new(Guid.CreateVersion7(), NAME, "GB");

  [Test]
  public async Task AHubPayload_CarriesAProtectedMembersValue_OutsideAKeyedFlowAsync() {
    var json = JsonSerializer.Serialize(_event, _payloadOptions(configured: false));

    await Assert.That(json).Contains(NAME).And.DoesNotContain("\"dek\"");
  }

  [Test]
  public async Task AHubPayload_CarriesAProtectedMembersValue_InsideAKeyedFlowAsync() {
    string json;
    using (SubjectKeyLeaseScope.Enter(new OneKeyLease(), new AesGcmFieldCipher())) {
      json = JsonSerializer.Serialize(_event, _payloadOptions(configured: true));
    }

    await Assert.That(json).Contains(NAME).And.DoesNotContain("\"dek\"");
  }

  [Test]
  public async Task TheStoreAndTransportOptions_StillSealIt_InsideAKeyedFlowAsync() {
    string json;
    using (SubjectKeyLeaseScope.Enter(new OneKeyLease(), new AesGcmFieldCipher())) {
      json = JsonSerializer.Serialize(_event, JsonContextRegistry.CreateCombinedOptions());
    }

    await Assert.That(json).DoesNotContain(NAME).And.Contains("\"dek\"");
  }

  [Test]
  public async Task ATagPayload_CarriesANestedProtectedMembersValue_OutsideAKeyedFlowAsync() {
    var payload = _tagPayload();

    await Assert.That(payload).Contains(NAME).And.DoesNotContain("\"dek\"");
  }

  [Test]
  public async Task ATagPayload_CarriesANestedProtectedMembersValue_InsideAKeyedFlowAsync() {
    string payload;
    using (SubjectKeyLeaseScope.Enter(new OneKeyLease(), new AesGcmFieldCipher())) {
      payload = _tagPayload();
    }

    await Assert.That(payload).Contains(NAME).And.DoesNotContain("\"dek\"");
  }

  // What a tag's generated payload builder writes for a property holding a protected message, and what the notification
  // hook sends the hub's clients.
  private static string _tagPayload() {
    using var writer = new TagPayloadWriter();
    writer.Write("Customer", _event);
    writer.Write("Note", "welcome");
    return writer.ToElement().GetRawText();
  }

  private static JsonSerializerOptions _payloadOptions(bool configured) {
    var services = new ServiceCollection();
    if (configured) {
      services.AddWhizbangSignalR(options => options.EnableDetailedErrors = true);
    } else {
      services.AddWhizbangSignalR();
    }
    using var provider = services.BuildServiceProvider();
    return provider.GetRequiredService<IOptions<JsonHubProtocolOptions>>().Value.PayloadSerializerOptions;
  }

  /// <summary>A lease holding one key, which it hands out for every subject.</summary>
  private sealed class OneKeyLease : IKeyLease {
    private readonly SubjectKey _key = SubjectKey.CreateRandom();

    public SubjectKey? this[SubjectKeyRef key] => _key;

    public SubjectKey? FindByDekId(Guid dekId) => dekId == _key.DekId ? _key : null;

    public void Dispose() {
      // Nothing held.
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
  }
}

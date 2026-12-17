// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;

namespace Whizbang.Transports.FastEndpoints.Tests.Unit;

/// <summary>
/// A REST response leaves the service toward a caller, so it carries the value of each protected member the caller was
/// given, never the envelope it is stored and transported in: for a host whose JSON options resolve through the
/// framework's generated contracts (which put the sealing converter on each protected member), inside a keyed flow and
/// outside one. The same contracts used for storage still seal.
/// </summary>
/// <tests>FieldPermissionJson</tests>
[NotInParallel("FastEndpointsSerializerOptions")]
public class ProtectedResponseJsonTests {
  private const string NAME = "Ada Lovelace";
  private static readonly ProtectedMember _fullName = new("FullName", DataClass.PersonalData, null, 0);
  private static readonly RestCustomer _customer = new() { CustomerId = Guid.CreateVersion7(), FullName = NAME, Country = "GB" };

  static ProtectedResponseJsonTests() =>
    ProtectedTypes.Register(typeof(RestCustomer), static p => [ProtectedTypes.SubjectIdOf(((RestCustomer)p).CustomerId)],
      ["customerId"], [_fullName]);

  // The contracts the generator emits for a protected message: the sealing converter on the member, and the callbacks
  // that name the object being written.
  private static readonly IJsonTypeInfoResolver _generatedContracts = new DefaultJsonTypeInfoResolver {
    Modifiers = {
      static info => {
        if (info.Type != typeof(RestCustomer)) {
          return;
        }
        info.OnSerializing = SubjectKeyLeaseScope.EnterObject;
        info.OnSerialized = SubjectKeyLeaseScope.ExitObject;
        foreach (var property in info.Properties.Where(p => p.Name == "fullName")) {
          property.CustomConverter = new ProtectedFieldConverter<string>(_fullName, (JsonTypeInfo<string>)JsonSerializerOptions.Default.GetTypeInfo(typeof(string)));
        }
      },
    },
  };

  private static readonly JsonSerializerOptions _storage = new(JsonSerializerDefaults.Web) { TypeInfoResolver = _generatedContracts };

  [Test]
  public async Task AResponse_CarriesAProtectedMembersValue_OutsideAKeyedFlowAsync() {
    var json = JsonSerializer.Serialize(_customer, _responseOptions());

    await Assert.That(json).Contains(NAME).And.DoesNotContain("\"dek\"");
  }

  [Test]
  public async Task AResponse_CarriesAProtectedMembersValue_InsideAKeyedFlowAsync() {
    var options = _responseOptions();
    string json;
    using (SubjectKeyLeaseScope.Enter(new OneKeyLease(), new AesGcmFieldCipher())) {
      json = JsonSerializer.Serialize(_customer, options);
    }

    await Assert.That(json).Contains(NAME).And.DoesNotContain("\"dek\"");
  }

  [Test]
  public async Task TheSameContracts_UsedForStorage_StillSealItAsync() {
    string json;
    using (SubjectKeyLeaseScope.Enter(new OneKeyLease(), new AesGcmFieldCipher())) {
      json = JsonSerializer.Serialize(_customer, _storage);
    }

    await Assert.That(json).DoesNotContain(NAME).And.Contains("\"dek\"");
  }

  // The host's JSON options, which FastEndpoints writes responses with, resolving through the generated contracts.
  private static JsonSerializerOptions _responseOptions() {
    var services = new ServiceCollection();
    services.AddOptions().Configure<JsonOptions>(o => o.SerializerOptions.TypeInfoResolver = _generatedContracts);
    services.AddWhizbangLenses();
    using var provider = services.BuildServiceProvider();
    return provider.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;
  }

  public sealed class RestCustomer {
    public Guid CustomerId { get; init; }
    public string FullName { get; init; } = "";
    public string Country { get; init; } = "";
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

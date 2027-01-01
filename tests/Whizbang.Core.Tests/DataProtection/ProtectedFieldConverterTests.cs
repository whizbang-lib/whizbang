// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Time.Testing;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>
/// Tests for <see cref="ProtectedFieldConverter{T}"/> and <see cref="SubjectKeyLeaseScope"/>, wired into a resolver the way
/// the generated JSON context wires them: the converter on each protected member, the scope's object callbacks on the type.
/// </summary>
/// <code-under-test>src/Whizbang.Core/DataProtection/ProtectedFieldConverter.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/DataProtection/SubjectKeyLeaseScope.cs</code-under-test>
public class ProtectedFieldConverterTests {
  internal sealed record Customer(Guid CustomerId, string? Name, int Score, string? TaxId, string Country);

  internal sealed record Holder(Customer? Inner, string? Note);

  private static readonly ProtectedMember _name = new("Name", DataClass.PersonalData, null, 0);
  private static readonly ProtectedMember _score = new("Score", DataClass.PersonalData, null, 0);
  private static readonly ProtectedMember _taxId = new("TaxId", DataClass.Financial, null, 0);

  static ProtectedFieldConverterTests() {
    ProtectedTypes.Register(typeof(Customer), static p => [ProtectedTypes.SubjectIdOf(((Customer)p).CustomerId)], ["CustomerId"],
      [_name, _score, _taxId]);
  }

  private static readonly JsonSerializerOptions _options = new() {
    TypeInfoResolver = new DefaultJsonTypeInfoResolver {
      Modifiers = {
        static info => {
          if (info.Type != typeof(Customer)) {
            return;
          }
          info.OnSerializing = SubjectKeyLeaseScope.EnterObject;
          info.OnSerialized = SubjectKeyLeaseScope.ExitObject;
          foreach (var property in info.Properties) {
            property.CustomConverter = property.Name switch {
              "Name" => new ProtectedFieldConverter<string?>(_name, (JsonTypeInfo<string?>)JsonSerializerOptions.Default.GetTypeInfo(typeof(string))),
              "Score" => new ProtectedFieldConverter<int>(_score, (JsonTypeInfo<int>)JsonSerializerOptions.Default.GetTypeInfo(typeof(int))),
              "TaxId" => new ProtectedFieldConverter<string?>(_taxId, (JsonTypeInfo<string?>)JsonSerializerOptions.Default.GetTypeInfo(typeof(string))),
              _ => property.CustomConverter,
            };
          }
        },
      },
    },
  };

  private static readonly Guid _subject = Guid.CreateVersion7();
  private static readonly Customer _customer = new(_subject, "Ada Lovelace", 97, "TAX-1", "GB");

  private static async Task<(SubjectKeyCache Cache, FakeSubjectKeyStore Store)> _cacheAsync() {
    var store = new FakeSubjectKeyStore();
    var cache = new SubjectKeyCache(store, Microsoft.Extensions.Options.Options.Create(new SubjectKeyCacheOptions()), new FakeTimeProvider());
    (await cache.AcquireOrCreateAsync(ProtectedTypes.WriteRefsOf(_customer))).Dispose();
    return (cache, store);
  }

  private static string _write(IKeyLease lease, object value) {
    using (SubjectKeyLeaseScope.Enter(lease, new AesGcmFieldCipher())) {
      return JsonSerializer.Serialize(value, _options);
    }
  }

  private static T? _read<T>(IKeyLease lease, string json) {
    using (SubjectKeyLeaseScope.Enter(lease, new AesGcmFieldCipher())) {
      return JsonSerializer.Deserialize<T>(json, _options);
    }
  }

  /// <summary>#3089: a message sealed before its keys were rotated reads with the version each envelope pins.</summary>
  [Test]
  public async Task Read_OfAMessageSealedUnderAnEarlierVersion_OpensWithTheVersionItPinsAsync() {
    var (cache, store) = await _cacheAsync();
    string json;
    await using (var lease = await cache.AcquireAsync(ProtectedTypes.WriteRefsOf(_customer))) {
      json = _write(lease, _customer);
    }
    cache.Forget([.. (await store.RotateManyAsync(ProtectedTypes.WriteRefsOf(_customer))).Keys]);

    await using var rotated = await cache.AcquireAsync(ProtectedTypes.WriteRefsOf(_customer));
    var read = _read<Customer>(rotated, json);
    var rewritten = _write(rotated, _customer);

    using var document = JsonDocument.Parse(rewritten);
    await Assert.That(read).IsEqualTo(_customer);
    await Assert.That(document.RootElement.GetProperty("Name").GetProperty("ver").GetInt32()).IsEqualTo(2);
  }

  [Test]
  public async Task Write_SealsEveryProtectedMember_AndLeavesTheRestReadableAsync() {
    var (cache, _) = await _cacheAsync();
    await using var lease = await cache.AcquireAsync(ProtectedTypes.WriteRefsOf(_customer));

    var json = _write(lease, _customer);

    await Assert.That(json).DoesNotContain("Ada Lovelace");
    await Assert.That(json).DoesNotContain("TAX-1");
    await Assert.That(JsonElement.Parse(json).GetProperty("Score").ValueKind).IsEqualTo(JsonValueKind.Object)
      .Because("an int member is sealed in an envelope too");
    await Assert.That(json).Contains("\"Country\":\"GB\"");
    await Assert.That(json).Contains(_subject.ToString());
    using var document = JsonDocument.Parse(json);
    var name = document.RootElement.GetProperty("Name");
    await Assert.That(name.GetProperty("dek").GetGuid()).IsEqualTo(lease[new SubjectKeyRef(_subject, DataClass.PersonalData)]!.DekId);
    await Assert.That(name.GetProperty("ver").GetInt32()).IsEqualTo(1);
    await Assert.That(name.GetProperty("alg").GetString()).IsEqualTo(AesGcmFieldCipher.ALGORITHM);
    await Assert.That(name.GetProperty("nonce").GetString()).IsNotNull();
    await Assert.That(name.GetProperty("ct").GetString()).IsNotNull();
  }

  [Test]
  public async Task Read_UnderTheLease_ReturnsThePlaintextAsync() {
    var (cache, _) = await _cacheAsync();
    await using var lease = await cache.AcquireAsync(ProtectedTypes.WriteRefsOf(_customer));
    var json = _write(lease, _customer);

    var read = _read<Customer>(lease, json);

    await Assert.That(read).IsEqualTo(_customer);
  }

  [Test]
  public async Task Read_AfterOneClassIsDestroyed_RedactsThatClass_AndKeepsTheOtherAsync() {
    var (cache, store) = await _cacheAsync();
    string json;
    await using (var writeLease = await cache.AcquireAsync(ProtectedTypes.WriteRefsOf(_customer))) {
      json = _write(writeLease, _customer);
    }
    var destroyed = await store.DestroyManyAsync(SubjectKeySelector.ForClass(_subject, DataClass.PersonalData));
    cache.Revoke(destroyed);

    await using var lease = await cache.AcquireAsync(ProtectedTypes.ReadRefsFor(typeof(Customer), [_subject]));
    var read = _read<Customer>(lease, json);

    await Assert.That(read!.Name).IsNull();
    await Assert.That(read.Score).IsEqualTo(0);
    await Assert.That(read.TaxId).IsEqualTo("TAX-1");
    await Assert.That(read.Country).IsEqualTo("GB");
  }

  [Test]
  public async Task Write_WithNoLease_Throws_AndNeverWritesPlaintextAsync() {
    await Assert.That(() => JsonSerializer.Serialize(_customer, _options)).Throws<ProtectedDataException>()
      .WithMessageContaining("Name");
    await Assert.That(SubjectKeyLeaseScope.IsEntered).IsFalse();
  }

  [Test]
  public async Task Read_WithNoLease_ThrowsAsync() {
    var (cache, _) = await _cacheAsync();
    string json;
    await using (var lease = await cache.AcquireAsync(ProtectedTypes.WriteRefsOf(_customer))) {
      json = _write(lease, _customer);
    }

    await Assert.That(() => JsonSerializer.Deserialize<Customer>(json, _options)).Throws<ProtectedDataException>();
  }

  [Test]
  public async Task Write_UnderALeaseWithoutTheKey_ThrowsAsync() {
    var (cache, _) = await _cacheAsync();
    await using var lease = await cache.AcquireAsync([new SubjectKeyRef(_subject, DataClass.Financial)]);

    await Assert.That(() => _write(lease, _customer)).Throws<ProtectedDataException>().WithMessageContaining("Name");
  }

  [Test]
  public async Task Write_WithAnUnsetSubject_ThrowsAsync() {
    var (cache, _) = await _cacheAsync();
    await using var lease = await cache.AcquireAsync([]);

    await Assert.That(() => _write(lease, _customer with { CustomerId = Guid.Empty })).Throws<ProtectedDataException>();
  }

  private static readonly JsonSerializerOptions _strayOptions = new() {
    TypeInfoResolver = new DefaultJsonTypeInfoResolver {
      Modifiers = {
        static info => {
          if (info.Type == typeof(Customer)) {
            info.OnSerializing = SubjectKeyLeaseScope.EnterObject;
            info.OnSerialized = SubjectKeyLeaseScope.ExitObject;
            // A member whose subject index names no subject: a declaration the analyzer refuses, its error suppressed.
            info.Properties.First(p => p.Name == "Name").CustomConverter = new ProtectedFieldConverter<string?>(
              _name with { SubjectIndex = 4 }, (JsonTypeInfo<string?>)JsonSerializerOptions.Default.GetTypeInfo(typeof(string)));
          }
        },
      },
    },
  };

  private static readonly JsonSerializerOptions _looseStringOptions = new() {
    Converters = {
      new ProtectedFieldConverter<string?>(_name, (JsonTypeInfo<string?>)JsonSerializerOptions.Default.GetTypeInfo(typeof(string))),
    },
  };

  private static readonly JsonSerializerOptions _dictionaryOptions = new() {
    Converters = {
      new ProtectedFieldConverter<Dictionary<string, string>>(_name,
        (JsonTypeInfo<Dictionary<string, string>>)JsonSerializerOptions.Default.GetTypeInfo(typeof(Dictionary<string, string>))),
    },
  };

  [Test]
  public async Task Write_AMemberWhoseSubjectIndexNamesNoSubject_ThrowsAsync() {
    var (cache, _) = await _cacheAsync();
    await using var lease = await cache.AcquireAsync(ProtectedTypes.WriteRefsOf(_customer));

    await Assert.That(() => {
      using (SubjectKeyLeaseScope.Enter(lease, new AesGcmFieldCipher())) {
        JsonSerializer.Serialize(_customer, _strayOptions);
      }
    }).Throws<ProtectedDataException>().WithMessageContaining("Name");
  }

  [Test]
  public async Task Write_AMemberOutsideItsObject_ThrowsAsync() {
    var (cache, _) = await _cacheAsync();
    await using var lease = await cache.AcquireAsync(ProtectedTypes.WriteRefsOf(_customer));
    var options = _looseStringOptions;

    await Assert.That(() => {
      using (SubjectKeyLeaseScope.Enter(lease, new AesGcmFieldCipher())) {
        JsonSerializer.Serialize<string?>("loose", options);
      }
    }).Throws<ProtectedDataException>();
    await Assert.That(() => {
      using (SubjectKeyLeaseScope.Enter(lease, new AesGcmFieldCipher())) {
        SubjectKeyLeaseScope.EnterObject(new Holder(null, null));   // an object no registration names subjects for
        JsonSerializer.Serialize<string?>("loose", options);
      }
    }).Throws<ProtectedDataException>();
  }

  [Test]
  public async Task NestedProtectedObjects_EachUseTheirOwnSubject_AndTheScopeUnwindsAsync() {
    var (cache, _) = await _cacheAsync();
    await using var lease = await cache.AcquireAsync(ProtectedTypes.WriteRefsOf(_customer));
    var holder = new Holder(_customer, "plain");

    var json = _write(lease, holder);
    var read = _read<Holder>(lease, json);

    await Assert.That(json).DoesNotContain("Ada Lovelace");
    await Assert.That(read).IsEqualTo(holder);
    await Assert.That(SubjectKeyLeaseScope.IsEntered).IsFalse();
  }

  [Test]
  public async Task Read_LegacyPlaintextAndNull_ReadAsWrittenAsync() {
    var (cache, _) = await _cacheAsync();
    await using var lease = await cache.AcquireAsync([]);
    var json = $$"""{"CustomerId":"{{_subject}}","Name":"Grace","Score":5,"TaxId":null,"Country":"US"}""";

    var read = _read<Customer>(lease, json);

    await Assert.That(read!.Name).IsEqualTo("Grace");
    await Assert.That(read.Score).IsEqualTo(5);
    await Assert.That(read.TaxId).IsNull();
  }

  [Test]
  public async Task Read_AnObjectThatIsNotAnEnvelope_IsReadAsPlaintextAsync() {
    var (cache, _) = await _cacheAsync();
    await using var lease = await cache.AcquireAsync([]);
    var options = _dictionaryOptions;

    Dictionary<string, string>? read;
    using (SubjectKeyLeaseScope.Enter(lease, new AesGcmFieldCipher())) {
      read = JsonSerializer.Deserialize<Dictionary<string, string>>("""{"dek":"only"}""", options);
    }

    await Assert.That(read!["dek"]).IsEqualTo("only");
  }

  [Test]
  public async Task Enter_NestsAndRestores_AndObjectCallbacksOutsideAScopeAreHarmlessAsync() {
    var (cache, _) = await _cacheAsync();
    await using var lease = await cache.AcquireAsync([]);

    SubjectKeyLeaseScope.EnterObject(_customer);
    SubjectKeyLeaseScope.ExitObject(_customer);
    using (SubjectKeyLeaseScope.Enter(lease, new AesGcmFieldCipher())) {
      using (SubjectKeyLeaseScope.Enter(lease, new AesGcmFieldCipher())) {
        await Assert.That(SubjectKeyLeaseScope.IsEntered).IsTrue();
      }
      await Assert.That(SubjectKeyLeaseScope.IsEntered).IsTrue();
      SubjectKeyLeaseScope.ExitObject(_customer);   // an exit with nothing entered is ignored
    }
    await Assert.That(SubjectKeyLeaseScope.IsEntered).IsFalse();
    await Assert.That(() => SubjectKeyLeaseScope.Enter(null!, new AesGcmFieldCipher())).Throws<ArgumentNullException>();
    await Assert.That(() => SubjectKeyLeaseScope.Enter(lease, null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Constructor_RefusesNullArgumentsAsync() {
    var inner = (JsonTypeInfo<string?>)JsonSerializerOptions.Default.GetTypeInfo(typeof(string));
    await Assert.That(() => new ProtectedFieldConverter<string?>(null!, inner)).Throws<ArgumentNullException>();
    await Assert.That(() => new ProtectedFieldConverter<string?>(_name, null!)).Throws<ArgumentNullException>();
  }
}

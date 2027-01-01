// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Health;
using Whizbang.Core.Offloads;

namespace Whizbang.Core.Tests.Offloads;

/// <summary>
/// The offloaded-body keyring (#2792): any number of retired key encryption keys open what they sealed, the settings
/// carry them as a list, a format 2 data key re-wraps under the current key without touching the body, and wraps are
/// counted against the 2^32 random-nonce budget of each key encryption key with a health warning before it runs out.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Offloads/RotatingAesKeyWrapper.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Offloads/AesGcmEnvelopeCipher.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Offloads/MessageBodyKeyWrapBudget.cs</code-under-test>
/// <docs>fundamentals/security/cryptography#keyring</docs>
[Category("Unit")]
[Category("Offloads")]
public class MessageBodyKeyringTests {
  private static readonly byte[] _k1 = RandomNumberGenerator.GetBytes(32);
  private static readonly byte[] _k2 = RandomNumberGenerator.GetBytes(32);
  private static readonly byte[] _k3 = RandomNumberGenerator.GetBytes(32);

  private static AesGcmEnvelopeCipher _cipher(IMessageBodyKeyWrapper wrapper, int format = 2, MessageBodyKeyWrapBudget? budget = null) =>
    new("kv-test", wrapper, new AesGcmEnvelopeCipherOptions { SealFormatVersion = format, WrapBudget = budget });

  // ---------------------------------------------------------------------------------------------
  // Any number of retired keys
  // ---------------------------------------------------------------------------------------------

  [Test]
  public async Task Keyring_OpensBodiesSealedUnderEveryRetainedKey_AndSealsUnderTheCurrentOneAsync() {
    var sealedUnderK1 = await _cipher(new LocalAesKeyWrapper("kek-1", _k1)).SealAsync("one"u8.ToArray());
    var sealedUnderK2 = await _cipher(new LocalAesKeyWrapper("kek-2", _k2)).SealAsync("two"u8.ToArray());
    var keyring = new RotatingAesKeyWrapper(new AesKeyEncryptionKey("kek-3", _k3),
      [new AesKeyEncryptionKey("kek-2", _k2), new AesKeyEncryptionKey("kek-1", _k1)]);
    var cipher = _cipher(keyring);

    var sealedNow = await cipher.SealAsync("three"u8.ToArray());

    await Assert.That((await cipher.OpenAsync(sealedUnderK1.Bytes, sealedUnderK1.Descriptor)).ToArray()).IsEquivalentTo("one"u8.ToArray())
      .Because("a body sealed two rotations ago still opens while its key is retained");
    await Assert.That((await cipher.OpenAsync(sealedUnderK2.Bytes, sealedUnderK2.Descriptor)).ToArray()).IsEquivalentTo("two"u8.ToArray());
    await Assert.That(sealedNow.Descriptor.KeyId).IsEqualTo("kek-3");
    await Assert.That(keyring.RetiredKeyIds).IsEquivalentTo(["kek-2", "kek-1"]);
  }

  [Test]
  public async Task Keyring_ABodyWhoseKeyIsGone_FailsNamingTheKeyIdAsync() {
    var sealedUnderK1 = await _cipher(new LocalAesKeyWrapper("kek-1", _k1)).SealAsync("one"u8.ToArray());
    var cipher = _cipher(new RotatingAesKeyWrapper(new AesKeyEncryptionKey("kek-3", _k3), [new AesKeyEncryptionKey("kek-2", _k2)]));

    var ex = await Assert.That(async () => await cipher.OpenAsync(sealedUnderK1.Bytes, sealedUnderK1.Descriptor))
      .Throws<CryptographicException>();
    await Assert.That(ex!.Message).Contains("'kek-1'");
    await Assert.That(ex.Message).Contains("'kek-2'");
  }

  [Test]
  public async Task Keyring_RejectsTwoKeysUnderOneIdAsync() {
    await Assert.That(() => new RotatingAesKeyWrapper(new AesKeyEncryptionKey("kek-3", _k3), [new AesKeyEncryptionKey("kek-3", _k2)]))
      .Throws<ArgumentException>();
    await Assert.That(() => new RotatingAesKeyWrapper(new AesKeyEncryptionKey("kek-3", _k3), [new AesKeyEncryptionKey("kek-1", _k1), new AesKeyEncryptionKey("kek-1", _k2)]))
      .Throws<ArgumentException>();
    await Assert.That(() => new RotatingAesKeyWrapper(new AesKeyEncryptionKey("kek-3", _k3), null!)).Throws<ArgumentNullException>();
    await Assert.That(() => new RotatingAesKeyWrapper(new AesKeyEncryptionKey("kek-3", _k3), [null!])).Throws<ArgumentException>();
    await Assert.That(() => new RotatingAesKeyWrapper(null!, [])).Throws<ArgumentNullException>();
  }

  // ---------------------------------------------------------------------------------------------
  // Settings
  // ---------------------------------------------------------------------------------------------

  private static ServiceProvider _fromSettings(Dictionary<string, string?> values) {
    var services = new ServiceCollection();
    services.AddWhizbangBodyCipherFromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
    return services.BuildServiceProvider();
  }

  [Test]
  public async Task Settings_RetiredKeysList_AndTheLegacyPreviousKey_AllOpenAsync() {
    var sealedUnderK1 = await _cipher(new LocalAesKeyWrapper("kek-1", _k1), format: 1).SealAsync("one"u8.ToArray());
    var sealedUnderK2 = await _cipher(new LocalAesKeyWrapper("kek-2", _k2), format: 1).SealAsync("two"u8.ToArray());
    await using var sp = _fromSettings(new() {
      ["Whizbang:BodyOffload:CipherName"] = "kv-test",
      ["Whizbang:BodyOffload:Cipher:KeyId"] = "kek-3",
      ["Whizbang:BodyOffload:Cipher:KeyEncryptionKey"] = Convert.ToBase64String(_k3),
      ["Whizbang:BodyOffload:Cipher:PreviousKeyId"] = "kek-2",
      ["Whizbang:BodyOffload:Cipher:PreviousKeyEncryptionKey"] = Convert.ToBase64String(_k2),
      ["Whizbang:BodyOffload:Cipher:RetiredKeys:0:KeyId"] = "kek-1",
      ["Whizbang:BodyOffload:Cipher:RetiredKeys:0:KeyEncryptionKey"] = Convert.ToBase64String(_k1),
    });
    var cipher = sp.GetRequiredKeyedService<IMessageBodyCipher>("kv-test");

    await Assert.That((await cipher.OpenAsync(sealedUnderK1.Bytes, sealedUnderK1.Descriptor)).ToArray()).IsEquivalentTo("one"u8.ToArray());
    await Assert.That((await cipher.OpenAsync(sealedUnderK2.Bytes, sealedUnderK2.Descriptor)).ToArray()).IsEquivalentTo("two"u8.ToArray());
    await Assert.That((await cipher.SealAsync("x"u8.ToArray())).Descriptor.FormatVersion).IsEqualTo(1)
      .Because("the settings default seals format 1, which every receiver opens");
  }

  [Test]
  public async Task Settings_SealFormatVersion2_SealsFormat2Async() {
    await using var sp = _fromSettings(new() {
      ["Whizbang:BodyOffload:CipherName"] = "kv-test",
      ["Whizbang:BodyOffload:Cipher:KeyId"] = "kek-3",
      ["Whizbang:BodyOffload:Cipher:KeyEncryptionKey"] = Convert.ToBase64String(_k3),
      ["Whizbang:BodyOffload:Cipher:SealFormatVersion"] = "2",
    });

    var sealedBody = await sp.GetRequiredKeyedService<IMessageBodyCipher>("kv-test").SealAsync("x"u8.ToArray());

    await Assert.That(sealedBody.Descriptor.FormatVersion).IsEqualTo(2);
  }

  [Test]
  public async Task Settings_SealFormatVersion1_SealsFormat1Async() {
    await using var sp = _fromSettings(new() {
      ["Whizbang:BodyOffload:CipherName"] = "kv-test",
      ["Whizbang:BodyOffload:Cipher:KeyId"] = "kek-3",
      ["Whizbang:BodyOffload:Cipher:KeyEncryptionKey"] = Convert.ToBase64String(_k3),
      ["Whizbang:BodyOffload:Cipher:SealFormatVersion"] = "1",
    });

    var sealedBody = await sp.GetRequiredKeyedService<IMessageBodyCipher>("kv-test").SealAsync("x"u8.ToArray());

    await Assert.That(sealedBody.Descriptor.FormatVersion).IsEqualTo(1);
  }

  [Test]
  [Arguments("RetiredKeys:0:KeyId", "kek-1", "RetiredKeys:0:KeyEncryptionKey")]
  [Arguments("RetiredKeys:0:KeyEncryptionKey", "AAAA", "RetiredKeys:0:KeyEncryptionKey")]
  [Arguments("RetiredKeys:0:KeyEncryptionKey", "__k1__", "RetiredKeys:0:KeyId")]
  [Arguments("RetiredKeys:0:KeyId", "kek-3", "RetiredKeys:0:KeyId")]
  [Arguments("SealFormatVersion", "3", "SealFormatVersion")]
  [Arguments("SealFormatVersion", "two", "SealFormatVersion")]
  public async Task Settings_Misconfigured_FailsAtStartupNamingTheSettingAsync(string key, string value, string named) {
    var values = new Dictionary<string, string?> {
      ["Whizbang:BodyOffload:CipherName"] = "kv-test",
      ["Whizbang:BodyOffload:Cipher:KeyId"] = "kek-3",
      ["Whizbang:BodyOffload:Cipher:KeyEncryptionKey"] = Convert.ToBase64String(_k3),
      [$"Whizbang:BodyOffload:Cipher:{key}"] = value == "__k1__" ? Convert.ToBase64String(_k1) : value,
    };
    if (key == "RetiredKeys:0:KeyId" && value == "kek-3") {
      values["Whizbang:BodyOffload:Cipher:RetiredKeys:0:KeyEncryptionKey"] = Convert.ToBase64String(_k1);
    }

    var ex = await Assert.That(() => _fromSettings(values)).Throws<InvalidOperationException>();
    await Assert.That(ex!.Message).Contains($"Whizbang:BodyOffload:Cipher:{named}");
  }

  [Test]
  public async Task Settings_ARetiredKeyIdThePreviousKeyAlreadyUses_FailsAtStartupAsync() {
    var ex = await Assert.That(() => _fromSettings(new() {
      ["Whizbang:BodyOffload:CipherName"] = "kv-test",
      ["Whizbang:BodyOffload:Cipher:KeyId"] = "kek-3",
      ["Whizbang:BodyOffload:Cipher:KeyEncryptionKey"] = Convert.ToBase64String(_k3),
      ["Whizbang:BodyOffload:Cipher:PreviousKeyId"] = "kek-2",
      ["Whizbang:BodyOffload:Cipher:PreviousKeyEncryptionKey"] = Convert.ToBase64String(_k2),
      ["Whizbang:BodyOffload:Cipher:RetiredKeys:0:KeyId"] = "kek-2",
      ["Whizbang:BodyOffload:Cipher:RetiredKeys:0:KeyEncryptionKey"] = Convert.ToBase64String(_k1),
    })).Throws<InvalidOperationException>();
    await Assert.That(ex!.Message).Contains("Whizbang:BodyOffload:Cipher:RetiredKeys:0:KeyId");
  }

  // ---------------------------------------------------------------------------------------------
  // Re-wrap under the current key
  // ---------------------------------------------------------------------------------------------

  [Test]
  public async Task Rewrap_MovesAFormat2DataKeyToTheCurrentKey_WithoutTouchingTheBody_SoTheRetiredKeyCanGoAsync() {
    var sealedUnderK1 = await _cipher(new LocalAesKeyWrapper("kek-1", _k1)).SealAsync("kept"u8.ToArray());
    var during = _cipher(new RotatingAesKeyWrapper(new AesKeyEncryptionKey("kek-2", _k2), [new AesKeyEncryptionKey("kek-1", _k1)]));

    var rewrapped = await during.RewrapAsync(sealedUnderK1.Descriptor);
    var after = _cipher(new LocalAesKeyWrapper("kek-2", _k2));
    var opened = await after.OpenAsync(sealedUnderK1.Bytes, rewrapped);

    await Assert.That(rewrapped.KeyId).IsEqualTo("kek-2");
    await Assert.That(rewrapped.Nonce.ToArray()).IsEquivalentTo(sealedUnderK1.Descriptor.Nonce.ToArray());
    await Assert.That(rewrapped with { KeyId = "kek-1", WrappedKey = sealedUnderK1.Descriptor.WrappedKey }).IsEqualTo(sealedUnderK1.Descriptor with { })
      .Because("only the key id and the wrapped key change");
    await Assert.That(opened.ToArray()).IsEquivalentTo("kept"u8.ToArray())
      .Because("the body's ciphertext is untouched and opens with the retired key gone");
  }

  [Test]
  public async Task Rewrap_ADescriptorAlreadyUnderTheCurrentKey_IsReturnedAsIsAsync() {
    var cipher = _cipher(new LocalAesKeyWrapper("kek-1", _k1));
    var sealedBody = await cipher.SealAsync("x"u8.ToArray());

    await Assert.That(await cipher.RewrapAsync(sealedBody.Descriptor)).IsSameReferenceAs(sealedBody.Descriptor);
  }

  [Test]
  public async Task Rewrap_AFormat1Descriptor_IsRefused_BecauseItsTagBindsTheKeyIdAsync() {
    var cipher = _cipher(new LocalAesKeyWrapper("kek-1", _k1), format: 1);
    var sealedBody = await cipher.SealAsync("x"u8.ToArray());
    var keyring = _cipher(new RotatingAesKeyWrapper(new AesKeyEncryptionKey("kek-2", _k2), [new AesKeyEncryptionKey("kek-1", _k1)]));

    var ex = await Assert.That(async () => await keyring.RewrapAsync(sealedBody.Descriptor)).Throws<NotSupportedException>();
    await Assert.That(ex!.Message).Contains("format 1");
  }

  [Test]
  public async Task Rewrap_ADescriptorOfAnotherCipher_OrAlteredOrUnderAMissingKey_FailsAsync() {
    var sealedUnderK1 = await _cipher(new LocalAesKeyWrapper("kek-1", _k1)).SealAsync("x"u8.ToArray());
    var keyring = _cipher(new RotatingAesKeyWrapper(new AesKeyEncryptionKey("kek-2", _k2), [new AesKeyEncryptionKey("kek-1", _k1)]));
    var withoutK1 = _cipher(new LocalAesKeyWrapper("kek-2", _k2));

    await Assert.That(async () => await keyring.RewrapAsync(sealedUnderK1.Descriptor with { CipherName = "other" })).Throws<CryptographicException>();
    await Assert.That(async () => await keyring.RewrapAsync(sealedUnderK1.Descriptor with { Algorithm = "AES-128-GCM" })).Throws<CryptographicException>();
    await Assert.That(async () => await withoutK1.RewrapAsync(sealedUnderK1.Descriptor)).Throws<CryptographicException>();
    await Assert.That(async () => await keyring.RewrapAsync(null!)).Throws<ArgumentNullException>();
  }

  // ---------------------------------------------------------------------------------------------
  // The 2^32 wrap budget
  // ---------------------------------------------------------------------------------------------

  [Test]
  public async Task Budget_TheLocalWrapperDeclaresTheRandomNonceLimit_AndAVaultWrapperNoneAsync() {
    IMessageBodyKeyWrapper local = new LocalAesKeyWrapper("kek-1", _k1);
    IMessageBodyKeyWrapper keyring = new RotatingAesKeyWrapper(new AesKeyEncryptionKey("kek-2", _k2), []);
    IMessageBodyKeyWrapper vault = new NoLimitWrapper();

    await Assert.That(local.WrapLimit).IsEqualTo(1L << 32)
      .Because("NIST SP 800-38D caps random 96-bit nonces at 2^32 invocations per key");
    await Assert.That(keyring.WrapLimit).IsEqualTo(1L << 32);
    await Assert.That(vault.WrapLimit).IsNull();
  }

  [Test]
  public async Task Budget_EverySealAndRewrapIsCountedAgainstTheKeyThatWrappedItAsync() {
    var budget = new MessageBodyKeyWrapBudget(new MessageBodyOffloadOptions());
    var sealedUnderK1 = await _cipher(new LocalAesKeyWrapper("kek-1", _k1), budget: budget).SealAsync("x"u8.ToArray());
    var keyring = _cipher(new RotatingAesKeyWrapper(new AesKeyEncryptionKey("kek-2", _k2), [new AesKeyEncryptionKey("kek-1", _k1)]), budget: budget);

    await keyring.SealAsync("y"u8.ToArray());
    await keyring.RewrapAsync(sealedUnderK1.Descriptor);

    var usage = budget.Snapshot().ToDictionary(u => u.KeyId);
    await Assert.That(usage["kek-1"].Wraps).IsEqualTo(1);
    await Assert.That(usage["kek-2"].Wraps).IsEqualTo(2);
    await Assert.That(usage["kek-2"].Limit).IsEqualTo(1L << 32);
    await Assert.That(usage["kek-2"].WrapAlgorithm).IsEqualTo(LocalAesKeyWrapper.WRAP_ALGORITHM);
  }

  [Test]
  public async Task Budget_RecordWrap_RejectsNoWrapperAsync() {
    await Assert.That(() => new MessageBodyKeyWrapBudget(new MessageBodyOffloadOptions()).RecordWrap(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Wiring_ABudgetTheCallerPasses_IsTheOneCountedAsync() {
    var own = new MessageBodyKeyWrapBudget(new MessageBodyOffloadOptions());
    var services = new ServiceCollection();
    services.AddWhizbangAesGcmBodyCipher("kv-a", _ => new LocalAesKeyWrapper("kek-a", _k1), new AesGcmEnvelopeCipherOptions { WrapBudget = own, SealFormatVersion = 2 });
    await using var sp = services.BuildServiceProvider();

    var sealedBody = await sp.GetRequiredKeyedService<IMessageBodyCipher>("kv-a").SealAsync("x"u8.ToArray());

    await Assert.That(sealedBody.Descriptor.FormatVersion).IsEqualTo(2);
    await Assert.That(own.Snapshot().Single().Wraps).IsEqualTo(1);
    await Assert.That(sp.GetRequiredService<MessageBodyKeyWrapBudget>().Snapshot()).IsEmpty();
  }

  [Test]
  public async Task Budget_AWrapperWithNoLimit_IsNotCountedAsync() {
    var budget = new MessageBodyKeyWrapBudget(new MessageBodyOffloadOptions());

    budget.RecordWrap(new NoLimitWrapper());

    await Assert.That(budget.Snapshot()).IsEmpty();
  }

  [Test]
  public async Task Health_BelowTheWarningFraction_IsOperational_AtIt_DegradedNamingTheKeyAsync() {
    var options = new MessageBodyOffloadOptions { KeyWrapBudgetWarningFraction = 0.5 };
    var budget = new MessageBodyKeyWrapBudget(options);
    var source = new MessageBodyKeyWrapBudgetHealthSource(budget);
    var smallKey = new FixedLimitWrapper("kek-small", limit: 4);

    budget.RecordWrap(smallKey);
    var below = await source.ReportAsync(CancellationToken.None);
    budget.RecordWrap(smallKey);
    var at = await source.ReportAsync(CancellationToken.None);

    await Assert.That(source.Component).IsEqualTo("offload-key-budget");
    await Assert.That(below.State).IsEqualTo(ComponentState.Operational);
    await Assert.That(at.State).IsEqualTo(ComponentState.Degraded);
    await Assert.That(at.Detail!).Contains("kek-small");
    await Assert.That(at.Detail!).Contains("rotate");
  }

  [Test]
  public async Task Health_TheDefaultWarningFraction_Is1In64_AndIsBoundFromSettingsAsync() {
    await Assert.That(new MessageBodyOffloadOptions().KeyWrapBudgetWarningFraction).IsEqualTo(1.0 / 64);

    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:BodyOffload:KeyWrapBudgetWarningFraction"] = "0.25",
    }).Build());
    services.AddWhizbangBodyOffload();
    await using var sp = services.BuildServiceProvider();

    await Assert.That(sp.GetRequiredService<IOptions<MessageBodyOffloadOptions>>().Value.KeyWrapBudgetWarningFraction).IsEqualTo(0.25);
  }

  [Test]
  public async Task Wiring_TheRegisteredCiphersCountIntoOneBudget_AndItsHealthSourceIsRegisteredAsync() {
    var services = new ServiceCollection();
    services.AddWhizbangBodyOffload();
    services.AddWhizbangAesGcmBodyCipher("kv-a", "kek-a", _k1);
    services.AddWhizbangBodyCipherFromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:BodyOffload:CipherName"] = "kv-b",
      ["Whizbang:BodyOffload:Cipher:KeyId"] = "kek-b",
      ["Whizbang:BodyOffload:Cipher:KeyEncryptionKey"] = Convert.ToBase64String(_k2),
    }).Build());
    await using var sp = services.BuildServiceProvider();

    await sp.GetRequiredKeyedService<IMessageBodyCipher>("kv-a").SealAsync("x"u8.ToArray());
    await sp.GetRequiredKeyedService<IMessageBodyCipher>("kv-b").SealAsync("x"u8.ToArray());

    var budget = sp.GetRequiredService<MessageBodyKeyWrapBudget>();
    await Assert.That(budget.Snapshot().Select(u => u.KeyId)).IsEquivalentTo(["kek-a", "kek-b"]);
    await Assert.That(sp.GetServices<IWhizbangHealthSource>().OfType<MessageBodyKeyWrapBudgetHealthSource>().Count()).IsEqualTo(1);
  }

  private sealed class NoLimitWrapper : IMessageBodyKeyWrapper {
    public string KeyId => "vault-key";
    public string WrapAlgorithm => "VAULT";
    public ValueTask<ReadOnlyMemory<byte>> WrapAsync(ReadOnlyMemory<byte> dataKey, ReadOnlyMemory<byte> associatedData, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public ValueTask<ReadOnlyMemory<byte>> UnwrapAsync(ReadOnlyMemory<byte> wrappedDataKey, string keyId, ReadOnlyMemory<byte> associatedData, CancellationToken cancellationToken = default) => throw new NotSupportedException();
  }

  private sealed class FixedLimitWrapper(string keyId, long limit) : IMessageBodyKeyWrapper {
    public string KeyId { get; } = keyId;
    public string WrapAlgorithm => "TEST";
    public long? WrapLimit { get; } = limit;
    public ValueTask<ReadOnlyMemory<byte>> WrapAsync(ReadOnlyMemory<byte> dataKey, ReadOnlyMemory<byte> associatedData, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public ValueTask<ReadOnlyMemory<byte>> UnwrapAsync(ReadOnlyMemory<byte> wrappedDataKey, string keyId, ReadOnlyMemory<byte> associatedData, CancellationToken cancellationToken = default) => throw new NotSupportedException();
  }
}

// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Whizbang.Core.Health;

namespace Whizbang.Core.Offloads;

/// <summary>
/// DI registration surface for body-store providers. Each
/// <see cref="IMessageBodyStore"/> implementation registers under a stable
/// provider name; the receive-side resolver looks up the matching store by
/// <see cref="MessageBodyClaim.ProviderName"/> when a claim arrives on the
/// wire.
/// </summary>
/// <docs>fundamentals/offloads/message-body-store</docs>
public static class OffloadServiceCollectionExtensions {

  /// <summary>
  /// Registers a body-store implementation as a keyed singleton under
  /// <paramref name="providerName"/>. Multiple providers can be registered
  /// with distinct names (e.g., <c>"azure-blob-prod"</c>,
  /// <c>"azure-blob-archive"</c>); the offload config picks one by name.
  /// </summary>
  /// <typeparam name="TStore">Concrete <see cref="IMessageBodyStore"/> implementation type. Must support construction from the DI container; if the impl wants the provider name injected, it accepts a <c>[ServiceKey] string</c> parameter.</typeparam>
  /// <param name="services">The service collection.</param>
  /// <param name="providerName">Stable identifier that the sender's claim and the receiver's resolver both reference. MUST be unique across registrations.</param>
  /// <returns>The service collection for chaining.</returns>
  /// <remarks>
  /// <para>
  /// Singleton lifetime: the same instance is reused across resolutions so
  /// providers that maintain expensive state (HTTP clients, connection
  /// pools, blob-service clients) construct once.
  /// </para>
  /// <para>
  /// Provider-project ergonomics: each provider project typically wraps
  /// this with a typed extension that takes its options
  /// (e.g., <c>AddWhizbangInMemoryOffload(name)</c>,
  /// <c>AddWhizbangAzureBlobOffload(name, opts =&gt; …)</c>) so consumers
  /// don't construct providers by hand.
  /// </para>
  /// </remarks>
  /// <tests>tests/Whizbang.Core.Tests/Offloads/AddWhizbangMessageBodyStoreTests.cs:AddWhizbangMessageBodyStore_RegistersByProviderName_ResolvesByNameAsync</tests>
  /// <tests>tests/Whizbang.Core.Tests/Offloads/AddWhizbangMessageBodyStoreTests.cs:AddWhizbangMessageBodyStore_TwoProviders_CoexistAndResolveByKeyAsync</tests>
  /// <tests>tests/Whizbang.Core.Tests/Offloads/AddWhizbangMessageBodyStoreTests.cs:AddWhizbangMessageBodyStore_SingletonLifetime_ReturnsSameInstanceAsync</tests>
  public static IServiceCollection AddWhizbangMessageBodyStore<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TStore>(
      this IServiceCollection services,
      string providerName) where TStore : class, IMessageBodyStore {
    ArgumentNullException.ThrowIfNull(services);
    ArgumentException.ThrowIfNullOrWhiteSpace(providerName);

    services.AddKeyedSingleton<IMessageBodyStore, TStore>(providerName);
    return services;
  }

  /// <summary>
  /// Registers a body cipher under <paramref name="cipherName"/> (issue #704). Name it in
  /// <see cref="MessageBodyOffloadOptions.CipherName"/> on the sender; register the same name on
  /// every receiver that rehydrates its claims.
  /// </summary>
  /// <typeparam name="TCipher">The cipher implementation; constructed by the container.</typeparam>
  /// <param name="services">The service collection.</param>
  /// <param name="cipherName">The name sender and receiver agree on.</param>
  /// <docs>fundamentals/offloads/message-body-store</docs>
  /// <tests>tests/Whizbang.Core.Tests/Offloads/BodyOffloadCipherTests.cs</tests>
  public static IServiceCollection AddWhizbangMessageBodyCipher<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TCipher>(
      this IServiceCollection services,
      string cipherName) where TCipher : class, IMessageBodyCipher {
    ArgumentNullException.ThrowIfNull(services);
    ArgumentException.ThrowIfNullOrWhiteSpace(cipherName);

    services.AddKeyedSingleton<IMessageBodyCipher, TCipher>(cipherName);
    return services;
  }

  /// <summary>
  /// Registers the built-in AES-256-GCM envelope cipher under <paramref name="cipherName"/> with a
  /// key wrapper resolved from the container (a vault-backed wrapper keeps the key encryption key
  /// out of the process; <see cref="LocalAesKeyWrapper"/> holds one the host supplies). Every wrap it
  /// makes is counted in the shared <see cref="MessageBodyKeyWrapBudget"/>.
  /// </summary>
  /// <param name="services">The service collection.</param>
  /// <param name="cipherName">The name sender and receiver agree on.</param>
  /// <param name="keyWrapper">Builds the key wrapper from the container.</param>
  /// <docs>fundamentals/offloads/message-body-store</docs>
  /// <tests>tests/Whizbang.Core.Tests/Offloads/BodyOffloadCipherTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Tests/Offloads/MessageBodyKeyringTests.cs:Wiring_TheRegisteredCiphersCountIntoOneBudget_AndItsHealthSourceIsRegisteredAsync</tests>
  public static IServiceCollection AddWhizbangAesGcmBodyCipher(
      this IServiceCollection services,
      string cipherName,
      Func<IServiceProvider, IMessageBodyKeyWrapper> keyWrapper)
    => services.AddWhizbangAesGcmBodyCipher(cipherName, keyWrapper, options: null);

  /// <summary>
  /// Registers the built-in AES-256-GCM envelope cipher under <paramref name="cipherName"/> with a key wrapper resolved
  /// from the container and the given seal format and open-only wrappers. Every wrap it makes is counted in the shared
  /// <see cref="MessageBodyKeyWrapBudget"/> unless <paramref name="options"/> names its own.
  /// </summary>
  /// <param name="services">The service collection.</param>
  /// <param name="cipherName">The name sender and receiver agree on.</param>
  /// <param name="keyWrapper">Builds the key wrapper from the container.</param>
  /// <param name="options">The seal format and any open-only wrappers; null for the defaults (format 1, none).</param>
  /// <docs>fundamentals/security/cryptography#descriptor-format</docs>
  /// <tests>tests/Whizbang.Core.Tests/Offloads/MessageBodyKeyringTests.cs:Wiring_ABudgetTheCallerPasses_IsTheOneCountedAsync</tests>
  public static IServiceCollection AddWhizbangAesGcmBodyCipher(
      this IServiceCollection services,
      string cipherName,
      Func<IServiceProvider, IMessageBodyKeyWrapper> keyWrapper,
      AesGcmEnvelopeCipherOptions? options) {
    ArgumentNullException.ThrowIfNull(services);
    ArgumentException.ThrowIfNullOrWhiteSpace(cipherName);
    ArgumentNullException.ThrowIfNull(keyWrapper);

    _addWrapBudget(services);
    // The service key is object? on .NET 10 and object on .NET 11, so the null-forgiving operator is required on the
    // net10.0 build and redundant on net11.0 (#2135). Remove the suppression with net10.0.
#pragma warning disable S8969
    services.AddKeyedSingleton<IMessageBodyCipher>(cipherName, (sp, key) => new AesGcmEnvelopeCipher((string)key!, keyWrapper(sp), _counted(sp, options)));
#pragma warning restore S8969
    return services;
  }

  /// <summary>
  /// Registers the built-in AES-256-GCM envelope cipher over a key encryption key the host
  /// supplies (32 bytes, from its secret store). Data keys are minted per body and travel wrapped.
  /// </summary>
  /// <param name="services">The service collection.</param>
  /// <param name="cipherName">The name sender and receiver agree on.</param>
  /// <param name="keyId">The identifier recorded on claims for this key encryption key.</param>
  /// <param name="keyEncryptionKey">The 32-byte key encryption key.</param>
  /// <docs>fundamentals/offloads/message-body-store</docs>
  /// <tests>tests/Whizbang.Core.Tests/Offloads/BodyOffloadCipherTests.cs</tests>
  public static IServiceCollection AddWhizbangAesGcmBodyCipher(
      this IServiceCollection services,
      string cipherName,
      string keyId,
      ReadOnlyMemory<byte> keyEncryptionKey) {
    var wrapper = new LocalAesKeyWrapper(keyId, keyEncryptionKey);
    return services.AddWhizbangAesGcmBodyCipher(cipherName, _ => wrapper);
  }

  // The caller's options (or the defaults) counting into the shared wrap budget.
  private static AesGcmEnvelopeCipherOptions _counted(IServiceProvider sp, AesGcmEnvelopeCipherOptions? options) =>
    new() {
      SealFormatVersion = options?.SealFormatVersion ?? MessageBodyCipherDescriptor.FORMAT_VERSION_1,
      OpenOnlyWrappers = options?.OpenOnlyWrappers ?? [],
      WrapBudget = options?.WrapBudget ?? sp.GetService<MessageBodyKeyWrapBudget>(),
    };

  // One budget per container, read by the offload-key-budget health component.
  private static void _addWrapBudget(IServiceCollection services) {
    services.TryAddSingleton(static sp => new MessageBodyKeyWrapBudget(
      sp.GetService<Microsoft.Extensions.Options.IOptions<MessageBodyOffloadOptions>>()?.Value ?? new MessageBodyOffloadOptions()));
    services.AddWhizbangHealthSource<MessageBodyKeyWrapBudgetHealthSource>();
  }

  // The configuration section the settings-driven cipher reads; the same section the Azure Blob
  // helper binds MessageBodyOffloadOptions from.
  private const string BODY_OFFLOAD_SECTION = "Whizbang:BodyOffload";

  private const string CIPHER_NAME_KEY = "CipherName";
  private const string CIPHER_SECTION = "Cipher";
  private const string KEY_ID_KEY = "KeyId";
  private const string KEY_KEY = "KeyEncryptionKey";
  private const string PREVIOUS_KEY_ID_KEY = "PreviousKeyId";
  private const string PREVIOUS_KEY_KEY = "PreviousKeyEncryptionKey";
  private const string RETIRED_KEYS_SECTION = "RetiredKeys";
  private const string SEAL_FORMAT_VERSION_KEY = "SealFormatVersion";
  private const int KEY_ENCRYPTION_KEY_BYTES = 32;

  /// <summary>
  /// Registers the built-in AES-256-GCM body cipher from settings alone and names it on
  /// <see cref="MessageBodyOffloadOptions"/>, so every offloaded body is sealed without consumer code.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Reads <c>Whizbang:BodyOffload:CipherName</c> and the <c>Whizbang:BodyOffload:Cipher</c>
  /// subsection: <c>KeyId</c> (the rotation label recorded on every claim), <c>KeyEncryptionKey</c>
  /// (32 bytes, base64), and during a rotation window <c>PreviousKeyId</c> with
  /// <c>PreviousKeyEncryptionKey</c>, which open bodies sealed before the rotation through
  /// <see cref="RotatingAesKeyWrapper"/>. Without a cipher name nothing is registered and bodies are
  /// stored as serialized, exactly as before.
  /// </para>
  /// <para>
  /// Misconfiguration throws at startup and names the setting. A cipher that silently did not engage
  /// would store plaintext under a sealed label, which is the failure this exists to prevent.
  /// </para>
  /// </remarks>
  /// <docs>fundamentals/offloads/message-body-store#cipher-from-settings</docs>
  /// <tests>tests/Whizbang.Core.Tests/Offloads/BodyCipherFromConfigurationTests.cs</tests>
  /// <tests>tests/Whizbang.Storage.AzureBlob.Tests/AzureBlobOffloadFromConfigurationTests.cs</tests>
  /// <exception cref="InvalidOperationException">A cipher is named but its key settings are absent or invalid.</exception>
  public static IServiceCollection AddWhizbangBodyCipherFromConfiguration(
      this IServiceCollection services,
      IConfiguration configuration) {
    ArgumentNullException.ThrowIfNull(services);
    ArgumentNullException.ThrowIfNull(configuration);

    if (_cipherFromConfiguration(configuration) is not { } cipher) {
      return services;
    }
    services.AddWhizbangAesGcmBodyCipher(cipher.Name, _ => cipher.Wrapper, new AesGcmEnvelopeCipherOptions { SealFormatVersion = cipher.SealFormatVersion });
    services.Configure<MessageBodyOffloadOptions>(opts => opts.CipherName = cipher.Name);
    return services;
  }

  /// <summary>
  /// The settings-driven cipher of <see cref="AddWhizbangBodyCipherFromConfiguration(IServiceCollection, IConfiguration)"/>,
  /// read from the host's configuration when the container is built rather than when services are registered (#2502), for a
  /// registration that runs before configuration can be read, such as a storage package that activates itself. The
  /// cipher <c>Whizbang:BodyOffload:CipherName</c> names resolves by that name; any other name resolves to nothing, so a
  /// cipher registered in code under its own name is never shadowed.
  /// </summary>
  /// <param name="services">The service collection.</param>
  /// <returns>The service collection.</returns>
  /// <docs>fundamentals/offloads/message-body-store#cipher-from-settings</docs>
  /// <tests>tests/Whizbang.Core.Tests/Offloads/BodyCipherFromConfigurationTests.cs:FromTheHostsConfiguration_ResolvesTheNamedCipher_AndNothingElseAsync</tests>
  /// <exception cref="InvalidOperationException">When resolved: a cipher is named but its key settings are absent or invalid.</exception>
  public static IServiceCollection AddWhizbangBodyCipherFromConfiguration(this IServiceCollection services) {
    ArgumentNullException.ThrowIfNull(services);
    _addWrapBudget(services);
    // The service key is object? on .NET 10 and object on .NET 11 (#2135); see AddWhizbangAesGcmBodyCipher.
#pragma warning disable S8969
    services.TryAddEnumerable(ServiceDescriptor.KeyedSingleton<IMessageBodyCipher, AesGcmEnvelopeCipher>(KeyedService.AnyKey,
      (sp, key) => sp.GetService<IConfiguration>() is { } configuration && _cipherFromConfiguration(configuration) is { } cipher
        && string.Equals(cipher.Name, key as string, StringComparison.Ordinal)
          ? new AesGcmEnvelopeCipher(cipher.Name, cipher.Wrapper, _counted(sp, new AesGcmEnvelopeCipherOptions { SealFormatVersion = cipher.SealFormatVersion }))
          : null!));
#pragma warning restore S8969
    return services;
  }

  // The cipher Whizbang:BodyOffload names, with its keyring and seal format, or null when none is named.
  private static (string Name, RotatingAesKeyWrapper Wrapper, int SealFormatVersion)? _cipherFromConfiguration(IConfiguration configuration) {
    var bodyOffload = configuration.GetSection(BODY_OFFLOAD_SECTION);
    var cipherName = bodyOffload[CIPHER_NAME_KEY];
    if (string.IsNullOrWhiteSpace(cipherName)) {
      return null;
    }

    var cipher = bodyOffload.GetSection(CIPHER_SECTION);
    var keyId = _requiredSetting(cipher, KEY_ID_KEY);
    var key = _keyMaterial(cipher, KEY_KEY, required: true)!.Value;
    var retired = new List<AesKeyEncryptionKey>();
    var previousKeyId = cipher[PREVIOUS_KEY_ID_KEY];
    var previousKey = _keyMaterial(cipher, PREVIOUS_KEY_KEY, required: false);
    _addRetired(retired, keyId, previousKeyId, previousKey, PREVIOUS_KEY_ID_KEY, PREVIOUS_KEY_KEY);
    foreach (var index in cipher.GetSection(RETIRED_KEYS_SECTION).GetChildren().Select(static entry => entry.Key)) {
      var idKey = $"{RETIRED_KEYS_SECTION}:{index}:{KEY_ID_KEY}";
      var materialKey = $"{RETIRED_KEYS_SECTION}:{index}:{KEY_KEY}";
      _addRetired(retired, keyId, cipher[idKey], _keyMaterial(cipher, materialKey, required: false), idKey, materialKey);
    }

    return (cipherName, new RotatingAesKeyWrapper(new AesKeyEncryptionKey(keyId, key), retired), _sealFormatVersion(cipher));
  }

  // A retired key from settings: both halves or neither, and an id no other key uses.
  private static void _addRetired(List<AesKeyEncryptionKey> retired, string currentKeyId, string? id, ReadOnlyMemory<byte>? material, string idSetting, string materialSetting) {
    if (string.IsNullOrWhiteSpace(id) != (material is null)) {
      var missing = material is null ? materialSetting : idSetting;
      throw new InvalidOperationException(
        $"{BODY_OFFLOAD_SECTION}:{CIPHER_SECTION}:{missing} is not configured. A retired key needs both its key id and its key encryption key, or neither.");
    }
    if (material is null) {
      return;
    }
    if (string.Equals(id, currentKeyId, StringComparison.Ordinal) || retired.Exists(k => string.Equals(k.KeyId, id, StringComparison.Ordinal))) {
      throw new InvalidOperationException(
        $"{BODY_OFFLOAD_SECTION}:{CIPHER_SECTION}:{idSetting} is '{id}', which another configured key already uses; two keys under one label would make every claim's key id ambiguous.");
    }
    retired.Add(new AesKeyEncryptionKey(id!, material.Value));
  }

  private static int _sealFormatVersion(IConfiguration cipher) {
    var value = cipher[SEAL_FORMAT_VERSION_KEY];
    if (string.IsNullOrWhiteSpace(value)) {
      return MessageBodyCipherDescriptor.FORMAT_VERSION_1;
    }
    return int.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var version)
        && version is MessageBodyCipherDescriptor.FORMAT_VERSION_1 or MessageBodyCipherDescriptor.FORMAT_VERSION_2
      ? version
      : throw new InvalidOperationException(
        $"{BODY_OFFLOAD_SECTION}:{CIPHER_SECTION}:{SEAL_FORMAT_VERSION_KEY} is '{value}'; it must be {MessageBodyCipherDescriptor.FORMAT_VERSION_1} or {MessageBodyCipherDescriptor.FORMAT_VERSION_2}. Use 2 once every receiver runs a release that reads it.");
  }

  private static string _requiredSetting(IConfiguration cipher, string key) {
    var value = cipher[key];
    if (string.IsNullOrWhiteSpace(value)) {
      throw new InvalidOperationException(
        $"{BODY_OFFLOAD_SECTION}:{CIPHER_SECTION}:{key} is not configured, but {BODY_OFFLOAD_SECTION}:{CIPHER_NAME_KEY} names a cipher. A named cipher without a key would store plaintext under a sealed label.");
    }
    return value;
  }

  private static ReadOnlyMemory<byte>? _keyMaterial(IConfiguration cipher, string key, bool required) {
    var value = cipher[key];
    if (string.IsNullOrWhiteSpace(value)) {
      return required ? throw new InvalidOperationException(
          $"{BODY_OFFLOAD_SECTION}:{CIPHER_SECTION}:{key} is not configured, but {BODY_OFFLOAD_SECTION}:{CIPHER_NAME_KEY} names a cipher. Provide a 32 bytes AES-256 key encryption key, base64 encoded (openssl rand -base64 32).")
        : null;
    }
    byte[] bytes;
    try {
      bytes = Convert.FromBase64String(value);
    } catch (FormatException ex) {
      throw new InvalidOperationException(
        $"{BODY_OFFLOAD_SECTION}:{CIPHER_SECTION}:{key} is not valid base64. Provide a 32 bytes AES-256 key encryption key, base64 encoded (openssl rand -base64 32).", ex);
    }
    if (bytes.Length != KEY_ENCRYPTION_KEY_BYTES) {
      throw new InvalidOperationException(
        $"{BODY_OFFLOAD_SECTION}:{CIPHER_SECTION}:{key} decodes to {bytes.Length} bytes; the key encryption key must be {KEY_ENCRYPTION_KEY_BYTES} bytes (AES-256), base64 encoded (openssl rand -base64 32).");
    }
    return bytes;
  }

  /// <summary>
  /// Registers a post-serialize hook in the publish pipeline. The chain
  /// is built at <see cref="PostSerializeHookChain"/> construction from
  /// all registered <see cref="IPostSerializeHook"/> instances ordered by
  /// <see cref="IPostSerializeHook.Order"/>.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Tests/Offloads/PostSerializeHookChainTests.cs</tests>
  public static IServiceCollection AddWhizbangPostSerializeHook<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] THook>(
      this IServiceCollection services) where THook : class, IPostSerializeHook {
    ArgumentNullException.ThrowIfNull(services);
    // Once per hook type (#2502): an offload a provider activated from its settings and an explicit call both register
    // the body-offload hook, and a second copy would offload a body twice.
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IPostSerializeHook, THook>());
    services.TryAddSingleton<PostSerializeHookChain>();
    return services;
  }

  /// <summary>
  /// Convenience: register the built-in body-offload hook (claim-check
  /// pattern) along with the options binding. Use alongside
  /// <see cref="AddWhizbangMessageBodyStore{TStore}"/> and
  /// <c>services.Configure&lt;MessageBodyOffloadOptions&gt;(...)</c>;
  /// without a configured ProviderName the hook is a no-op (pass-through).
  /// </summary>
  /// <tests>tests/Whizbang.Core.Tests/Offloads/BodyOffloadPostSerializeHookTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Offloads/UnsealedOffloadStartupWarningTests.cs</tests>
  public static IServiceCollection AddWhizbangBodyOffload(this IServiceCollection services) {
    ArgumentNullException.ThrowIfNull(services);
    // AddOptions registers IOptions/IOptionsMonitor/IOptionsSnapshot for the
    // type even when no Configure is called — defaults still resolve.
    services.AddOptions<MessageBodyOffloadOptions>();
    // Every Whizbang:BodyOffload knob, applied after any code callback, whatever the provider. A host
    // with no configuration of its own gets an empty one, so the binder keeps the code values.
    services.TryAddSingleton<IConfiguration>(_ => new ConfigurationBuilder().Build());
    services.TryAddEnumerable(ServiceDescriptor.Singleton<
      Microsoft.Extensions.Options.IPostConfigureOptions<MessageBodyOffloadOptions>, MessageBodyOffloadOptionsPostConfigure>());
    // Every wrap a built-in cipher makes is counted against its key's limit (#2792).
    _addWrapBudget(services);
    // Encryption is opt-in; a store with no cipher is announced once at start.
    services.TryAddEnumerable(ServiceDescriptor.Singleton<
      Microsoft.Extensions.Hosting.IHostedService, UnsealedOffloadStartupWarning>());
    return services.AddWhizbangPostSerializeHook<BodyOffloadPostSerializeHook>();
  }
}

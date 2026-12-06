// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Options;

namespace Whizbang.Core.Addressing;

/// <summary>
/// Addressed delivery's settings (#2847), bound from <c>Whizbang:AddressedDelivery</c>. The consumer directory and
/// stamping are on by default (D7): they change no delivery, since a subscription keeps its current rules until it is
/// switched to Addressed mode.
/// </summary>
/// <docs>messaging/addressed-delivery#configuration</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Addressing/AddressedDeliveryOptionsTests.cs</tests>
public sealed class AddressedDeliveryOptions {
#pragma warning disable CA1707 // Repo style: public const fields are ALL_CAPS_SNAKE per editorconfig.
  /// <summary>The configuration section.</summary>
  public const string SECTION = "Whizbang:AddressedDelivery";
#pragma warning restore CA1707

  /// <summary>Whether this service takes part in the handshake, keeps the consumer directory and stamps what it
  /// publishes. Default <see langword="true"/>.</summary>
  public bool Enabled { get; set; } = true;

  /// <summary>Seconds a starting process waits to hear each entry its directory held at start before it addresses what
  /// it publishes; also how long a retire call waits for confirmations, and the least time between two requests to one
  /// peer to redo an exchange. Default 30.</summary>
  public int HandshakeTimeoutSeconds { get; set; } = 30;

  /// <summary>Minutes a type no live instance keeps any more stays in this service's set. Default 15, which covers a
  /// rolling deploy followed by a rollback.</summary>
  public int ShrinkDwellMinutes { get; set; } = 15;

  /// <summary>Seconds a runtime registration change waits for further changes before the new set is sent. Default 2.</summary>
  public int ChangeDebounceSeconds { get; set; } = 2;

  /// <summary>The largest keep set, in bytes, before the largest namespaces are sent whole instead of type by type (and
  /// the set is marked incomplete). Default 131072.</summary>
  public int MaxKeepSetBytes { get; set; } = 131_072;

  /// <summary>The handshake timeout.</summary>
  public TimeSpan HandshakeTimeout => TimeSpan.FromSeconds(HandshakeTimeoutSeconds);

  /// <summary>The shrink dwell.</summary>
  public TimeSpan ShrinkDwell => TimeSpan.FromMinutes(ShrinkDwellMinutes);

  /// <summary>The change debounce.</summary>
  public TimeSpan ChangeDebounce => TimeSpan.FromSeconds(ChangeDebounceSeconds);
}

/// <summary>Refuses addressed-delivery settings that cannot work, naming the key.</summary>
/// <docs>messaging/addressed-delivery#configuration</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Addressing/AddressedDeliveryOptionsTests.cs:Validator_RefusesANonPositiveValue_NamingTheKeyAsync</tests>
public sealed class AddressedDeliveryOptionsValidator : IValidateOptions<AddressedDeliveryOptions> {
  private const int MIN_KEEP_SET_BYTES = 1024;

  /// <inheritdoc />
  public ValidateOptionsResult Validate(string? name, AddressedDeliveryOptions options) {
    ArgumentNullException.ThrowIfNull(options);
    var failures = new List<string>();
    _positive(failures, nameof(options.HandshakeTimeoutSeconds), options.HandshakeTimeoutSeconds, 1);
    _positive(failures, nameof(options.ShrinkDwellMinutes), options.ShrinkDwellMinutes, 0);
    _positive(failures, nameof(options.ChangeDebounceSeconds), options.ChangeDebounceSeconds, 0);
    _positive(failures, nameof(options.MaxKeepSetBytes), options.MaxKeepSetBytes, MIN_KEEP_SET_BYTES);
    return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
  }

  private static void _positive(List<string> failures, string key, int value, int minimum) {
    if (value < minimum) {
      failures.Add($"{AddressedDeliveryOptions.SECTION}:{key} is {value}; it must be at least {minimum}.");
    }
  }
}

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

  /// <summary>Whether this service advertises what it consumes, keeps the consumer directory and stamps what it
  /// publishes. Default <see langword="true"/>.</summary>
  public bool Enabled { get; set; } = true;

  /// <summary>Seconds between advertisements when nothing changes, and between directory reloads. Default 60.</summary>
  public int AdvertiseIntervalSeconds { get; set; } = 60;

  /// <summary>How many advertisement intervals without hearing any advertisement make the directory stalled (so every
  /// publish is broadcast), and how long a starting process waits to hear each live entry. Default 3.</summary>
  public int FreshnessIntervals { get; set; } = 3;

  /// <summary>Minutes a type no live instance keeps any more stays in this service's advertisement. Default 15, which
  /// covers a rolling deploy followed by a rollback.</summary>
  public int ShrinkDwellMinutes { get; set; } = 15;

  /// <summary>Seconds a change to what this instance keeps waits for further changes before it is advertised.
  /// Default 2.</summary>
  public int ChangeDebounceSeconds { get; set; } = 2;

  /// <summary>The largest advertisement, in bytes, before the largest namespaces are advertised whole instead of type by
  /// type (and the advertisement is marked incomplete). Default 131072.</summary>
  public int MaxAdvertisementBytes { get; set; } = 131_072;

  /// <summary>Whether an entry silent for <see cref="RetireAfterDays"/> is retired automatically. Default
  /// <see langword="false"/> (D3): silence never shrinks an entry unless this is opted into.</summary>
  public bool AutomaticRetirement { get; set; }

  /// <summary>Days of silence before automatic retirement removes an entry. Default 7.</summary>
  public int RetireAfterDays { get; set; } = 7;

  /// <summary>The advertisement interval.</summary>
  public TimeSpan AdvertiseInterval => TimeSpan.FromSeconds(AdvertiseIntervalSeconds);

  /// <summary>The freshness window: <see cref="FreshnessIntervals"/> advertisement intervals.</summary>
  public TimeSpan Freshness => TimeSpan.FromSeconds((long)AdvertiseIntervalSeconds * FreshnessIntervals);

  /// <summary>The shrink dwell.</summary>
  public TimeSpan ShrinkDwell => TimeSpan.FromMinutes(ShrinkDwellMinutes);

  /// <summary>The change debounce.</summary>
  public TimeSpan ChangeDebounce => TimeSpan.FromSeconds(ChangeDebounceSeconds);

  /// <summary>The silence after which automatic retirement removes an entry.</summary>
  public TimeSpan RetireAfter => TimeSpan.FromDays(RetireAfterDays);
}

/// <summary>Refuses addressed-delivery settings that cannot work, naming the key.</summary>
/// <docs>messaging/addressed-delivery#configuration</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Addressing/AddressedDeliveryOptionsTests.cs:Validator_RefusesANonPositiveValue_NamingTheKeyAsync</tests>
public sealed class AddressedDeliveryOptionsValidator : IValidateOptions<AddressedDeliveryOptions> {
  private const int MIN_ADVERTISEMENT_BYTES = 1024;

  /// <inheritdoc />
  public ValidateOptionsResult Validate(string? name, AddressedDeliveryOptions options) {
    ArgumentNullException.ThrowIfNull(options);
    var failures = new List<string>();
    _positive(failures, nameof(options.AdvertiseIntervalSeconds), options.AdvertiseIntervalSeconds, 1);
    _positive(failures, nameof(options.FreshnessIntervals), options.FreshnessIntervals, 1);
    _positive(failures, nameof(options.ShrinkDwellMinutes), options.ShrinkDwellMinutes, 0);
    _positive(failures, nameof(options.ChangeDebounceSeconds), options.ChangeDebounceSeconds, 0);
    _positive(failures, nameof(options.MaxAdvertisementBytes), options.MaxAdvertisementBytes, MIN_ADVERTISEMENT_BYTES);
    _positive(failures, nameof(options.RetireAfterDays), options.RetireAfterDays, 1);
    return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
  }

  private static void _positive(List<string> failures, string key, int value, int minimum) {
    if (value < minimum) {
      failures.Add($"{AddressedDeliveryOptions.SECTION}:{key} is {value}; it must be at least {minimum}.");
    }
  }
}

// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;

namespace Whizbang.Core.DataProtection;

/// <summary>How a service follows the key store's erasure feed, bound from <c>Whizbang:DataProtection:Erasure</c> (#2980).</summary>
/// <docs>fundamentals/security/subject-data-protection#configuration</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectErasureFollowerTests.cs</tests>
public sealed class SubjectErasureFollowerOptions {
  /// <summary>The configuration section.</summary>
  public const string SECTION = "Whizbang:DataProtection:Erasure";

  /// <summary>
  /// How often each instance asks the key store for new erasures (<c>Whizbang:DataProtection:Erasure:PollInterval</c>,
  /// default 30 seconds). A <see cref="SubjectErasedSignal"/> from another instance wakes it at once; the poll is what
  /// a service relies on when no signal reaches it, and it bounds how long a key destroyed elsewhere stays cached here.
  /// </summary>
  public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(30);

  /// <summary>How many feed entries one read takes (<c>Whizbang:DataProtection:Erasure:BatchSize</c>, default 100).</summary>
  public int BatchSize { get; set; } = 100;

  /// <summary>The options <paramref name="configuration"/> sets, the defaults for what it leaves out.</summary>
  /// <param name="configuration">The configuration, or <see langword="null"/>.</param>
  /// <returns>The options.</returns>
  /// <exception cref="InvalidOperationException">A value is not a positive time span or count.</exception>
  public static SubjectErasureFollowerOptions Read(IConfiguration? configuration) {
    var options = new SubjectErasureFollowerOptions();
    if (configuration?[POLL_INTERVAL_KEY] is { } interval) {
      options.PollInterval = TimeSpan.TryParse(interval, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
        && parsed > TimeSpan.Zero
        ? parsed
        : throw new InvalidOperationException($"{POLL_INTERVAL_KEY} is '{interval}', which is not a positive time span.");
    }
    if (configuration?[BATCH_SIZE_KEY] is { } batch) {
      options.BatchSize = int.TryParse(batch, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var size)
        && size > 0
        ? size
        : throw new InvalidOperationException($"{BATCH_SIZE_KEY} is '{batch}', which is not a positive count.");
    }
    return options;
  }

  private const string POLL_INTERVAL_KEY = SECTION + ":" + nameof(PollInterval);
  private const string BATCH_SIZE_KEY = SECTION + ":" + nameof(BatchSize);
}

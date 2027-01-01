// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Testing.Containers;

/// <summary>How a test fixture gets its RabbitMQ virtual host (<see cref="RabbitMqTestVirtualHost"/>).</summary>
/// <docs>contributors/testing/test-infrastructure</docs>
/// <tests>tests/Whizbang.Testing.Tests/Containers/RabbitMqTestVirtualHostTests.cs</tests>
public sealed record RabbitMqTestVirtualHostOptions {
  /// <summary>
  /// Opts out: the fixture runs on the broker's default virtual host, and disposing deletes nothing. For a suite that
  /// tests the default virtual host itself; on a broker other suites share, it reads what they send and leaves what it
  /// declares behind.
  /// </summary>
  /// <tests>tests/Whizbang.Testing.Tests/Containers/RabbitMqTestVirtualHostTests.cs:OptOut_UsesTheDefaultVirtualHostAndTouchesNothingAsync</tests>
  public bool UseDefaultVirtualHost { get; init; }

  /// <summary>
  /// How old a virtual host an earlier run left behind must be before this run removes it. Default: 6 hours, longer than
  /// any test run, so a host another run still uses is never taken for a leftover.
  /// </summary>
  /// <tests>tests/Whizbang.Testing.Tests/Containers/RabbitMqTestVirtualHostTests.cs:RemoveAbandoned_DeletesOnlyOldIdleHostsOfItsOwnAsync</tests>
  public TimeSpan StaleAfter { get; init; } = TimeSpan.FromHours(6);

  /// <summary>The clock creation times are written and compared on.</summary>
  internal TimeProvider Clock { get; init; } = TimeProvider.System;

  /// <summary>Where what could not be deleted is written.</summary>
  internal TextWriter Log { get; init; } = Console.Out;
}

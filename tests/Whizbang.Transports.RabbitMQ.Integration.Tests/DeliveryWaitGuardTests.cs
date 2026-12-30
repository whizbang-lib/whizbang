// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Transports.RabbitMQ.Integration.Tests;

/// <summary>
/// #3401: a wait for a broker delivery decides its outcome on the delivery signal, never on how fast the machine is. A
/// wait given its own fixed span (fifteen seconds here, five there) failed a correct delivery on a loaded machine, the
/// same shape as the setup flake. Every delivery wait in this project waits under
/// <see cref="RabbitMqTestBroker.DeliveryHangGuard"/>, and a test that waits sits under
/// <see cref="RabbitMqTestBroker.TEST_HANG_GUARD_MILLISECONDS"/>, so only a delivery that never comes reaches either.
/// </summary>
/// <code-under-test>tests/Whizbang.Transports.RabbitMQ.Integration.Tests/RabbitMqTestBroker.cs</code-under-test>
public partial class DeliveryWaitGuardTests {
  // A wait or a cancellation given a span of its own rather than the shared hang guard.
  [GeneratedRegex(@"(?:\.WaitAsync|\.CancelAfter|WaitForInboxAsync)\([^;]*TimeSpan\.From(?:Milliseconds|Seconds|Minutes)\(")]
  private static partial Regex _fixedSpanWait();

  // A wait handed any span but the shared hang guard, such as one kept in a field of the fixture.
  [GeneratedRegex(@"\.WaitAsync\((?!\s*(?:RabbitMqTestBroker\.DeliveryHangGuard|cancellationToken)\s*[,)])")]
  private static partial Regex _waitOnAnotherSpan();

  // A connection to the broker made by the fixture rather than through the transport's own retry.
  [GeneratedRegex(@"\bnew\s+ConnectionFactory\b")]
  private static partial Regex _ownConnectionFactory();

  // A subscription made once, rather than again when the broker does not answer in time.
  [GeneratedRegex(@"\.Subscribe(?:Batch)?Async\(")]
  private static partial Regex _subscribeOnce();

  // A test limit below the one that waits are held to.
  [GeneratedRegex(@"\[Timeout\(([\d_]+)\)\]")]
  private static partial Regex _numericTestLimit();

  [Test]
  public async Task EveryDeliveryWait_WaitsUnderTheSharedHangGuard_NotASpanOfItsOwnAsync() {
    var offenders = _sources()
      .SelectMany(file => File.ReadLines(file).Select((text, index) => (file, line: index + 1, text)))
      .Where(l => _fixedSpanWait().IsMatch(l.text))
      .Select(l => $"{Path.GetFileName(l.file)}:{l.line}")
      .ToList();

    await Assert.That(offenders).IsEmpty()
      .Because("a fixed span decides a delivery wait by how loaded the machine is; wait under RabbitMqTestBroker.DeliveryHangGuard");
  }

  [Test]
  public async Task EveryTestThatWaitsOnADelivery_HasALimitAboveTheHangGuardAsync() {
    var offenders = _sources()
      .Where(file => File.ReadAllText(file).Contains(nameof(RabbitMqTestBroker.DeliveryHangGuard), StringComparison.Ordinal))
      .SelectMany(file => _numericTestLimit().Matches(File.ReadAllText(file))
        .Where(m => int.Parse(m.Groups[1].Value.Replace("_", "", StringComparison.Ordinal), System.Globalization.CultureInfo.InvariantCulture)
          < RabbitMqTestBroker.TEST_HANG_GUARD_MILLISECONDS)
        .Select(m => $"{Path.GetFileName(file)}: {m.Value}"))
      .ToList();

    await Assert.That(offenders).IsEmpty()
      .Because("a test limit below the hang guard decides the wait before the delivery does");
  }

  [Test]
  public async Task EveryWaitGivenASpan_IsGivenTheSharedHangGuard_NotOneKeptByTheFixtureAsync() {
    var offenders = _offendingLines(_waitOnAnotherSpan());
    await Assert.That(offenders).IsEmpty()
      .Because("a span kept by the fixture decides a delivery wait by how loaded the machine is; wait under RabbitMqTestBroker.DeliveryHangGuard");
  }

  [Test]
  public async Task EveryFixture_ConnectsThroughTheTransportsRetry_NotAConnectionFactoryOfItsOwnAsync() {
    var offenders = _offendingLines(_ownConnectionFactory());
    await Assert.That(offenders).IsEmpty()
      .Because("a broker that is slow to accept a connection fails a fixture's own single attempt; connect with RabbitMqTestBroker.ConnectAsync");
  }

  [Test]
  public async Task EveryFixture_SubscribesAgainWhenTheBrokerDoesNotAnswer_NotOnceAsync() {
    var offenders = _offendingLines(_subscribeOnce());
    await Assert.That(offenders).IsEmpty()
      .Because("a broker that is slow to answer a declare fails a single subscribe; subscribe with RabbitMqTestBroker.SubscribeRetryingTimeoutsAsync");
  }

  private static List<string> _offendingLines(Regex pattern) =>
    _sources()
      .SelectMany(file => File.ReadLines(file).Select((text, index) => (file, line: index + 1, text)))
      .Where(l => pattern.IsMatch(l.text))
      .Select(l => $"{Path.GetFileName(l.file)}:{l.line}")
      .ToList();

  private static IEnumerable<string> _sources() =>
    Directory.EnumerateFiles(
        Path.Combine(_findRepoRoot(), "tests", "Whizbang.Transports.RabbitMQ.Integration.Tests"), "*.cs", SearchOption.TopDirectoryOnly)
      .Where(file => Path.GetFileName(file) is not (nameof(DeliveryWaitGuardTests) + ".cs")
        and not "RabbitMQConnectionRetryTests.cs"
        and not (nameof(RabbitMqTestBroker) + ".cs"));

  private static string _findRepoRoot() {
    var dir = AppContext.BaseDirectory;
    while (!Directory.Exists(Path.Combine(dir, "src", "Whizbang.Core"))) {
      dir = Path.GetDirectoryName(dir) ?? throw new InvalidOperationException("The repository root was not found above " + AppContext.BaseDirectory);
    }
    return dir;
  }
}

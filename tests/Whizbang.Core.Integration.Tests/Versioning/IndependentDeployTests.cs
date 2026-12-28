// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Core.Integration.Tests.Versioning;

/// <summary>
/// Two services on different builds of one contracts assembly exchange every message, as separate processes (#3370).
/// Each case holds the whole outcome as it is today: what was sent, the type name and payload that were stored, and
/// whether the message was handled, refused or discarded. The cases named as known gaps are wrong, and each names the
/// issue that will change it: when that issue lands its cases fail here, and their expectation is then corrected.
/// </summary>
/// <remarks>
/// The hosts read a delivery as the Azure Service Bus and RabbitMQ transports do, into the typed envelope the reader
/// resolves. They keep the inbox in memory, so what a database stores of a discarded message is not covered here.
/// </remarks>
[Category("Integration")]
[ClassDataSource<IndependentDeployHosts>(Shared = SharedType.PerClass)]
public sealed class IndependentDeployTests(IndependentDeployHosts hosts) {
  [Test]
  [Arguments(IndependentDeployHosts.EARLIER, IndependentDeployHosts.EARLIER)]
  [Arguments(IndependentDeployHosts.LATER, IndependentDeployHosts.LATER)]
  [Arguments(IndependentDeployHosts.EARLIER, IndependentDeployHosts.LATER)]
  [Arguments(IndependentDeployHosts.LATER, IndependentDeployHosts.EARLIER)]
  public async Task Exchange_EachPairOfBuilds_CoversExactlyTheMessagesSentAsync(string sender, string reader) {
    var received = hosts.Results(sender, reader).Select(result => (string)result["message"]!).Order(StringComparer.Ordinal);
    var expected = IndependentDeployExchange.All
      .Where(exchange => exchange.Sender == sender && exchange.Reader == reader)
      .Select(exchange => exchange.Message).Order(StringComparer.Ordinal);

    await Assert.That(string.Join('\n', received)).IsEqualTo(string.Join('\n', expected))
      .Because("a message without an expectation, or an expectation without a message, checks nothing");
  }

  [Test]
  [MethodDataSource(typeof(IndependentDeployExchange), nameof(IndependentDeployExchange.WithoutGap))]
  [DisplayName("Exchange_ArrivesWhole: $exchange")]
  public async Task Exchange_ArrivesWholeAsync(IndependentDeployExchange exchange) =>
    await _isAsExpectedAsync(exchange, "this exchange loses nothing today, and must not start to");

  [Test]
  [MethodDataSource(typeof(IndependentDeployExchange), nameof(IndependentDeployExchange.WithGap))]
  [DisplayName("Exchange_KnownGap: $exchange")]
  public async Task Exchange_KnownGap_IsStillWhatHappensAsync(IndependentDeployExchange exchange) =>
    await _isAsExpectedAsync(exchange,
      $"this pins a known gap, not the wanted behavior ({exchange.Gap}); if that issue changed it, correct the expectation in {nameof(IndependentDeployExchange)}");

  private async Task _isAsExpectedAsync(IndependentDeployExchange exchange, string because) {
    var actual = hosts.Results(exchange.Sender, exchange.Reader).Single(result => (string)result["message"]! == exchange.Message);

    // Whole results: a property that is new, missing or different fails, whatever the order they are written in.
    await Assert.That(JsonNode.DeepEquals(exchange.Result, actual)).IsTrue()
      .Because($"{because}.\nExpected: {exchange.Result.ToJsonString()}\nReceived: {actual.ToJsonString()}\n");
  }
}

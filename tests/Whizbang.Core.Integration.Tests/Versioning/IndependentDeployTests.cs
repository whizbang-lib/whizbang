// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Core.Integration.Tests.Versioning;

/// <summary>
/// Two services on different builds of one contracts assembly exchange every message, as separate processes (#3370).
/// Each case holds the whole outcome: what was sent, the type name and payload that were stored, and whether the message was
/// handled, held for a later build or discarded. The later build makes each change as the build asks for it, with a new
/// version of the message. The cases named as limits lose something by design.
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
    await _isAsExpectedAsync(exchange, "this exchange loses nothing, and must not start to");

  [Test]
  [MethodDataSource(typeof(IndependentDeployExchange), nameof(IndependentDeployExchange.WithGap))]
  [DisplayName("Exchange_Limit: $exchange")]
  public async Task Exchange_Limit_IsStillWhatHappensAsync(IndependentDeployExchange exchange) =>
    await _isAsExpectedAsync(exchange,
      $"this is a documented limit ({exchange.Gap}); when it is lifted, correct the expectation in {nameof(IndependentDeployExchange)} and the docs");

  private async Task _isAsExpectedAsync(IndependentDeployExchange exchange, string because) {
    var actual = hosts.Results(exchange.Sender, exchange.Reader).Single(result => (string)result["message"]! == exchange.Message);

    // Whole results: a property that is new, missing or different fails, whatever the order they are written in.
    await Assert.That(JsonNode.DeepEquals(exchange.Result, actual)).IsTrue()
      .Because($"{because}.\nExpected: {exchange.Result.ToJsonString()}\nReceived: {actual.ToJsonString()}\n");
  }
}

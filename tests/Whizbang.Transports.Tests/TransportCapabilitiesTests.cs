// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using Whizbang.Core.Transports;

namespace Whizbang.Transports.Tests;

/// <summary>
/// Tests for TransportCapabilities enum.
/// Defines the expected capabilities flags for transports.
/// Following TDD: These tests are written BEFORE the enum implementation.
/// </summary>
public class TransportCapabilitiesTests {
  [Test]
  public async Task TransportCapabilities_HasNoneValueAsync() {
    // Arrange & Act
    var none = TransportCapabilities.None;

    // Assert
    await Assert.That((int)none).IsEqualTo(0);
  }

  [Test]
  public async Task TransportCapabilities_HasRequestResponseAsync() {
    // Arrange & Act
    var capability = TransportCapabilities.RequestResponse;

    // Assert
    await Assert.That((int)capability).IsNotEqualTo(0);
  }

  [Test]
  public async Task TransportCapabilities_HasPublishSubscribeAsync() {
    // Arrange & Act
    var capability = TransportCapabilities.PublishSubscribe;

    // Assert
    await Assert.That((int)capability).IsNotEqualTo(0);
  }

  [Test]
  public async Task TransportCapabilities_HasStreamingAsync() {
    // Arrange & Act
    var capability = TransportCapabilities.Streaming;

    // Assert
    await Assert.That((int)capability).IsNotEqualTo(0);
  }

  [Test]
  public async Task TransportCapabilities_HasReliableAsync() {
    // Arrange & Act
    var capability = TransportCapabilities.Reliable;

    // Assert
    await Assert.That((int)capability).IsNotEqualTo(0);
  }

  [Test]
  public async Task TransportCapabilities_HasOrderedAsync() {
    // Arrange & Act
    var capability = TransportCapabilities.Ordered;

    // Assert
    await Assert.That((int)capability).IsNotEqualTo(0);
  }

  [Test]
  public async Task TransportCapabilities_HasExactlyOnceAsync() {
    // Arrange & Act
    var capability = TransportCapabilities.ExactlyOnce;

    // Assert
    await Assert.That((int)capability).IsNotEqualTo(0);
  }

  [Test]
  public async Task TransportCapabilities_CanCombineFlagsAsync() {
    // Arrange & Act
    const TransportCapabilities combined = TransportCapabilities.RequestResponse | TransportCapabilities.Reliable;

    // Assert
    await Assert.That(combined.HasFlag(TransportCapabilities.RequestResponse)).IsTrue();
    await Assert.That(combined.HasFlag(TransportCapabilities.Reliable)).IsTrue();
    await Assert.That(combined.HasFlag(TransportCapabilities.Streaming)).IsFalse();
  }

  [Test]
  public async Task TransportCapabilities_AllFlag_ContainsAllCapabilitiesAsync() {
    // Arrange & Act
    const TransportCapabilities all = TransportCapabilities.All;

    // Assert
    await Assert.That(all.HasFlag(TransportCapabilities.RequestResponse)).IsTrue();
    await Assert.That(all.HasFlag(TransportCapabilities.PublishSubscribe)).IsTrue();
    await Assert.That(all.HasFlag(TransportCapabilities.Streaming)).IsTrue();
    await Assert.That(all.HasFlag(TransportCapabilities.Reliable)).IsTrue();
    await Assert.That(all.HasFlag(TransportCapabilities.Ordered)).IsTrue();
    await Assert.That(all.HasFlag(TransportCapabilities.ExactlyOnce)).IsTrue();
    await Assert.That(all.HasFlag(TransportCapabilities.BulkPublish)).IsTrue();
    await Assert.That(all.HasFlag(TransportCapabilities.MultiStreamBatch)).IsTrue();
  }

  [Test]
  public async Task TransportCapabilities_HasMultiStreamBatchAsync() {
    var capability = TransportCapabilities.MultiStreamBatch;

    await Assert.That((int)capability).IsEqualTo(1 << 7);
  }

  [Test]
  public async Task TransportCapabilities_HasBulkPublishAsync() {
    // Arrange & Act
    var capability = TransportCapabilities.BulkPublish;

    // Assert
    await Assert.That((int)capability).IsEqualTo(1 << 6);
  }

  [Test]
  public async Task TransportCapabilities_BulkPublish_CanCombineWithOtherFlagsAsync() {
    // Arrange & Act
    const TransportCapabilities combined = TransportCapabilities.PublishSubscribe | TransportCapabilities.Reliable | TransportCapabilities.BulkPublish;

    // Assert
    await Assert.That(combined.HasFlag(TransportCapabilities.PublishSubscribe)).IsTrue();
    await Assert.That(combined.HasFlag(TransportCapabilities.Reliable)).IsTrue();
    await Assert.That(combined.HasFlag(TransportCapabilities.BulkPublish)).IsTrue();
    await Assert.That(combined.HasFlag(TransportCapabilities.Ordered)).IsFalse();
  }
}

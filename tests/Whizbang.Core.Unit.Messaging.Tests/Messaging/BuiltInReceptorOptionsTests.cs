// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// The maximums of the framework's own long-running receptors (#3427): generous defaults a host can change, read where
/// the receptor is registered, and never zero, negative or off.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/BuiltInReceptorOptions.cs</code-under-test>
/// <docs>fundamentals/receptors/long-running-receptors#the-frameworks-own-receptors</docs>
public class BuiltInReceptorOptionsTests {
  [Test]
  public async Task TheDefaults_AreTheDocumentedMaximumsAsync() {
    var options = new BuiltInReceptorOptions();

    await Assert.That(options.OffloadedBodyKeyRewrapMaxDuration).IsEqualTo(TimeSpan.FromHours(24));
    await Assert.That(options.ScheduledIntegritySweepMaxDuration).IsEqualTo(TimeSpan.FromHours(4));
    await Assert.That(options.ScheduledPrefixTruncateMaxDuration).IsEqualTo(TimeSpan.FromHours(1));
    await Assert.That(options.PerspectiveRebuildMaxDuration).IsEqualTo(TimeSpan.FromHours(24));
  }

  [Test]
  public async Task AHostThatRegistersNoOptions_GetsTheDefaultsAsync() {
    await using var bare = new ServiceCollection().BuildServiceProvider();

    await Assert.That(BuiltInReceptorOptions.From(bare).ScheduledIntegritySweepMaxDuration).IsEqualTo(TimeSpan.FromHours(4));
  }

  [Test]
  public async Task AHostsOptions_AreTheOnesInForceAsync() {
    var services = new ServiceCollection();
    services.Configure<BuiltInReceptorOptions>(o => o.ScheduledIntegritySweepMaxDuration = TimeSpan.FromHours(9));
    await using var provider = services.BuildServiceProvider();

    await Assert.That(BuiltInReceptorOptions.From(provider).ScheduledIntegritySweepMaxDuration).IsEqualTo(TimeSpan.FromHours(9));
  }

  [Test]
  public async Task APositiveMaximum_IsAnInlineDeclarationAsync() {
    var declaration = BuiltInReceptorOptions.Declare(TimeSpan.FromMinutes(90), nameof(BuiltInReceptorOptions.ScheduledPrefixTruncateMaxDuration));

    await Assert.That(declaration).IsEqualTo(LongRunningDeclaration.Inline(TimeSpan.FromMinutes(90)));
  }

  [Test]
  [Arguments(0L)]
  [Arguments(-1L)]
  public async Task AMaximumThatIsNotPositive_IsRefusedByItsKeyAsync(long ticks) {
    var refusal = Assert.Throws<InvalidOperationException>(() =>
      BuiltInReceptorOptions.Declare(TimeSpan.FromTicks(ticks), nameof(BuiltInReceptorOptions.OffloadedBodyKeyRewrapMaxDuration)));

    await Assert.That(refusal.Message).Contains("Whizbang:BuiltInReceptors:OffloadedBodyKeyRewrapMaxDuration");
  }

  [Test]
  public async Task WithNoServices_TheLookupIsRefusedAsync() {
    await Assert.That(() => BuiltInReceptorOptions.From(null!)).Throws<ArgumentNullException>();
  }
}

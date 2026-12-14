// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Configuration;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>
/// The collective defaults are validated when the host starts, so a bad <c>Whizbang:Collectives</c> fails fast; and the
/// Postgres keys they replaced are declared removed, so the startup check names the new keys (#3028 addendum A.3).
/// </summary>
/// <docs>fundamentals/messaging/collective-events</docs>
public class CollectiveDefaultsStartupValidationTests {
  [Test]
  public async Task ABatchSizeBelowOne_FailsTheStartupValidation_AndAValidOnePassesAsync() {
    await using var bad = _provider(new() { ["Whizbang:Collectives:BatchSize"] = "0" });
    await using var good = _provider(new() { ["Whizbang:Collectives:BatchSize"] = "50" });

    await Assert.That(() => bad.GetRequiredService<IStartupValidator>().Validate()).Throws<OptionsValidationException>();
    good.GetRequiredService<IStartupValidator>().Validate();
    await Assert.That(good.GetRequiredService<IOptions<CollectiveDefaults>>().Value.BatchSize).IsEqualTo(50);
  }

  [Test]
  [Arguments("Whizbang:Postgres:CollectiveApplyBatchSize", "Whizbang:Collectives:BatchSize")]
  [Arguments("Whizbang:Postgres:CollectiveApplyStatementTimeoutSeconds", "Whizbang:Collectives:StatementTimeoutSeconds")]
  [Arguments("Whizbang:Postgres:CollectiveReplaySpecCacheCapacity", "Whizbang:Collectives:ReplaySpecCacheCapacity")]
  public async Task TheReplacedPostgresKeys_AreDeclaredRemoved_NamingTheirReplacementAsync(string removed, string replacement) {
    await Assert.That(ConfigurationManifestRegistry.FindRemovedKey(removed)?.ReplacedBy).IsEquivalentTo(new[] { replacement });
  }

  private static ServiceProvider _provider(Dictionary<string, string?> values) {
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
    ProcessWideOptionsBinding.AddProcessWideOptionsBinding(services);
    return services.BuildServiceProvider();
  }
}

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

  // The built-in defaults are not a setting: a key under Whizbang:Collectives:Default neither reaches them nor sends the
  // binder into them (it recursed without end under a configuration that answers every key).
  [Test]
  public async Task ADefaultSubsection_NeitherChangesTheBuiltInDefaults_NorIsBoundAsync() {
    await using var provider = _provider(new() { ["Whizbang:Collectives:Default:BatchSize"] = "7", ["Whizbang:Collectives:BatchSize"] = "50" });

    var bound = provider.GetRequiredService<IOptions<CollectiveDefaults>>().Value;

    await Assert.That(bound.BatchSize).IsEqualTo(50);
    await Assert.That(CollectiveDefaults.BuiltIn().BatchSize).IsEqualTo(1000).Because("the built-in defaults are never bound");
  }

  [Test]
  [Arguments("Whizbang:Postgres:CollectiveApplyBatchSize", "Whizbang:Collectives:BatchSize")]
  [Arguments("Whizbang:Postgres:CollectiveApplyStatementTimeoutSeconds", "Whizbang:Collectives:StatementTimeoutSeconds")]
  [Arguments("Whizbang:Postgres:CollectiveReplaySpecCacheCapacity", "Whizbang:Collectives:ReplaySpecCacheCapacity")]
  public async Task TheReplacedPostgresKeys_AreDeclaredRemoved_NamingTheirReplacementAsync(string removed, string replacement) {
    await Assert.That(ConfigurationManifestRegistry.FindRemovedKey(removed)?.ReplacedBy).IsEquivalentTo(new[] { replacement });
  }

  // A named database's section (Whizbang:Postgres:<name>:...) carried the same three keys, so each is declared removed
  // in that form too, and the startup check matches it for any database name.
  [Test]
  [Arguments("Whizbang:Postgres:orders:CollectiveApplyBatchSize", "Whizbang:Collectives:BatchSize")]
  [Arguments("Whizbang:Postgres:orders:CollectiveApplyStatementTimeoutSeconds", "Whizbang:Collectives:StatementTimeoutSeconds")]
  [Arguments("Whizbang:Postgres:Reporting:CollectiveReplaySpecCacheCapacity", "Whizbang:Collectives:ReplaySpecCacheCapacity")]
  public async Task TheReplacedPerDatabaseKeys_AreDeclaredRemoved_ForAnyDatabaseNameAsync(string removed, string replacement) {
    await Assert.That(ConfigurationManifestRegistry.FindRemovedKey(removed)?.ReplacedBy).IsEquivalentTo(new[] { replacement });
  }

  private static ServiceProvider _provider(Dictionary<string, string?> values) {
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
    ProcessWideOptionsBinding.AddProcessWideOptionsBinding(services);
    return services.BuildServiceProvider();
  }
}

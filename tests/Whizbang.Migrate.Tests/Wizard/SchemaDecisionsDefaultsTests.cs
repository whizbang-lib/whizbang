// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Data.Schema;
using Whizbang.Migrate.Wizard;

namespace Whizbang.Migrate.Tests.Wizard;

/// <summary>
/// The migration wizard proposes the table names every driver creates (#3247): its default prefixes are the
/// framework's own (<see cref="SchemaConfiguration"/>), never a spelling of its own.
/// </summary>
/// <tests>Whizbang.Migrate/Wizard/DecisionFile.cs:SchemaDecisions</tests>
public class SchemaDecisionsDefaultsTests {
  private static readonly SchemaConfiguration _framework = new();

  [Test]
  public async Task Defaults_UseTheFrameworksInfrastructurePrefixAsync() {
    await Assert.That(new SchemaDecisions().InfrastructurePrefix).IsEqualTo(_framework.InfrastructurePrefix);
  }

  [Test]
  public async Task Defaults_UseTheFrameworksPerspectivePrefixAsync() {
    await Assert.That(new SchemaDecisions().PerspectivePrefix).IsEqualTo(_framework.PerspectivePrefix);
  }

  [Test]
  public async Task GeneratedConfiguration_FromDefaults_NamesTheFrameworksPrefixesAsync() {
    var json = SchemaConfigurationGenerator.Generate(new SchemaDecisions());

    await Assert.That(json).Contains($"\"infrastructure_prefix\": \"{_framework.InfrastructurePrefix}\"");
    await Assert.That(json).Contains($"\"perspective_prefix\": \"{_framework.PerspectivePrefix}\"");
  }
}

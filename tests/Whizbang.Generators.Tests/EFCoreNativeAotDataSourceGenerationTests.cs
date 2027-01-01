// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions.Extensions;

namespace Whizbang.Generators.Tests;

/// <summary>
/// The data sources the generated registration builds are native-AOT safe (#3105).
/// </summary>
/// <remarks>
/// <c>NpgsqlDataSourceBuilder.EnableDynamicJson</c> is <c>[RequiresDynamicCode]</c> and <c>[RequiresUnreferencedCode]</c>:
/// emitted into a consumer's registration it raised IL2026 and IL3050 in every service that published trimmed or with
/// native AOT, and the reflection-based serializer it turns on cannot run under native AOT at all. The framework's
/// documents reach the database through value converters over the source-generated options instead, which the data
/// source is still configured with.
/// </remarks>
/// <docs>operations/deployment/native-aot</docs>
public class EFCoreNativeAotDataSourceGenerationTests {
  private const string SOURCE = """
    using Microsoft.EntityFrameworkCore;
    using Whizbang.Core;
    using Whizbang.Core.Perspectives;
    using Whizbang.Data.EFCore.Custom;

    namespace TestApp;

    public record SampleModel {
      public string Name { get; init; } = string.Empty;
    }

    public record SampleEvent : IEvent;

    public class SamplePerspective : IPerspectiveFor<SampleModel, SampleEvent> {
      public SampleModel Apply(SampleModel currentData, SampleEvent @event) => currentData;
    }

    [WhizbangDbContext]
    public partial class SampleDbContext(DbContextOptions<SampleDbContext> options) : DbContext(options) {
    }
    """;

  [Test]
  public async Task GeneratedRegistration_NeverEnablesDynamicJsonAsync() {
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(SOURCE);

    var offenders = result.GeneratedSources
      .Where(s => s.SourceText.ToString().Contains("EnableDynamicJson", StringComparison.Ordinal))
      .Select(s => s.HintName)
      .ToList();

    await Assert.That(offenders).IsEmpty();
  }

  [Test]
  public async Task GeneratedRegistration_StillConfiguresTheSourceGeneratedJsonOptionsAsync() {
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(SOURCE);

    var all = string.Concat(result.GeneratedSources.Select(s => s.SourceText.ToString()));

    await Assert.That(all).Contains("ConfigureJsonOptions(global::Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions())");
  }
}

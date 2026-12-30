// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using HotChocolate;
using HotChocolate.Execution;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Whizbang.Core.Startup;
using Whizbang.Transports.HotChocolate.Tests.Fixtures;

namespace Whizbang.Transports.HotChocolate.Tests.Unit;

/// <summary>
/// The <c>whizbangStartup</c> query field — the GraphQL flavor of the startup status surface. The
/// projection is shared through <see cref="StartupStatusReporter"/>; these tests hold the field to
/// its contract: explicitly contributed (opt-in), same two-section shape, reasons behind the
/// opt-in, honest not-started and fleet-unavailable degradation.
/// </summary>
[Category("HotChocolate")]
public class StartupStatusQueryTests {

  private static async Task<StartupPipelineState> _stateWithFailedMigrateAsync() {
    var state = new StartupPipelineState();
    var step = new StartupStepDescriptor { Name = "Migrate" };
    await state.OnRunStartingAsync(new StartupRunPlan([step]), CancellationToken.None);
    await state.OnStepStartingAsync(new StartupStepContext(step), CancellationToken.None);
    await state.OnStepCompletedAsync(
      new StartupStepResult("Migrate", StartupStepOutcome.Failed, TimeSpan.FromMilliseconds(3),
        "42P01: relation tenant_secrets does not exist"),
      CancellationToken.None);
    return state;
  }

  private const string QUERY = """
    {
      whizbangStartup {
        instance { started currentStep steps { name status reason } }
        fleet { available reason }
      }
    }
    """;

  [Test]
  public async Task WhizbangStartup_NotStarted_IsAStatedConditionAsync() {
    var services = new ServiceCollection();
    services.AddSingleton<IStartupPipelineState>(new StartupPipelineState());
    var result = await services
      .AddGraphQL().WithoutRequestTimeLimit()
      .AddQueryType(d => d.Name("Query"))
      .AddWhizbangStartupStatus()
      .ExecuteRequestAsync(QUERY);

    var json = result.ToJson();
    await Assert.That(json).Contains("\"started\": false")
      .Because("an empty step list and a pipeline that has not begun must not serialize identically");
    await Assert.That(json).Contains("\"available\": false")
      .Because("no fleet source registered is a stated condition, never an empty fleet");
  }

  [Test]
  public async Task WhizbangStartup_FieldIsWrittenByTheSourceGeneratorAsync() {
    // A field HotChocolate binds from a C# member at run time compiles its resolver by reflection, which native AOT
    // cannot run (#3142). The transport's own fields come from HotChocolate's source generator instead.
    var schema = await new ServiceCollection()
      .AddGraphQL().WithoutRequestTimeLimit()
      .AddQueryType(d => d.Name("Query"))
      .AddWhizbangStartupStatus()
      .BuildSchemaAsync();

    await Assert.That(SourceGeneratedFields.IsSourceGenerated(schema.QueryType.Fields["whizbangStartup"])).IsTrue();
  }

  [Test]
  public async Task WhizbangStartup_EveryEnumTheReportReaches_IsRegisteredAsAConstructedEnumTypeAsync() {
    // HotChocolate builds the EnumType<T> of an enum it infers with MakeGenericType, which native AOT cannot run for
    // a value type (#3142). The transport registers each enum the report reaches as a constructed EnumType<T>, and a
    // new enum in the report fails this test until it is registered too.
    var reached = _enumsReachedFrom(typeof(StartupStatusReport), []);

    await Assert.That(HotChocolateStartupStatusExtensions.ReportEnums).IsEquivalentTo(reached);
  }

  [Test]
  public async Task WhizbangStartup_ReportEnums_AreInTheSchemaAsync() {
    var schema = await new ServiceCollection()
      .AddGraphQL().WithoutRequestTimeLimit()
      .AddQueryType(d => d.Name("Query"))
      .AddWhizbangStartupStatus()
      .BuildSchemaAsync();

    foreach (var enumType in HotChocolateStartupStatusExtensions.ReportEnums) {
      await Assert.That(schema.Types.OfType<global::HotChocolate.Types.EnumType>().Any(t => t.RuntimeType == enumType)).IsTrue();
    }
  }

  [Test]
  public async Task WhizbangStartup_ReportEnums_DeclareEveryValueWithoutReflectionAsync() {
    // HotChocolate's implicit enum binding reads the values with Enum.GetValues(Type), which needs an array of the
    // enum that native AOT has no code for (#3142). The registered types declare each value themselves.
    var schema = await new ServiceCollection()
      .AddGraphQL().WithoutRequestTimeLimit()
      .AddQueryType(d => d.Name("Query"))
      .AddWhizbangStartupStatus()
      .BuildSchemaAsync();

    var outcome = schema.Types.OfType<global::HotChocolate.Types.EnumType>().Single(t => t.RuntimeType == typeof(StartupStepOutcome));
    await Assert.That(outcome).IsTypeOf<global::Whizbang.Transports.HotChocolate.Types.DeclaredEnumType<StartupStepOutcome>>();
    await Assert.That(outcome.Values.Count).IsEqualTo(Enum.GetValues<StartupStepOutcome>().Length);
    var status = schema.Types.OfType<global::HotChocolate.Types.EnumType>().Single(t => t.RuntimeType == typeof(StartupStepStatus));
    await Assert.That(status).IsTypeOf<global::Whizbang.Transports.HotChocolate.Types.DeclaredEnumType<StartupStepStatus>>();
    await Assert.That(status.Values.Count).IsEqualTo(Enum.GetValues<StartupStepStatus>().Length);
  }

  private static HashSet<Type> _enumsReachedFrom(Type type, HashSet<Type> seen) {
    var enums = new HashSet<Type>();
    type = Nullable.GetUnderlyingType(type) ?? type;
    if (type.IsEnum) {
      enums.Add(type);
      return enums;
    }
    if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IReadOnlyList<>)) {
      return _enumsReachedFrom(type.GetGenericArguments()[0], seen);
    }
    if (type.Namespace?.StartsWith("Whizbang", StringComparison.Ordinal) != true || !seen.Add(type)) {
      return enums;
    }
    foreach (var property in type.GetProperties()) {
      enums.UnionWith(_enumsReachedFrom(property.PropertyType, seen));
    }
    return enums;
  }

  [Test]
  public async Task WhizbangStartup_WithItsOptionsRemoved_KeepsReasonsHiddenAsync() {
    // The field reads its options from the container. With none there was no opt-in, so the field serves the
    // terse report: reasons stay behind the disclosure line.
    var services = new ServiceCollection();
    services.AddSingleton<IStartupPipelineState>(await _stateWithFailedMigrateAsync());
    var builder = services
      .AddGraphQL().WithoutRequestTimeLimit()
      .AddQueryType(d => d.Name("Query"))
      .AddWhizbangStartupStatus(includeReasons: true);
    services.RemoveAll<WhizbangStartupStatusGraphOptions>();
    var result = await builder.ExecuteRequestAsync(QUERY);

    var json = result.ToJson();
    await Assert.That(json).Contains("FAILED");
    await Assert.That(json).DoesNotContain("tenant_secrets")
      .Because("without the options there is no opt-in, and an exception message is never shown by default");
  }

  [Test]
  public async Task WhizbangStartup_ReasonsStayBehindTheOptInAsync() {
    var services = new ServiceCollection();
    services.AddSingleton<IStartupPipelineState>(await _stateWithFailedMigrateAsync());
    var terse = await services
      .AddGraphQL().WithoutRequestTimeLimit()
      .AddQueryType(d => d.Name("Query"))
      .AddWhizbangStartupStatus()
      .ExecuteRequestAsync(QUERY);

    var terseJson = terse.ToJson();
    await Assert.That(terseJson).Contains("FAILED")
      .Because("the outcome itself is framework-authored and always visible");
    await Assert.That(terseJson).DoesNotContain("tenant_secrets")
      .Because("reasons originate in exception messages and are a separate opt-in level — the "
             + "GraphQL surface must hold the same disclosure line as the others");

    var verboseServices = new ServiceCollection();
    verboseServices.AddSingleton<IStartupPipelineState>(await _stateWithFailedMigrateAsync());
    var verbose = await verboseServices
      .AddGraphQL().WithoutRequestTimeLimit()
      .AddQueryType(d => d.Name("Query"))
      .AddWhizbangStartupStatus(includeReasons: true)
      .ExecuteRequestAsync(QUERY);

    await Assert.That(verbose.ToJson()).Contains("tenant_secrets");
  }
}

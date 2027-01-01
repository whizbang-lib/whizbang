// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using HotChocolate.Execution.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Observability;
using Whizbang.Core.Startup;
using Whizbang.GraphQLFields;
using Whizbang.Transports.HotChocolate.Types;

namespace Whizbang.Transports.HotChocolate;

/// <summary>Settings the startup status query field reads — one instance per executor.</summary>
/// <param name="IncludeReasons">
/// Whether per-step <c>reason</c> strings and raw fleet failure text are included. Off by default —
/// reasons originate in exception messages and are a separate opt-in level, not a verbosity dial.
/// </param>
/// <docs>operations/startup/startup-status</docs>
public sealed record WhizbangStartupStatusGraphOptions(bool IncludeReasons);

/// <summary>Registers the <c>whizbangStartup</c> query field. Opt-in — one explicit call.</summary>
/// <docs>operations/startup/startup-status</docs>
public static class HotChocolateStartupStatusExtensions {
  /// <summary>The enums <see cref="StartupStatusReport"/> reaches, each registered as a constructed EnumType.</summary>
  internal static readonly Type[] ReportEnums = [typeof(StartupStepStatus), typeof(StartupStepOutcome)];

  /// <summary>
  /// Adds the <c>whizbangStartup</c> query field to the schema. Publishing internal state is the
  /// host's decision, so nothing contributes this field implicitly.
  /// </summary>
  /// <param name="builder">The HotChocolate request executor builder.</param>
  /// <param name="includeReasons">Whether to include per-step <c>reason</c> strings and raw fleet
  /// failure text. Off by default — reasons carry content the framework does not control.</param>
  /// <remarks>
  /// HotChocolate builds the field's GraphQL output type from the report's public properties, read by reflection, so the
  /// properties of every type the report reaches are declared here: a trimmed or native publish keeps them, and the
  /// schema does not fail with an object type that defines no field (#3142).
  /// </remarks>
  [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(StartupStatusReport))]
  [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(InstanceStatusSection))]
  [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(StepStatusEntry))]
  [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(FleetStatusSection))]
  [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(FleetStatusEntry))]
  public static IRequestExecutorBuilder AddWhizbangStartupStatus(
      this IRequestExecutorBuilder builder,
      bool includeReasons = false) {
    ArgumentNullException.ThrowIfNull(builder);
    // Whizbang:StartupStatusGraph:IncludeReasons, when present and readable, overrides the code value,
    // so an operator can open the reasons up while diagnosing a deployment and close them again.
    builder.Services.AddSingleton(sp => new WhizbangStartupStatusGraphOptions(
      bool.TryParse(sp.GetService<IConfiguration>()?["Whizbang:StartupStatusGraph:IncludeReasons"], out var configured)
        ? configured
        : includeReasons));
    // Each enum of ReportEnums as a constructed type that declares its values: inferred, HotChocolate would build
    // EnumType<T> with MakeGenericType and read the values with Enum.GetValues(Type), and native AOT can run neither
    // for a value type (#3142).
    builder
      .AddType(new DeclaredEnumType<StartupStepStatus>())
      .AddType(new DeclaredEnumType<StartupStepOutcome>());
    return GeneratedQueryFields.Add(builder, nameof(WhizbangStartupQueries), WhizbangStartupQueries.Initialize);
  }
}

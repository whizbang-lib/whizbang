// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Whizbang.Generators.Shared.Models;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Data.EFCore.Postgres.Generators;

/// <summary>
/// <tests>tests/Whizbang.Generators.Tests/EFCorePerspectiveConfigurationGeneratorDiagnosticsTests.cs:GeneratedCode_ImplementsIDiagnosticsInterfaceAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/EFCorePerspectiveConfigurationGeneratorDiagnosticsTests.cs:GeneratedDiagnostics_HasCorrectGeneratorNameAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/EFCorePerspectiveConfigurationGeneratorDiagnosticsTests.cs:GeneratedDiagnostics_ReportsCorrectPerspectiveCountAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/EFCorePerspectiveConfigurationGeneratorDiagnosticsTests.cs:LogDiscoveryDiagnostics_OutputsPerspectiveDetailsAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/EFCorePerspectiveConfigurationGeneratorDiagnosticsTests.cs:GeneratedDiagnostics_WithNoPerspectives_ReportsZeroAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/EFCorePerspectiveConfigurationGeneratorDiagnosticsTests.cs:GeneratedDiagnostics_DeduplicatesPerspectivesAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/EFCoreServiceRegistrationGeneratorTests.cs:Generator_WithWhizbangDbContextAttribute_DiscoversDbContextAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/EFCoreServiceRegistrationGeneratorTests.cs:Generator_WithDiscoveredDbContext_GeneratesPartialClassAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/EFCoreServiceRegistrationGeneratorTests.cs:Generator_WithDiscoveredDbContext_GeneratesRegistrationMetadataAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/EFCoreServiceRegistrationGeneratorTests.cs:Generator_WithDiscoveredDbContext_GeneratesSchemaExtensionsAsync</tests>
/// Value type containing information about a discovered perspective.
/// This record uses value equality which is critical for incremental generator performance.
/// </summary>
/// <param name="ModelTypeName">Fully qualified model type name (e.g., "global::MyApp.Orders.OrderSummary")</param>
/// <param name="TableName">PostgreSQL table name for this perspective</param>
/// <param name="PhysicalFields">Array of physical fields discovered on the model</param>
/// <param name="HasPolymorphicProperties">Whether the model contains abstract/polymorphic type properties</param>
/// <param name="BuildsDataIndex">Whether the model's [PerspectiveQueries] asks for the index over its whole document</param>
/// <param name="ModelLocation">The model's declaration; the identifier-limit errors are reported there so they can be suppressed there (#1429)</param>
/// <param name="IsManualTableName">Whether <c>[PerspectiveTable]</c> on the model set <paramref name="TableName"/> (#1719)</param>
/// <param name="RowKeyColumns">A keyed model's row-key columns, in key order (#3013); null for an ordinary row</param>
/// <param name="PropertyAccessPaths">The document's collections Entity Framework fills through their properties (#3176)</param>
// upstream-workaround: dotnet/efcore#40023 (PropertyAccessPaths)
internal sealed record PerspectiveInfo(
    string ModelTypeName,
    string TableName,
    ImmutableArray<PhysicalFieldInfo> PhysicalFields,
    bool HasPolymorphicProperties,
    bool BuildsDataIndex = false,
    Location? ModelLocation = null,
    bool IsManualTableName = false,
    EquatableArray<string>? RowKeyColumns = null,
    EquatableArray<string>? PropertyAccessPaths = null
);

/// <summary>
/// Intermediate value type for perspective discovery before table name config is applied.
/// Separates syntax/semantic extraction from configuration-dependent table name generation.
/// </summary>
/// <param name="ModelTypeName">Fully qualified model type name (e.g., "global::MyApp.Orders.OrderSummary")</param>
/// <param name="TableSource">Where the model's table name comes from: its base name, or its <c>[PerspectiveTable]</c> name (#1719)</param>
/// <param name="PhysicalFields">Array of physical fields discovered on the model</param>
/// <param name="HasPolymorphicProperties">Whether the model contains abstract/polymorphic type properties</param>
/// <param name="BuildsDataIndex">Whether the model's [PerspectiveQueries] asks for the index over its whole document</param>
/// <param name="ModelLocation">The model's declaration; the identifier-limit errors are reported there so they can be suppressed there (#1429)</param>
/// <param name="RowKeyColumns">A keyed model's row-key columns, in key order (#3013); null for an ordinary row</param>
/// <param name="PropertyAccessPaths">The document's collections Entity Framework fills through their properties (#3176)</param>
internal sealed record PerspectiveCandidate(
    string ModelTypeName,
    PerspectiveTableSource TableSource,
    ImmutableArray<PhysicalFieldInfo> PhysicalFields,
    bool HasPolymorphicProperties,
    bool BuildsDataIndex = false,
    Location? ModelLocation = null,
    EquatableArray<string>? RowKeyColumns = null,
    EquatableArray<string>? PropertyAccessPaths = null
);

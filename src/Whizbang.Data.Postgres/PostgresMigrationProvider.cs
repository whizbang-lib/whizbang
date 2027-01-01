// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Whizbang.Core;
using Whizbang.Core.Data;

namespace Whizbang.Data.Postgres;

/// <summary>
/// Provides access to embedded SQL migration scripts.
/// Loads SQL files from the Migrations folder as embedded resources.
/// Implements IMigrationProvider for hash-based change detection.
/// </summary>
public class PostgresMigrationProvider : IMigrationProvider {
  private readonly Assembly _assembly;
  private readonly string _resourcePrefix;
  private readonly string _schemaName;

  /// <summary>
  /// Initializes a new instance of the PostgresMigrationProvider.
  /// Defaults to loading from Whizbang.Data.Postgres assembly with "public" schema.
  /// </summary>
  public PostgresMigrationProvider()
    : this(typeof(PostgresMigrationProvider).Assembly, "public") {
  }

  /// <summary>
  /// Initializes a new instance with a specific assembly and schema name.
  /// </summary>
  /// <param name="assembly">Assembly containing embedded SQL resources</param>
  /// <param name="schemaName">PostgreSQL schema name to replace __SCHEMA__ placeholders with</param>
  public PostgresMigrationProvider(Assembly assembly, string schemaName = "public") {
    ArgumentNullException.ThrowIfNull(assembly);
    _assembly = assembly;
    ArgumentNullException.ThrowIfNull(schemaName);
    _schemaName = schemaName;
    _resourcePrefix = $"{TypeNameFormatter.AssemblySimpleName(_assembly)}.Migrations.";
  }

  /// <summary>
  /// Library version baked in at compile time from Directory.Build.props.
  /// AOT-safe: no reflection needed.
  /// </summary>
  public string Version => BuildInfo.Version;

  /// <summary>
  /// Release notes for this version. Set manually for releases.
  /// </summary>
  public string? ReleaseNotes { get; init; }

  /// <summary>
  /// How <paramref name="migration"/> is reversed (#2122): its declared kind and its reverse script, rendered for this
  /// provider's schema as the forward text is; null for a migration that predates the declaration.
  /// </summary>
  /// <param name="migration">One of this provider's migrations.</param>
  /// <returns>The reversal, or null.</returns>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperSchemaRollbackTests.cs</tests>
  public MigrationReversal? ReversalOf(MigrationScript migration) {
    ArgumentNullException.ThrowIfNull(migration);
    return MigrationReversal.ForLibraryMigration(
      migration.Name, migration.Sql, sql => MigrationConstants.Apply(sql.Replace("__SCHEMA__", _schemaName)), _assembly);
  }

  /// <summary>
  /// Gets all migration scripts in run order (by the number each file name starts with, then by name; see
  /// <see cref="MigrationFileOrder"/>) with __SCHEMA__ and the migration constants replaced.
  /// </summary>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/MigrationFileOrderTests.cs:TheProvider_ListsMigrationsInRunOrderAsync</tests>
  public IReadOnlyList<MigrationScript> GetMigrations() {
    var resourceNames = _assembly
      .GetManifestResourceNames()
      .Where(name => name.StartsWith(_resourcePrefix, StringComparison.Ordinal) && name.EndsWith(".sql", StringComparison.Ordinal))
      .OrderBy(name => name[_resourcePrefix.Length..], MigrationFileOrder.Instance)
      .ToList();

    var migrations = new List<MigrationScript>();

    foreach (var resourceName in resourceNames) {
      var scriptName = resourceName[_resourcePrefix.Length..]
        .Replace(".sql", string.Empty);

      var sql = _readEmbeddedResource(resourceName);

      // Replace __SCHEMA__ placeholder with configured schema name
      sql = MigrationConstants.Apply(sql.Replace("__SCHEMA__", _schemaName));

      migrations.Add(new MigrationScript(scriptName, sql));
    }

    return migrations;
  }

  /// <summary>
  /// Gets a specific migration script by name.
  /// </summary>
  /// <param name="scriptName">Name of the script (without .sql extension)</param>
  /// <returns>Migration script, or null if not found</returns>
  public MigrationScript? GetMigration(string scriptName) {
    var resourceName = $"{_resourcePrefix}{scriptName}.sql";

    if (!_assembly.GetManifestResourceNames().Contains(resourceName)) {
      return null;
    }

    var sql = _readEmbeddedResource(resourceName);
    sql = MigrationConstants.Apply(sql.Replace("__SCHEMA__", _schemaName));

    return new MigrationScript(scriptName, sql);
  }

  private string _readEmbeddedResource(string resourceName) =>
    EmbeddedText.Read(_assembly, resourceName, $"Embedded resource not found: {resourceName}");
}

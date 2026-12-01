// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Testing.Containers;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>How a <see cref="SchemaStep"/> is applied.</summary>
internal enum SchemaStepKind {
  /// <summary>Sent whole, as one command.</summary>
  Script,

  /// <summary>Applied as the runner applies a migration file: in a transaction of its own, segmented.</summary>
  Migration,
}

/// <summary>One thing the template's build applies, in order.</summary>
internal sealed record SchemaStep(string Name, string Sql, SchemaStepKind Kind);

/// <summary>What <see cref="DapperSchemaTemplate.EnsureTemplateAsync"/> found under the template's name.</summary>
internal enum TemplateOutcome {
  /// <summary>Nothing was there; the template was built.</summary>
  Built,

  /// <summary>A template was there and is used as it is.</summary>
  Reused,

  /// <summary>A database that was not a finished template was there; it was replaced.</summary>
  Rebuilt,
}

/// <summary>RED stub (#2725).</summary>
internal static class DapperSchemaTemplate {
  internal const string TEMPLATE_PREFIX = "dptmpl";
  internal const int NAME_HASH_LENGTH = 32;
  internal const string INFRASTRUCTURE_STEP = "infrastructure-schema";
  internal const string RETIRED_TABLE_STEP = "retired-receptor-table";
  internal static readonly (string Table, string Column)[] RenewedPerCopy = [];
  internal static readonly (string Table, string Column)[] LocalRowKeys = [];
  internal static readonly string[] ReidentifyStatements = [];
  internal static IReadOnlyList<SchemaStep> Steps => throw new NotImplementedException();
  internal static string Fingerprint => throw new NotImplementedException();
  internal static string TemplateName => throw new NotImplementedException();
  internal static string MigrationsDirectory() => throw new NotImplementedException();
  internal static string ComputeFingerprint(IEnumerable<SchemaStep> steps) => throw new NotImplementedException();
  internal static string MarkerFor(string fingerprint) => throw new NotImplementedException();
  internal static bool TryReadStamp(string? comment, out DateTimeOffset stamp) => throw new NotImplementedException();
  internal static Task<string> EnsureAsync(CancellationToken cancellationToken) => throw new NotImplementedException();
  internal static Task<PerTestDatabase> CreateDatabaseAsync(string namePrefix, CancellationToken cancellationToken = default) =>
    throw new NotImplementedException();
  internal static Task ApplyStepsAsync(string connectionString, IReadOnlyList<SchemaStep> steps, CancellationToken cancellationToken,
      int maxBatchPasses = 10_000) => throw new NotImplementedException();
  internal static Task<TemplateOutcome> EnsureTemplateAsync(string templateName, string fingerprint,
      Func<string, CancellationToken, Task> migrate, CancellationToken cancellationToken) => throw new NotImplementedException();
  internal static Task<int> SweepStaleTemplatesAsync(string prefix, string keep, TimeSpan staleAfter, CancellationToken cancellationToken) =>
    throw new NotImplementedException();
}

/// <summary>RED stub (#2725).</summary>
internal sealed class TemplateGate(Func<CancellationToken, Task<string>> ensure) {
  public Task<string> GetAsync(CancellationToken cancellationToken) => throw new NotImplementedException(ensure.ToString());
}

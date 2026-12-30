// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Temporal;

/// <summary>
/// Whose authority a schedule's occurrences run under (#3412). An occurrence fires with no caller, so the schedule
/// states it: a named principal, or the system itself for all tenants, the context background work that belongs to no
/// tenant and no user publishes under (<c>dispatcher.AsSystem().ForAllTenants()</c>).
/// </summary>
/// <docs>fundamentals/temporal/temporal-engine#the-principal-an-occurrence-runs-as</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/OccurrenceRunAsTests.cs:ASystemOccurrence_RunsAsTheSystemForAllTenants_WhateverItsScheduleScopeNamesAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleOccurrenceAddressingTests.cs:ASystemSchedule_StoresNoPrincipal_AndItsOccurrenceSaysItRunsAsTheSystemAsync</tests>
public enum ScheduleRunAs {
  /// <summary>The principal <see cref="ScheduleDefinition.AuthorityPrincipalId"/> names, in the tenant of the schedule's scope.</summary>
  Principal = 0,

  /// <summary>
  /// The system, for all tenants: no principal is named, and <see cref="ScheduleDefinition.AuthorityPrincipalId"/> is left
  /// empty. For work the service does for itself, such as a saga's deadline.
  /// </summary>
  SystemForAllTenants = 1,
}

// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Startup;
using Whizbang.Data.Postgres.DataProtection;

namespace Whizbang.Data.Dapper.Postgres.Tests.DataProtection;

/// <summary>
/// #3186: the Dapper registration reconciles each protected perspective member's stored form as the EF Core one does,
/// through the shared registration: the step that runs before the instance serves, the worker that runs it again on an
/// interval, and the rebuilder's settlement, through both registration overloads.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/PerspectiveProtectedFormsRegistration.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/PostgresSubjectErasureRegistration.cs</code-under-test>
[Category("Integration")]
public class DapperProtectedFormsRegistrationTests : PostgresTestBase {
  private static readonly KeyValuePair<string, string>[] _noPerspectives = [];

  [Test]
  public async Task AddWhizbangPostgres_ReconcilesProtectedForms_ThroughBothOverloadsAsync() {
    var perspectiveEntries = new ServiceCollection();
    perspectiveEntries.AddWhizbangPostgres(ConnectionString, new JsonSerializerOptions(), initializeSchema: false, _noPerspectives);
    var schemaSql = new ServiceCollection();
    schemaSql.AddWhizbangPostgres(ConnectionString, new JsonSerializerOptions(), initializeSchema: false, perspectiveSchemaSql: null, configureOptions: null);

    foreach (var services in new[] { perspectiveEntries, schemaSql }) {
      await Assert.That(services.Count(d => d.ServiceType == typeof(IStartupStep)
          && d.ImplementationFactory is Func<IServiceProvider, PerspectiveProtectedFormsStartupStep>)).IsEqualTo(1);
      await Assert.That(services.Count(d => d.ServiceType == typeof(IHostedService)
          && d.ImplementationFactory is Func<IServiceProvider, StartupStageGatedService<PerspectiveProtectedFormsWorker>>)).IsEqualTo(1);
      await Assert.That(services.Count(d => d.ServiceType == typeof(IPerspectiveRewriteSettlement))).IsEqualTo(1);
    }
  }
}

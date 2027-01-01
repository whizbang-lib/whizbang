// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Configuration;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Security;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres;
using Whizbang.Data.Postgres.Operations;

namespace Whizbang.Data.Postgres.DataProtection.Integration.Tests;

/// <summary>
/// #3186, end to end over a protected drain: a member whose service default changes between instances of a rolling
/// deploy. Ciphertext to plaintext: the new instance reads the member opened and refuses to filter on it while an instance
/// writing ciphertext is live, records the change once it is gone, queues the rebuild, and after the rebuild has rewritten
/// the rows the member is plaintext in the database and queryable. Plaintext to ciphertext: the old instance learns of the
/// change when it next reconciles and stops projecting and filtering the member in the database, so it never hands back
/// the envelope a newer instance wrote as the member's value. Either way, an instance reads a row written in the other
/// form as its value.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/PerspectiveProtectedForms.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/QueryTranslation/ProtectedQueryRewriter.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Perspectives/PerspectiveRebuilder.cs</code-under-test>
[Category("Integration")]
[Category("Postgres")]
public class ProtectedStorageChangeTests {
  private const string EMAIL = "convert-me@example.com";
  private const string LATER = "sealed-later@example.com";

#pragma warning disable WHIZ152, WHIZ308 // the queries below filter a protected member on purpose: whether the guard allows it is the point
  [Test]
  [Timeout(300_000)]
  public async Task CiphertextToPlaintext_IsOpenedAndRefusedUntilTheRebuildRewroteTheRows_ThenQueryableAsync(CancellationToken cancellationToken) {
    await using var databases = await ProtectedDrainDatabases.CreateAsync();
    var table = await databases.TableAsync();
    await using var old = await ErasureService.StartAsync(databases, cancellationToken, withWorkers: true);
    var oldForms = _forms(databases, old.Services, ProtectedDrainWorkers.Instance.InstanceId, table, []);
    await oldForms.ReconcileAsync(cancellationToken);
    var enrollment = (Guid)TrackedGuid.New();
    await old.CommitAndDrainAsync(enrollment, _opened(enrollment, EMAIL), applications: 1, cancellationToken);
    var sealedRow = await databases.TextOfAsync(table, cancellationToken);

    var queued = new List<OperationRequest>();
    var newInstance = (Guid)TrackedGuid.New();
    await using var current = await databases.ServicesAsync(configure: services => {
      services.AddSingleton(Options.Create(new DataProtectionOptions { DefaultProjectionStorage = ProtectedStorage.Plaintext }));
      services.AddSingleton<IPerspectiveRewriteSettlement>(sp => _forms(databases, sp, newInstance, table, queued));
      // The rebuild reads the streams back as the generated registration lets it.
      services.AddScoped<IEventStoreQuery>(sp => new EFCoreFilterableEventStoreQuery(sp.GetRequiredService<ProtectedDrainDbContext>()));
    });
    var forms = current.GetServices<IPerspectiveRewriteSettlement>().OfType<PerspectiveProtectedForms>().Single();
    var leases = current.GetRequiredService<ProtectedPayloadLeases>();

    var whileMixed = await forms.ReconcileAsync(cancellationToken);
    var openedWhileMixed = await _emailsAsync(current, table, cancellationToken);
    var filterWhileMixed = await _filterAsync(current, table, EMAIL, cancellationToken);

    await old.StopAsync();
    await old.ExecuteAsync(
      $"UPDATE wh_service_instances SET last_heartbeat_at = clock_timestamp() - INTERVAL '1 hour' WHERE instance_id = '{ProtectedDrainWorkers.Instance.InstanceId}'",
      cancellationToken);
    var onceAlone = await forms.ReconcileAsync(cancellationToken);
    var openedWhileConverting = await _emailsAsync(current, table, cancellationToken);
    var filterWhileConverting = await _filterAsync(current, table, EMAIL, cancellationToken);
    var rebuilt = await current.GetRequiredService<IPerspectiveRebuilder>().RebuildBlueGreenAsync(queued.Single().PerspectiveName, cancellationToken);
    var plainRow = await databases.TextOfAsync(table, cancellationToken);
    var filterOnceSettled = await _filterAsync(current, table, EMAIL, cancellationToken);
    var readByTheOldConfiguration = await _readEmailAsync(old.Services, table, enrollment, cancellationToken);

    await Assert.That(sealedRow).DoesNotContain(EMAIL).Because("the old instance writes the member sealed");
    await Assert.That(whileMixed.Queued).IsEqualTo(0).Because("a live instance still writes ciphertext, which would undo a rebuild");
    await Assert.That(openedWhileMixed).IsEquivalentTo(new string?[] { EMAIL }).Because("an unsettled member is opened on read, never projected as stored");
    await Assert.That(filterWhileMixed).IsTypeOf<ProtectedDataException>();
    await Assert.That(onceAlone.Queued).IsEqualTo(1);
    await Assert.That(queued.Single().PerspectiveName).IsEqualTo(ProtectedDrainDatabases.PerspectiveName);
    await Assert.That(openedWhileConverting).IsEquivalentTo(new string?[] { EMAIL });
    await Assert.That(filterWhileConverting).IsTypeOf<ProtectedDataException>()
      .Because("the rows still hold the envelope until the rebuild rewrites them");
    await Assert.That(rebuilt.Success).IsTrue().Because(rebuilt.Error ?? "");
    await Assert.That(plainRow).Contains(EMAIL).Because("the rebuild rewrote the row in the new form");
    await Assert.That(leases.Conversions.IsUnsettled(typeof(EnrollmentModel), nameof(EnrollmentModel.Email))).IsFalse();
    await Assert.That(filterOnceSettled).IsEqualTo(1);
    await Assert.That(readByTheOldConfiguration).IsEqualTo(EMAIL)
      .Because("an instance that writes ciphertext reads a plaintext row as its value, never as an envelope");
  }

  [Test]
  [Timeout(300_000)]
  public async Task PlaintextToCiphertext_TheOldInstanceStopsQueryingTheMemberInTheDatabase_AndReadsTheEnvelopeOpenedAsync(
      CancellationToken cancellationToken) {
    await using var databases = await ProtectedDrainDatabases.CreateAsync();
    var table = await databases.TableAsync();
    static void Plaintext(IServiceCollection services) =>
      services.AddSingleton(Options.Create(new DataProtectionOptions { DefaultProjectionStorage = ProtectedStorage.Plaintext }));
    await using var old = await ErasureService.StartAsync(databases, cancellationToken, withWorkers: true, configure: Plaintext);
    var oldForms = _forms(databases, old.Services, ProtectedDrainWorkers.Instance.InstanceId, table, []);
    await oldForms.ReconcileAsync(cancellationToken);
    var first = (Guid)TrackedGuid.New();
    await old.CommitAndDrainAsync(first, _opened(first, EMAIL), applications: 1, cancellationToken);
    var filterBefore = await _filterAsync(old.Services, table, EMAIL, cancellationToken);
    await old.StopAsync();

    await using var current = await ErasureService.StartAsync(databases, cancellationToken, withWorkers: true);
    var queued = new List<OperationRequest>();
    var newInstance = (Guid)TrackedGuid.New();
    await _liveAsync(current, newInstance, cancellationToken);
    var forms = _forms(databases, current.Services, newInstance, table, queued);
    var recorded = await forms.ReconcileAsync(cancellationToken);
    var second = (Guid)TrackedGuid.New();
    await current.CommitAndDrainAsync(second, _opened(second, LATER), applications: 1, cancellationToken);
    var rows = await databases.TextOfAsync(table, cancellationToken);
    await oldForms.ReconcileAsync(cancellationToken);
    var projectedByTheOld = await _emailsAsync(old.Services, table, cancellationToken);
    var filterByTheOld = await _filterAsync(old.Services, table, EMAIL, cancellationToken);
    var readByTheOld = await _readEmailAsync(old.Services, table, second, cancellationToken);
    var readByTheNew = await _readEmailAsync(current.Services, table, first, cancellationToken);

    await Assert.That(filterBefore).IsEqualTo(1).Because("a settled plaintext member is queried as any other");
    await Assert.That(recorded.Queued).IsEqualTo(0).Because("the old instance is live and writes plaintext, so the rows are rewritten once it is gone");
    await Assert.That(rows).Contains(EMAIL).And.DoesNotContain(LATER).Because("the new instance writes the member sealed");
    await Assert.That(projectedByTheOld).IsEquivalentTo(new string?[] { EMAIL, LATER })
      .Because("once the change is recorded, the old instance opens the member on read instead of projecting the envelope");
    await Assert.That(filterByTheOld).IsTypeOf<ProtectedDataException>();
    await Assert.That(readByTheOld).IsEqualTo(LATER).Because("an instance that writes plaintext reads an envelope opened, never as the value");
    await Assert.That(readByTheNew).IsEqualTo(EMAIL);
  }

  // A second instance of the service, live as the registry counts it.
  private static Task _liveAsync(ErasureService service, Guid instance, CancellationToken ct) =>
    service.ExecuteAsync($$"""
      INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at, metadata)
      VALUES ('{{instance}}', 'protected-drain-svc', 'second-host', 2, NOW(), NOW(), '{}'::jsonb)
      """, ct);

  private static EnrollmentOpened _opened(Guid enrollment, string email) =>
    new() { EnrollmentId = enrollment, Email = email, Score = 7, Region = "US" };

  private static PerspectiveProtectedForms _forms(
      ProtectedDrainDatabases databases, IServiceProvider services, Guid instance, string table, List<OperationRequest> queued) =>
    new(new PerspectiveProtectedForms.Setup(
      async ct => {
        var connection = new NpgsqlConnection(databases.ConnectionString);
        await connection.OpenAsync(ct);
        return connection;
      },
      null, instance, services.GetRequiredService<ProtectedPayloadLeases>(),
      () => [(ProtectedDrainDatabases.PerspectiveName, table, typeof(EnrollmentModel))],
      (request, _) => {
        queued.Add(request);
        return Task.FromResult(true);
      },
      TimeSpan.FromHours(1)));

  private static EFCorePostgresLensQuery<EnrollmentModel> _lens(IServiceProvider scoped, IServiceProvider root, string table) =>
    new(scoped.GetRequiredService<ProtectedDrainDbContext>(), table, root.GetRequiredService<IScopeContextAccessor>(),
      Options.Create(new WhizbangCoreOptions { DefaultQueryScope = QueryScope.Global }));

  // Every row's email, as a projection of the one member asks for it.
  private static async Task<List<string?>> _emailsAsync(IServiceProvider services, string table, CancellationToken ct) {
    await using var scope = services.CreateAsyncScope();
    return await EntityFrameworkQueryableExtensions.ToListAsync(_lens(scope.ServiceProvider, services, table).Query.Select(r => r.Data.Email), ct);
  }

  // How many rows a filter on the member finds, or the exception the guard refused it with.
  private static async Task<object> _filterAsync(IServiceProvider services, string table, string email, CancellationToken ct) {
    await using var scope = services.CreateAsyncScope();
    try {
      return await _lens(scope.ServiceProvider, services, table).Query.Where(r => r.Data.Email == email).CountAsync(ct);
    } catch (ProtectedDataException refused) {
      return refused;
    }
  }

  private static async Task<string?> _readEmailAsync(IServiceProvider services, string table, Guid enrollment, CancellationToken ct) {
    await using var scope = services.CreateAsyncScope();
    return (await _lens(scope.ServiceProvider, services, table).GetByIdAsync(enrollment, ct))?.Email;
  }
#pragma warning restore WHIZ152, WHIZ308
}

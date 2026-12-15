// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Perspectives.Sync;
using Whizbang.Core.Security;
using Whizbang.Core.Startup;
using Whizbang.Data.EFCore.Custom;
using Whizbang.Data.EFCore.Postgres;
using Whizbang.NativeAot.Integration.Tests.Infrastructure;

namespace Whizbang.NativeAot.Integration.Tests.EFCore;

// Compiled only when WhizbangNativeAotEFCore is true (the project file): the EF Core stores cannot run under native
// AOT until #3105. These are #3105's acceptance tests.

/// <summary>A strong id the stored model and its events carry.</summary>
[WhizbangId]
public readonly partial struct NativeInvoiceId;

/// <summary>Raises an invoice.</summary>
public sealed record NativeInvoiceRaised([property: StreamId] Guid StreamId, NativeInvoiceId Invoice, decimal Amount) : IEvent;

/// <summary>Pays an invoice.</summary>
public sealed record NativeInvoicePaid([property: StreamId] Guid StreamId, string Reference) : IEvent;

/// <summary>The stored form of an invoice.</summary>
public sealed record NativeInvoiceModel {
  [StreamId]
  public Guid StreamId { get; init; }
  public NativeInvoiceId Invoice { get; init; }
  public decimal Amount { get; init; }
  public string? PaidWith { get; init; }
}

/// <summary>Folds the invoice events into <see cref="NativeInvoiceModel"/>.</summary>
public sealed class NativeInvoicePerspective : IPerspectiveFor<NativeInvoiceModel, NativeInvoiceRaised, NativeInvoicePaid> {
  public NativeInvoiceModel Apply(NativeInvoiceModel currentData, NativeInvoiceRaised @event) =>
    currentData with { StreamId = @event.StreamId, Invoice = @event.Invoice, Amount = @event.Amount };

  public NativeInvoiceModel Apply(NativeInvoiceModel currentData, NativeInvoicePaid @event) =>
    currentData with { PaidWith = @event.Reference };
}

/// <summary>The application's context, as a consumer declares it; the generator adds the Whizbang tables.</summary>
[WhizbangDbContext(Schema = "public")]
public partial class NativeAotDbContext(DbContextOptions<NativeAotDbContext> options) : DbContext(options) {
}

/// <summary>
/// The EF Core PostgreSQL driver end to end under native AOT (#3121, #3105): migrations at startup, events published
/// through the dispatcher, the perspective applied by the worker, and the stored model read back.
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres</code-under-test>
public class EFCorePerspectiveTests {
  [Test]
  public async Task PublishedEvents_AreAppliedByThePerspective_AndReadBackAsync(CancellationToken cancellationToken) {
    await using var database = await NativePostgres.CreateDatabaseAsync(cancellationToken);

    var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:db"] = database.ConnectionString });
    builder.Logging.SetMinimumLevel(LogLevel.Warning);
    builder.Services.Configure<SchemaInitializationOptions>(o => o.NonBlockingSchemaInit = false);
    _ = builder.Services.AddWhizbang().WithEFCore<NativeAotDbContext>().WithDriver.Postgres;
    builder.Services.Replace(ServiceDescriptor.Singleton(new MessageSecurityOptions { AllowAnonymous = true }));
    using var host = builder.Build();
    await host.StartAsync(cancellationToken);
    try {
      await host.Services.GetRequiredService<IStartupReadySignal>().WaitForReadyAsync(cancellationToken);
      var streamId = Guid.CreateVersion7();
      var invoice = NativeInvoiceId.From(Guid.CreateVersion7());
      var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      using var subscription = host.Services.GetRequiredService<IPerspectiveSyncSignaler>()
        .Subscribe(typeof(NativeInvoicePerspective), _ => applied.TrySetResult());

      var dispatcher = host.Services.GetRequiredService<IDispatcher>();
      await dispatcher.PublishAsync(new NativeInvoiceRaised(streamId, invoice, 99.95m));
      await dispatcher.PublishAsync(new NativeInvoicePaid(streamId, "ref-1"));

      NativeInvoiceModel? row = null;
      while (row?.PaidWith is null) {
        var signal = applied.Task;
        await using (var scope = host.Services.CreateAsyncScope()) {
          row = await scope.ServiceProvider.GetRequiredService<IPerspectiveStore<NativeInvoiceModel>>()
            .GetByStreamIdAsync(streamId, cancellationToken);
        }
        if (row?.PaidWith is null) {
          await signal.WaitAsync(cancellationToken);
          applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
      }

      await Assert.That(row.Invoice).IsEqualTo(invoice);
      await Assert.That(row.Amount).IsEqualTo(99.95m);
      await Assert.That(row.PaidWith).IsEqualTo("ref-1");
    } finally {
      await host.StopAsync(CancellationToken.None);
    }
  }
}

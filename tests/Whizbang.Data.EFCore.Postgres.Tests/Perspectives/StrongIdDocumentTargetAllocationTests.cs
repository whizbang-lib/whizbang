// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.EFCore.Postgres.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// Round 9: naming the schemas a flush writes to costs the same however many rows the context tracks. Reading them
/// through <c>ChangeTracker.Entries()</c> built an <c>EntityEntry</c> for every tracked row on every flush.
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/Perspectives/StrongIdDocumentTarget.cs</code-under-test>
/// <docs>fundamentals/identity/whizbang-ids#stored-form-switch</docs>
[Category("Unit")]
[Category("Shard2")]
public class StrongIdDocumentTargetAllocationTests {
  public sealed class Row {
    public Guid Id { get; set; }
  }

  public sealed class HeldRow {
    public Guid Id { get; set; }
  }

  private sealed class RowContext(DbContextOptions<RowContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      modelBuilder.Entity<Row>(e => e.ToTable("rows", "open_schema"));
      modelBuilder.Entity<HeldRow>(e => e.ToTable("held_rows", "held_schema"));
    }
  }

  /// <summary>A context tracking <paramref name="rows"/> unchanged rows in one schema and one in another; it never connects.</summary>
  private static RowContext _tracking(int rows) {
    var context = new RowContext(new DbContextOptionsBuilder<RowContext>()
      .UseNpgsql("Host=localhost;Database=never_opened")
      .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options);
    for (var i = 0; i < rows; i++) {
      context.Attach(new Row { Id = Guid.CreateVersion7() });
    }
    context.Attach(new HeldRow { Id = Guid.CreateVersion7() });
    return context;
  }

  /// <summary>The bytes this thread allocates taking and leaving the scope once, after one warm pass.</summary>
  private static long _allocatedNaming(RowContext context) {
    StrongIdDocumentTarget.OfTracked(context).Dispose();
    var before = GC.GetAllocatedBytesForCurrentThread();
    StrongIdDocumentTarget.OfTracked(context).Dispose();
    return GC.GetAllocatedBytesForCurrentThread() - before;
  }

  [Test]
  public async Task NamingTheTrackedSchemas_AllocatesTheSame_WhateverTheRowCountAsync() {
    await using var few = _tracking(10);
    await using var many = _tracking(5_000);

    var (fewBytes, manyBytes) = (_allocatedNaming(few), _allocatedNaming(many));

    await Assert.That(manyBytes - fewBytes).IsLessThan(1_024)
      .Because($"10 rows took {fewBytes} bytes and 5,000 took {manyBytes}; the cost belongs to the schemas, not the rows");
  }
}

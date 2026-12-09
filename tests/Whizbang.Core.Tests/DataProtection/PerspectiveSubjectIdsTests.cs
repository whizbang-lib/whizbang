// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Startup;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.DataProtection;

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>
/// How a read model's table records its subjects (#2980): the trigger arguments each kind of subject id member gives, and
/// which connection the step that adds the column changes the tables with. No connection is opened.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/PerspectiveSubjectIds.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/PostgresSubjectErasureRegistration.cs</code-under-test>
public class PerspectiveSubjectIdsTests {
  internal sealed record InDocumentOwner(Guid OwnerId, string? Email);
  internal sealed record ColumnOwner(Guid OwnerId, string? Email);
  internal sealed record ExtractedOwner(Guid OwnerId, string? Email);
  internal sealed record NoSubject(string? Email);

  private static readonly ProtectedMember _email = new("Email", DataClass.PersonalData, "Contact", 0) { Storage = ProtectedStorage.Plaintext };

  static PerspectiveSubjectIdsTests() {
    ProtectedTypes.RegisterDocument(typeof(InDocumentOwner), static p => [((InDocumentOwner)p).OwnerId], ["ownerId"], [_email], ["OwnerId"]);
    ProtectedTypes.RegisterDocument(typeof(ColumnOwner), static p => [((ColumnOwner)p).OwnerId], ["ownerId"], [_email], ["OwnerId"]);
    PerspectivePhysicalFieldRegistry.Register(typeof(ColumnOwner), "OwnerId", "owner_id", FieldStorageMode.Split);
    ProtectedTypes.RegisterDocument(typeof(ExtractedOwner), static p => [((ExtractedOwner)p).OwnerId], ["ownerId"], [_email], ["OwnerId"]);
    PerspectivePhysicalFieldRegistry.Register(typeof(ExtractedOwner), "OwnerId", "owner_id", FieldStorageMode.Extracted);
    // A declaration the analyzer refuses (WHIZ149) whose error was suppressed: a protected member and no subject id member.
    ProtectedTypes.RegisterDocument(typeof(NoSubject), static _ => [], [], [_email], []);
  }

  [Test]
  public async Task ArgumentsFor_ASubjectInTheDocument_IsReadByItsJsonNameAsync() {
    await Assert.That(PerspectiveSubjectIds.ArgumentsFor(typeof(InDocumentOwner))).IsEquivalentTo(["j:ownerId"]);
  }

  [Test]
  public async Task ArgumentsFor_ASubjectSplitIntoItsOwnColumn_IsReadFromTheColumnAsync() {
    await Assert.That(PerspectiveSubjectIds.ArgumentsFor(typeof(ColumnOwner))).IsEquivalentTo(["c:owner_id"]);
  }

  [Test]
  public async Task ArgumentsFor_AnExtractedSubject_StaysInTheDocument_SoIsReadByItsJsonNameAsync() {
    await Assert.That(PerspectiveSubjectIds.ArgumentsFor(typeof(ExtractedOwner))).IsEquivalentTo(["j:ownerId"]);
  }

  [Test]
  public async Task ArgumentsFor_AProtectedModelNamingNoSubject_RecordsNoneAsync() {
    await Assert.That(PerspectiveSubjectIds.ArgumentsFor(typeof(NoSubject))).IsNull()
      .Because("a table whose model names no subject gets no subject column");
  }

  [Test]
  public async Task Register_WithoutASchemaRole_ChangesTheTablesOnTheServicesOwnConnectionAsync() {
    var archive = _archive();

    var target = _targetOf(archive, openForSchema: null);

    await Assert.That(ReferenceEquals(target.OpenForSchema, archive.Open)).IsTrue();
    await Assert.That(ReferenceEquals(target.Open, archive.Open)).IsTrue();
    await Assert.That(target.Schema).IsEqualTo("svc");
  }

  [Test]
  public async Task Register_WhenTheDriverHasNoSchemaRoleConfigured_ChangesTheTablesOnTheServicesOwnConnectionAsync() {
    var archive = _archive();

    var target = _targetOf(archive, static _ => null);

    await Assert.That(ReferenceEquals(target.OpenForSchema, archive.Open)).IsTrue()
      .Because("a driver that offers a schema role but has none configured falls back to the service's connection");
    await Assert.That(ReferenceEquals(target.Open, archive.Open)).IsTrue();
  }

  [Test]
  public async Task Register_WithASchemaRole_ChangesTheTablesAsThatRole_AndFillsRowsOnTheServicesConnectionAsync() {
    var archive = _archive();
    Func<CancellationToken, ValueTask<NpgsqlConnection>> schemaRole = static _ => throw new InvalidOperationException("not opened");

    var target = _targetOf(archive, _ => schemaRole);

    await Assert.That(ReferenceEquals(target.OpenForSchema, schemaRole)).IsTrue();
    await Assert.That(ReferenceEquals(target.Open, archive.Open)).IsTrue().Because("the rows are filled as the service, not the schema role");
  }

  private static PostgresArchiveConnection _archive() =>
    new(static _ => throw new InvalidOperationException("not opened"), "svc");

  private static PerspectiveSubjectIdsStartupStep.Target _targetOf(
      PostgresArchiveConnection archive,
      Func<IServiceProvider, Func<CancellationToken, ValueTask<NpgsqlConnection>>?>? openForSchema) {
    var services = new ServiceCollection();
    services.AddSingleton(archive);
    PostgresSubjectErasureRegistration.Register(services, openForSchema);
    using var provider = services.BuildServiceProvider();
    return provider.GetServices<IStartupStep>().OfType<PerspectiveSubjectIdsStartupStep>().Single().Here;
  }
}

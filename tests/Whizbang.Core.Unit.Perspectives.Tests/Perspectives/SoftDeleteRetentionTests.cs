// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>A model whose perspective archives its deleted records on their own after a week.</summary>
public sealed class RetainedLivesModel {
  [StreamId]
  public Guid Id { get; set; }
}

/// <summary>A model whose perspective archives its deleted records on their own, after the consumer's time.</summary>
public sealed class RetainedLivesDefaultTimeModel {
  [StreamId]
  public Guid Id { get; set; }
}

/// <summary>A model whose perspective declares nothing.</summary>
public sealed class UndeclaredLivesModel {
  [StreamId]
  public Guid Id { get; set; }
}

public sealed record RetainedLivesTouched : IEvent {
  [StreamId]
  public Guid StreamId { get; init; }
}

[DeletedLives(DeletedLivesRetention.ArchiveSeparately, ArchiveAfterDays = 7)]
public sealed class RetainedLivesPerspective : IPerspectiveFor<RetainedLivesModel, RetainedLivesTouched> {
  public RetainedLivesModel Apply(RetainedLivesModel currentData, RetainedLivesTouched @event) => currentData;
}

[DeletedLives(DeletedLivesRetention.ArchiveSeparately)]
public sealed class RetainedLivesDefaultTimePerspective : IPerspectiveFor<RetainedLivesDefaultTimeModel, RetainedLivesTouched> {
  public RetainedLivesDefaultTimeModel Apply(RetainedLivesDefaultTimeModel currentData, RetainedLivesTouched @event) => currentData;
}

public sealed class UndeclaredLivesPerspective : IPerspectiveFor<UndeclaredLivesModel, RetainedLivesTouched> {
  public UndeclaredLivesModel Apply(UndeclaredLivesModel currentData, RetainedLivesTouched @event) => currentData;
}

/// <summary>
/// Where a model's soft-deleted records are kept (#3063), in layers: the built-in default, the consumer's
/// <see cref="PerspectiveSoftDeleteOptions"/>, then the perspective's <see cref="DeletedLivesAttribute"/>, which the
/// generated runner registers.
/// </summary>
/// <docs>fundamentals/perspectives/perspectives-with-actions#retention-of-deleted-records</docs>
public class SoftDeleteRetentionTests {
  [Test]
  public async Task AModelWithNoAttribute_TakesTheConsumersDefault_OrTheBuiltInOneAsync() {
    var (builtIn, _) = PerspectiveSoftDeleteRetention.Resolve(typeof(UndeclaredLivesModel), new PerspectiveSoftDeleteOptions());
    var (consumer, consumerAfter) = PerspectiveSoftDeleteRetention.Resolve(typeof(UndeclaredLivesModel), new PerspectiveSoftDeleteOptions {
      DeletedLives = DeletedLivesRetention.ArchiveSeparately,
      ArchiveDeletedLivesAfter = TimeSpan.FromDays(3),
    });

    await Assert.That(builtIn).IsEqualTo(DeletedLivesRetention.KeepUntilStreamArchived);
    await Assert.That(consumer).IsEqualTo(DeletedLivesRetention.ArchiveSeparately);
    await Assert.That(consumerAfter).IsEqualTo(TimeSpan.FromDays(3));
  }

  [Test]
  public async Task APerspectivesAttribute_OutranksTheConsumersDefault_FieldByFieldAsync() {
    var consumer = new PerspectiveSoftDeleteOptions {
      DeletedLives = DeletedLivesRetention.KeepUntilStreamArchived,
      ArchiveDeletedLivesAfter = TimeSpan.FromDays(3),
    };

    var (declared, declaredAfter) = PerspectiveSoftDeleteRetention.Resolve(typeof(RetainedLivesModel), consumer);
    var (retentionOnly, retentionOnlyAfter) = PerspectiveSoftDeleteRetention.Resolve(typeof(RetainedLivesDefaultTimeModel), consumer);

    await Assert.That(declared).IsEqualTo(DeletedLivesRetention.ArchiveSeparately);
    await Assert.That(declaredAfter).IsEqualTo(TimeSpan.FromDays(7));
    await Assert.That(retentionOnly).IsEqualTo(DeletedLivesRetention.ArchiveSeparately);
    await Assert.That(retentionOnlyAfter).IsEqualTo(TimeSpan.FromDays(3))
      .Because("an attribute that names no time takes the consumer's");
  }

  // The generator reads the attribute from source and registers what it says (PerspectiveRunnerGenerator); built at run
  // time it says the same: the retention it was given, and no archive time of its own unless one is named.
  [Test]
  public async Task TheAttribute_SaysTheRetentionItWasGiven_AndNoArchiveTimeUnlessNamedAsync() {
    var declared = new DeletedLivesAttribute(DeletedLivesRetention.ArchiveSeparately);
    var timed = new DeletedLivesAttribute(DeletedLivesRetention.ArchiveSeparately) { ArchiveAfterDays = 7 };

    await Assert.That(declared.Retention).IsEqualTo(DeletedLivesRetention.ArchiveSeparately);
    await Assert.That(declared.ArchiveAfterDays).IsEqualTo(-1).Because("a negative time takes the consumer's");
    await Assert.That(timed.ArchiveAfterDays).IsEqualTo(7);
  }

  [Test]
  public async Task ADeclaration_IsFoundByTheModelsStoredTypeName_AndAnyOtherNameTakesTheConsumersAsync() {
    var consumer = new PerspectiveSoftDeleteOptions {
      DeletedLives = DeletedLivesRetention.KeepUntilStreamArchived,
      ArchiveDeletedLivesAfter = TimeSpan.FromDays(3),
    };

    // The name as wh_perspective_registry.clr_type_name stores it: no assembly, '+' for a nested type.
    var (declared, declaredAfter) = PerspectiveSoftDeleteRetention.Resolve(
      TypeNameFormatter.FormatClrTypeName(typeof(RetainedLivesModel)), consumer);
    var (undeclared, undeclaredAfter) = PerspectiveSoftDeleteRetention.Resolve(
      TypeNameFormatter.FormatClrTypeName(typeof(UndeclaredLivesModel)), consumer);

    await Assert.That(declared).IsEqualTo(DeletedLivesRetention.ArchiveSeparately);
    await Assert.That(declaredAfter).IsEqualTo(TimeSpan.FromDays(7));
    await Assert.That(undeclared).IsEqualTo(DeletedLivesRetention.KeepUntilStreamArchived);
    await Assert.That(undeclaredAfter).IsEqualTo(TimeSpan.FromDays(3));
  }

  [Test]
  public async Task ADeclarationOfATypeWithNoName_IsFoundByItsTypeOnlyAsync() {
    // A generic parameter has no CLR full name: it is registered by its type, and no name can find it.
    var parameter = typeof(List<>).GetGenericArguments()[0];

    PerspectiveSoftDeleteRetention.Register(parameter, DeletedLivesRetention.ArchiveSeparately, 2);
    var (byType, byTypeAfter) = PerspectiveSoftDeleteRetention.Resolve(parameter, new PerspectiveSoftDeleteOptions());

    await Assert.That(byType).IsEqualTo(DeletedLivesRetention.ArchiveSeparately);
    await Assert.That(byTypeAfter).IsEqualTo(TimeSpan.FromDays(2));
  }
}

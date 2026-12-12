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
    var builtIn = PerspectiveSoftDeleteRetention.Resolve(typeof(UndeclaredLivesModel), new PerspectiveSoftDeleteOptions());
    var consumer = PerspectiveSoftDeleteRetention.Resolve(typeof(UndeclaredLivesModel), new PerspectiveSoftDeleteOptions {
      DeletedLives = DeletedLivesRetention.ArchiveSeparately,
      ArchiveDeletedLivesAfter = TimeSpan.FromDays(3),
    });

    await Assert.That(builtIn.Retention).IsEqualTo(DeletedLivesRetention.KeepUntilStreamArchived);
    await Assert.That(consumer.Retention).IsEqualTo(DeletedLivesRetention.ArchiveSeparately);
    await Assert.That(consumer.ArchiveAfter).IsEqualTo(TimeSpan.FromDays(3));
  }

  [Test]
  public async Task APerspectivesAttribute_OutranksTheConsumersDefault_FieldByFieldAsync() {
    var consumer = new PerspectiveSoftDeleteOptions {
      DeletedLives = DeletedLivesRetention.KeepUntilStreamArchived,
      ArchiveDeletedLivesAfter = TimeSpan.FromDays(3),
    };

    var declared = PerspectiveSoftDeleteRetention.Resolve(typeof(RetainedLivesModel), consumer);
    var declaredRetentionOnly = PerspectiveSoftDeleteRetention.Resolve(typeof(RetainedLivesDefaultTimeModel), consumer);

    await Assert.That(declared.Retention).IsEqualTo(DeletedLivesRetention.ArchiveSeparately);
    await Assert.That(declared.ArchiveAfter).IsEqualTo(TimeSpan.FromDays(7));
    await Assert.That(declaredRetentionOnly.Retention).IsEqualTo(DeletedLivesRetention.ArchiveSeparately);
    await Assert.That(declaredRetentionOnly.ArchiveAfter).IsEqualTo(TimeSpan.FromDays(3))
      .Because("an attribute that names no time takes the consumer's");
  }
}

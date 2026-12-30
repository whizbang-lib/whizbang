// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Whizbang.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Data.EFCore.Custom;

namespace Whizbang.Data.EFCore.Postgres.CompiledModel.Tests;

/// <summary>An event a perspective of the fixture context applies.</summary>
public record ParcelShipped : IEvent {
  /// <summary>The parcel's stream.</summary>
  [StreamId] public Guid ParcelId { get; init; }

  /// <summary>Where it went.</summary>
  public string Destination { get; init; } = string.Empty;
}

/// <summary>The perspective's model, stored as a jsonb document the containment rewrite filters.</summary>
public record ParcelView {
  /// <summary>The parcel's stream.</summary>
  [StreamId] public Guid ParcelId { get; init; }

  /// <summary>Where it went.</summary>
  public string Destination { get; init; } = string.Empty;
}

/// <summary>Gives the fixture context a perspective, so its model carries a perspective row as a generated one does.</summary>
public class ParcelPerspective : IPerspectiveFor<ParcelView, ParcelShipped> {
  /// <inheritdoc />
  public ParcelView Apply(ParcelView currentData, ParcelShipped eventData) =>
    currentData with { ParcelId = eventData.ParcelId, Destination = eventData.Destination };
}

/// <summary>A context the Whizbang generator configures: infrastructure tables, the perspective, the containment opt-in.</summary>
[WhizbangDbContext(Schema = "public")]
public partial class CompiledModelDbContext(DbContextOptions<CompiledModelDbContext> options) : DbContext(options);

/// <summary>An item of a manifest: a collection element that holds a collection of its own.</summary>
public class ManifestItem {
  /// <summary>The item's code.</summary>
  public string Sku { get; set; } = string.Empty;

  /// <summary>A collection inside a collection element, with a setter.</summary>
  public List<string> Notes { get; set; } = [];
}

/// <summary>A nested object of a manifest, holding a collection.</summary>
public class ManifestAddress {
  /// <summary>A collection under a nested object, with a setter.</summary>
  public List<string> Lines { get; set; } = [];
}

/// <summary>An event a manifest perspective applies.</summary>
public record ManifestFiled : IEvent {
  /// <summary>The manifest's stream.</summary>
  [StreamId] public Guid ManifestId { get; init; }
}

/// <summary>A mapped model with a collection in every shape the generated configuration has to reach (#3176).</summary>
public class ManifestView {
  /// <summary>The manifest's stream.</summary>
  [StreamId] public Guid ManifestId { get; set; }

  /// <summary>A collection with a public setter.</summary>
  public List<string> Tags { get; set; } = [];

  /// <summary>An init-only collection, which the configuration leaves on its backing field.</summary>
  public List<string> Frozen { get; init; } = [];

  /// <summary>A scalar, which the configuration leaves alone.</summary>
  public string Title { get; set; } = string.Empty;

  /// <summary>A nested object holding a collection.</summary>
  public ManifestAddress Ship { get; set; } = new();

  /// <summary>A collection of complex elements, each holding a collection.</summary>
  public List<ManifestItem> Items { get; set; } = [];
}

/// <summary>Projects <see cref="ManifestView"/>.</summary>
public class ManifestPerspective : IPerspectiveFor<ManifestView, ManifestFiled> {
  /// <inheritdoc />
  public ManifestView Apply(ManifestView currentData, ManifestFiled eventData) {
    currentData.ManifestId = eventData.ManifestId;
    return currentData;
  }
}

/// <summary>An event a schedule perspective applies.</summary>
public record ScheduleSet : IEvent {
  /// <summary>The schedule's stream.</summary>
  [StreamId] public Guid ScheduleId { get; init; }
}

/// <summary>A mapped model with a member of every temporal kind the canonical form stores (#3320).</summary>
public class ScheduleView {
  /// <summary>The schedule's stream.</summary>
  [StreamId] public Guid ScheduleId { get; set; }

  /// <summary>An instant.</summary>
  public DateTime StartsAt { get; set; }

  /// <summary>An instant carrying an offset.</summary>
  public DateTimeOffset RecordedAt { get; set; }

  /// <summary>A date without a time.</summary>
  public DateOnly Day { get; set; }

  /// <summary>A time of day.</summary>
  public TimeOnly Opens { get; set; }

  /// <summary>A duration.</summary>
  public TimeSpan Length { get; set; }

  /// <summary>A primitive collection of instants, whose element carries the reader/writer.</summary>
  public List<DateTime> Reminders { get; set; } = [];
}

/// <summary>Projects <see cref="ScheduleView"/>.</summary>
public class SchedulePerspective : IPerspectiveFor<ScheduleView, ScheduleSet> {
  /// <inheritdoc />
  public ScheduleView Apply(ScheduleView currentData, ScheduleSet eventData) {
    currentData.ScheduleId = eventData.ScheduleId;
    return currentData;
  }
}

/// <summary>An event a form perspective applies.</summary>
public record FormFiled : IEvent {
  /// <summary>The form's stream.</summary>
  [StreamId] public Guid FormId { get; init; }
}

/// <summary>A field of a form, whose answer's shape varies.</summary>
public class FormField {
  /// <summary>The field's name.</summary>
  public string Name { get; set; } = string.Empty;

  /// <summary>The answer.</summary>
  public JsonElement? Answer { get; set; }
}

/// <summary>A mapped model with a JSON value in every position a document has (#3210).</summary>
public class FormView {
  /// <summary>The form's stream.</summary>
  [StreamId] public Guid FormId { get; set; }

  /// <summary>A required value.</summary>
  public JsonElement Header { get; set; }

  /// <summary>A nullable value.</summary>
  public JsonElement? Footer { get; set; }

  /// <summary>Values inside the elements of a collection.</summary>
  public List<FormField> Fields { get; set; } = [];

  /// <summary>A collection of values, whose element carries the reader/writer.</summary>
  public List<JsonElement> Attachments { get; set; } = [];
}

/// <summary>Projects <see cref="FormView"/>.</summary>
public class FormPerspective : IPerspectiveFor<FormView, FormFiled> {
  /// <inheritdoc />
  public FormView Apply(FormView currentData, FormFiled eventData) {
    currentData.FormId = eventData.FormId;
    return currentData;
  }
}

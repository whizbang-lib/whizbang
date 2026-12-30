// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using Whizbang.Core.Temporal;

namespace Whizbang.Data.Postgres;

/// <summary>
/// The occurrence outcomes of a completion in the form <c>wh_complete_outbox_published_with_outcomes</c> reads them (#3406):
/// a JSON array of <c>{id, s, d, i, n}</c>, written without reflection. Both Postgres drivers send it.
/// </summary>
/// <docs>fundamentals/temporal/temporal-engine#run-history</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OccurrenceOutcomeJsonTests.cs</tests>
public static class OccurrenceOutcomeJson {
  /// <summary>The JSON for <paramref name="outcomes"/>, or <see langword="null"/> when there is none to send.</summary>
  /// <param name="outcomes">The outcomes of the occurrences among the completed rows.</param>
  /// <returns>The array, or <see langword="null"/>, which the function reads as no occurrence.</returns>
  public static string? Build(IReadOnlyList<OccurrenceOutcome>? outcomes) {
    if (outcomes is null || outcomes.Count == 0) {
      return null;
    }
    using var buffer = new MemoryStream();
    using (var writer = new Utf8JsonWriter(buffer)) {
      writer.WriteStartArray();
      foreach (var outcome in outcomes) {
        writer.WriteStartObject();
        writer.WriteString("id", outcome.OccurrenceId);
        writer.WriteNumber("s", (short)outcome.Status);
        if (outcome.DurationMilliseconds is { } duration) {
          writer.WriteNumber("d", duration);
        }
        if (outcome.InstanceId is { } instance) {
          writer.WriteString("i", instance);
        }
        if (outcome.Note is { } note) {
          writer.WriteString("n", note);
        }
        writer.WriteEndObject();
      }
      writer.WriteEndArray();
    }
    return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
  }
}

// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Data.EFCore.Postgres.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.CompiledModel.Tests;

/// <summary>
/// The compiled model generated for a generated context compiles, and it reads and writes every temporal in the
/// canonical form exactly as the model built at run time does (#3320).
/// </summary>
/// <remarks>
/// <para>
/// Generating the model is not enough: the code it produces is compiled into the consumer's assembly, and code that
/// does not compile stops the consumer's build. Entity Framework writes a JSON reader/writer into the compiled model as
/// <c>Type.Instance</c> only when the type is public and top-level (<c>Type.IsPublic</c>, which is false for a nested
/// type), and as <c>new Type()</c> otherwise; it does not use <c>ConstructorExpression</c> there. A canonical temporal
/// reader/writer nested in a class, with a private constructor, produced <c>new Instant()</c> and CS1729 for every
/// perspective row, because the row's metadata carries a timestamp.
/// </para>
/// <para>
/// The bytes are pinned, not compared with each other: the canonical form is what rows already stored hold, so a
/// change to it on either Entity Framework Core line is a change to what existing rows mean.
/// </para>
/// </remarks>
/// <docs>operations/deployment/native-aot</docs>
public class CompiledModelCompilationTests {
  private static readonly Lazy<IModel> _compiledModel = new(() => {
    using var context = CompiledModelHarness.NewContext();
    return CompiledModelHarness.Load(CompiledModelHarness.Compile(CompiledModelHarness.Generate(context)));
  });

  /// <summary>Every temporal member of the schedule row, with its kind, a value and the canonical JSON it is stored as.</summary>
  public static IEnumerable<Func<(string ComplexProperty, string Member, StoredTemporalKind Kind, object Value, string Json)>> Temporals() {
    yield return () => ("Data", nameof(ScheduleView.StartsAt), StoredTemporalKind.Instant,
      new DateTime(2026, 12, 26, 1, 2, 3, 456, 789, DateTimeKind.Utc), "1798246923456789");
    yield return () => ("Data", nameof(ScheduleView.RecordedAt), StoredTemporalKind.OffsetInstant,
      new DateTimeOffset(2026, 12, 26, 1, 2, 3, 456, 789, TimeSpan.FromHours(-5)), "1798264923456789");
    yield return () => ("Data", nameof(ScheduleView.Day), StoredTemporalKind.Day,
      new DateOnly(2026, 12, 26), "1798243200000000");
    yield return () => ("Data", nameof(ScheduleView.Opens), StoredTemporalKind.TimeOfDay,
      new TimeOnly(13, 45, 30, 250), "49530250000");
    yield return () => ("Data", nameof(ScheduleView.Length), StoredTemporalKind.Duration,
      new TimeSpan(1, 2, 3, 4, 0, 5), "93784000005");
    yield return () => ("Metadata", nameof(PerspectiveMetadata.Timestamp), StoredTemporalKind.Instant,
      new DateTime(2026, 12, 26, 1, 2, 3, 456, 789, DateTimeKind.Utc), "1798246923456789");
  }

  private static JsonValueReaderWriter _readerWriter(IModel model, string complexProperty, string member) =>
    model.FindEntityType(typeof(PerspectiveRow<ScheduleView>))!
      .FindComplexProperty(complexProperty)!.ComplexType
      .FindProperty(member)!
      .GetJsonValueReaderWriter()!;

  private static JsonValueReaderWriter _element(IModel model) =>
    model.FindEntityType(typeof(PerspectiveRow<ScheduleView>))!
      .FindComplexProperty("Data")!.ComplexType
      .FindProperty(nameof(ScheduleView.Reminders))!
      .GetElementType()!
      .GetJsonValueReaderWriter()!;

  [Test]
  public async Task CompiledModel_TemporalCollectionElement_UsesTheCanonicalSingletonAsync() {
    await using var context = CompiledModelHarness.NewContext();

    var compiled = _element(_compiledModel.Value);

    await Assert.That(compiled.GetType()).IsEqualTo(CanonicalTemporalJsonReaderWriters.TypeFor(StoredTemporalKind.Instant));
    await Assert.That(compiled).IsSameReferenceAs(_element(context.Model));
    await Assert.That(compiled.ToJsonString(new DateTime(2026, 12, 26, 1, 2, 3, 456, 789, DateTimeKind.Utc)))
      .IsEqualTo("1798246923456789");
  }

  [Test]
  public async Task GeneratedContext_CompiledModel_CompilesAsync() {
    await using var context = CompiledModelHarness.NewContext();

    var errors = CompiledModelHarness.Errors(CompiledModelHarness.Compile(CompiledModelHarness.Generate(context)));

    await Assert.That(errors).IsEmpty()
      .Because("the compiled model is compiled into the consumer's assembly, so code that does not compile stops its build");
  }

  [Test]
  [MethodDataSource(nameof(Temporals))]
  public async Task CompiledModel_Temporal_UsesTheCanonicalSingletonAsync(
      string complexProperty, string member, StoredTemporalKind kind, object value, string json) {
    await using var context = CompiledModelHarness.NewContext();

    var compiled = _readerWriter(_compiledModel.Value, complexProperty, member);

    await Assert.That(compiled.GetType()).IsEqualTo(CanonicalTemporalJsonReaderWriters.TypeFor(kind));
    await Assert.That(compiled).IsSameReferenceAs(_readerWriter(context.Model, complexProperty, member))
      .Because("the compiled model reuses the one instance the model built at run time uses");
  }

  [Test]
  [MethodDataSource(nameof(Temporals))]
  public async Task CompiledModel_Temporal_WritesAndReadsTheCanonicalBytesAsync(
      string complexProperty, string member, StoredTemporalKind kind, object value, string json) {
    var compiled = _readerWriter(_compiledModel.Value, complexProperty, member);

    await Assert.That(compiled.ToJsonString(value)).IsEqualTo(json);
    await Assert.That(compiled.FromJsonString(json)).IsEqualTo(value);
  }

  [Test]
  [MethodDataSource(nameof(Temporals))]
  public async Task RunTimeModel_Temporal_WritesAndReadsTheCanonicalBytesAsync(
      string complexProperty, string member, StoredTemporalKind kind, object value, string json) {
    await using var context = CompiledModelHarness.NewContext();

    var built = _readerWriter(context.Model, complexProperty, member);

    await Assert.That(built.ToJsonString(value)).IsEqualTo(json);
    await Assert.That(built.FromJsonString(json)).IsEqualTo(value);
  }
}

// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq.Expressions;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;
using Whizbang.Data.EFCore.Postgres.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.CompiledModel.Tests;

/// <summary>
/// The compiled model generated for a generated context compiles, names every canonical temporal reader/writer by its
/// single instance, and those instances write and read the canonical form unchanged (#3320).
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

  /// <summary>Every kind, with the single instance of its reader/writer.</summary>
  public static IEnumerable<Func<(StoredTemporalKind Kind, JsonValueReaderWriter Instance)>> Singletons() {
    foreach (var kind in Enum.GetValues<StoredTemporalKind>()) {
      yield return () => (kind, _singleton(kind));
    }
  }

  private static IReadOnlyProperty _member(IModel model, string complexProperty, string member) =>
    model.FindEntityType(typeof(PerspectiveRow<ScheduleView>))!
      .FindComplexProperty(complexProperty)!.ComplexType
      .FindProperty(member)!;

  [Test]
  public async Task GeneratedContext_CompiledModel_CompilesAsync() {
    await using var context = CompiledModelHarness.NewContext();

    var errors = CompiledModelHarness.Errors(CompiledModelHarness.Compile(CompiledModelHarness.Generate(context)));

    await Assert.That(errors).IsEmpty()
      .Because("the compiled model is compiled into the consumer's assembly, so code that does not compile stops its build");
  }

  [Test]
  [MethodDataSource(nameof(Singletons))]
  public async Task GeneratedContext_CompiledModel_NamesTheReaderWriterByItsInstanceAsync(
      StoredTemporalKind kind, JsonValueReaderWriter instance) {
    await using var context = CompiledModelHarness.NewContext();
    var type = CanonicalTemporalJsonReaderWriters.TypeFor(kind)!;

    var source = string.Concat(CompiledModelHarness.Generate(context).Select(f => f.Code));

    await Assert.That(instance.GetType()).IsEqualTo(type);
    await Assert.That(source).Contains($"{type.Name}.Instance")
      .Because("the compiled model reuses the one instance the model built at run time uses");
    await Assert.That(source).DoesNotContain($"{type.Name}()")
      .Because("a private constructor refuses new Type(), CS1729");
  }

  [Test]
  [MethodDataSource(nameof(Temporals))]
  public async Task RunTimeModel_Temporal_UsesTheCanonicalSingletonAsync(
      string complexProperty, string member, StoredTemporalKind kind, object value, string json) {
    await using var context = CompiledModelHarness.NewContext();

    var readerWriter = _member(context.Model, complexProperty, member).GetJsonValueReaderWriter();

    await Assert.That(readerWriter).IsSameReferenceAs(_singleton(kind));
  }

  [Test]
  [MethodDataSource(nameof(Temporals))]
  public async Task RunTimeModel_Temporal_WritesAndReadsTheCanonicalBytesAsync(
      string complexProperty, string member, StoredTemporalKind kind, object value, string json) {
    await using var context = CompiledModelHarness.NewContext();

    var readerWriter = _member(context.Model, complexProperty, member).GetJsonValueReaderWriter()!;

    await Assert.That(readerWriter.ToJsonString(value)).IsEqualTo(json);
    await Assert.That(readerWriter.FromJsonString(json)).IsEqualTo(value);
  }

  [Test]
  public async Task RunTimeModel_TemporalCollectionElement_UsesTheCanonicalSingletonAsync() {
    await using var context = CompiledModelHarness.NewContext();

    var element = _member(context.Model, "Data", nameof(ScheduleView.Reminders)).GetElementType()!
      .GetJsonValueReaderWriter()!;

    await Assert.That(element).IsSameReferenceAs(CanonicalInstantJsonReaderWriter.Instance);
    await Assert.That(element.ToJsonString(new DateTime(2026, 12, 26, 1, 2, 3, 456, 789, DateTimeKind.Utc)))
      .IsEqualTo("1798246923456789");
  }

  /// <summary>
  /// A JSON value in every position of a document reads and writes through the one instance (#3210), which a compiled
  /// model names as <c>Type.Instance</c>.
  /// </summary>
  [Test]
  public async Task GeneratedContext_JsonElementMembers_UseTheJsonReaderWriterAsync() {
    await using var context = CompiledModelHarness.NewContext();
    var form = context.Model.FindEntityType(typeof(PerspectiveRow<FormView>))!.FindComplexProperty("Data")!.ComplexType;
    JsonValueReaderWriter?[] used = [
      form.FindProperty(nameof(FormView.Header))!.GetJsonValueReaderWriter(),
      form.FindProperty(nameof(FormView.Footer))!.GetJsonValueReaderWriter(),
      form.FindComplexProperty(nameof(FormView.Fields))!.ComplexType.FindProperty(nameof(FormField.Answer))!.GetJsonValueReaderWriter(),
      form.FindProperty(nameof(FormView.Attachments))!.GetElementType()!.GetJsonValueReaderWriter(),
    ];

    var source = string.Concat(CompiledModelHarness.Generate(context).Select(f => f.Code));

    await Assert.That(used).All(u => ReferenceEquals(u, JsonElementMemberReaderWriter.Instance));
    await Assert.That(source).Contains($"{nameof(JsonElementMemberReaderWriter)}.Instance");
  }

  [Test]
  public async Task RunTimeModel_RequiredJsonElement_HasASentinelTheProviderRendersAsJsonAsync() {
    await using var context = CompiledModelHarness.NewContext();

    // The members of a perspective's document included (#3210).
    var properties = context.Model.GetEntityTypes()
      .SelectMany(e => e.GetFlattenedProperties())
      .Where(p => p.ClrType == typeof(JsonElement))
      .ToList();

    await Assert.That(properties.Select(p => $"{p.DeclaringType.ClrType.Name}.{p.Name}"))
      .Contains($"{nameof(EventBodyRecord)}.{nameof(EventBodyRecord.EventData)}")
      .And.Contains($"{nameof(FormView)}.{nameof(FormView.Header)}");
    foreach (var property in properties) {
      // What the compiled model runs while it initializes: the provider's literal for the sentinel (#3327).
      var literal = property.GetTypeMapping().GenerateCodeLiteral(property.Sentinel!);
      var rendered = Expression.Lambda<Func<object>>(Expression.Convert(literal, typeof(object))).Compile()();

      await Assert.That(((JsonElement)rendered).ValueKind).IsEqualTo(JsonValueKind.Object)
        .Because($"{property.Name}: the provider renders default(JsonElement) as JsonDocument.Parse(\"\"), which throws");
    }
  }

  private static JsonValueReaderWriter _singleton(StoredTemporalKind kind) => kind switch {
    StoredTemporalKind.Instant => CanonicalInstantJsonReaderWriter.Instance,
    StoredTemporalKind.OffsetInstant => CanonicalOffsetInstantJsonReaderWriter.Instance,
    StoredTemporalKind.Day => CanonicalDayJsonReaderWriter.Instance,
    StoredTemporalKind.TimeOfDay => CanonicalTimeOfDayJsonReaderWriter.Instance,
    StoredTemporalKind.Duration => CanonicalDurationJsonReaderWriter.Instance,
    _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "A temporal kind the canonical form has no reader/writer for."),
  };
}

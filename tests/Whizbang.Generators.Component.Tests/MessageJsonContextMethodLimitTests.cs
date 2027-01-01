// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using Microsoft.CodeAnalysis;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Generators.Tests;

/// <summary>
/// Issue #2840: a .NET type holds at most 65,535 methods, and past that the assembly fails to load at runtime with
/// a <see cref="TypeLoadException"/> while the build stays green. The generated <c>MessageJsonContext</c> once put a
/// getter and a <c>ShouldSerialize</c> lambda per envelope field per message type into one compiler-generated
/// closure class, so a contracts assembly with 1,375 message types crossed the limit when two envelope fields were
/// added. These tests compile a large synthetic message set with the generator, load the result, bound the method
/// count of every type in it, pin what an envelope field costs to a constant, and round-trip every envelope through
/// the loaded context to show the wire is unchanged.
/// </summary>
/// <remarks>
/// Component: the round trip runs on a thread of its own with a 1 MB stack (docs/TEST-PROJECTS.md). The whole class
/// lives here because its tests share one compile of the large set, which takes minutes.
/// </remarks>
[Category("SourceGenerators")]
[Category("JsonSerialization")]
public class MessageJsonContextMethodLimitTests {

  /// <summary>The CLR's per-type method limit: a type's method list is indexed by a 16-bit row number.</summary>
  private const int CLR_METHODS_PER_TYPE_LIMIT = 65_535;

  /// <summary>The bound every generated type must stay under: half the limit, so growth has headroom.</summary>
  private const int SAFE_METHODS_PER_TYPE = CLR_METHODS_PER_TYPE_LIMIT / 2;

  /// <summary>A message set larger than any known consumer's (1,375), so the bound holds with margin.</summary>
  private const int LARGE_MESSAGE_SET = 5_000;

  /// <summary>
  /// The generated methods one message type with one property costs: its factory, property and constructor-parameter
  /// methods, its getter and constructor lambdas, and the closure that defers its property metadata. Sixteen envelope
  /// properties emitted per message type would put it far above this.
  /// </summary>
  private const int MAX_GENERATED_METHODS_PER_MESSAGE = 8;

  private const string PROBE_NAMESPACE = "MethodLimitProbe.Messages";

  /// <summary>The large set, compiled and loaded once: compiling 5,000 message types takes minutes.</summary>
  private static readonly Lazy<(byte[] Image, System.Reflection.Assembly Assembly)> _largeSet = new(() => {
    var image = _compile(LARGE_MESSAGE_SET, propertiesPerMessage: 4, withProbe: true);
    return (image, System.Reflection.Assembly.Load(image));
  });

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_LargeMessageSet_EveryTypeStaysFarBelowTheClrMethodLimitAsync() {
    var counts = _methodCountsPerType(_largeSet.Value.Image);
    var largest = counts.MaxBy(static c => c.Value);
    Console.WriteLine($"[#2840] {LARGE_MESSAGE_SET} message types: largest type {largest.Key} has {largest.Value} methods");
    foreach (var (type, methods) in counts.Where(static c => c.Key.Contains("MessageJsonContext", StringComparison.Ordinal))
               .OrderByDescending(static c => c.Value).Take(5)) {
      Console.WriteLine($"[#2840]   {type}: {methods}");
    }

    await Assert.That(largest.Value).IsLessThan(SAFE_METHODS_PER_TYPE)
      .Because($"{largest.Key} has {largest.Value} methods for {LARGE_MESSAGE_SET} message types; a type past "
             + $"{CLR_METHODS_PER_TYPE_LIMIT} fails to load at runtime, so the generated members must not pile up in one type");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_LargeMessageSet_AssemblyLoadsAndEveryTypeResolvesAsync() {
    // GetTypes loads every type, compiler-generated closure classes included: the one that crossed the limit threw here.
    var types = _largeSet.Value.Assembly.GetTypes();

    await Assert.That(types.Length).IsGreaterThan(LARGE_MESSAGE_SET)
      .Because("every message type and the generated context must load");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_LargeMessageSet_EveryTypeNestedInTheContextReadsAsACompilerGeneratedHelperOfItAsync() {
    // A tool that scans IL tells the context's own code from a caller's by walking DeclaringType while the type is
    // [CompilerGenerated] until it reaches a JsonSerializerContext, as it did through the closure class the old layout
    // put every lambda in. The metadata classes the context is split into (#2840) must read the same way.
    var unreachable = new List<string>();
    foreach (var type in _largeSet.Value.Assembly.GetTypes().Where(static t => t.DeclaringType is not null)) {
      var outer = type;
      while (outer.DeclaringType is not null && !_isJsonSerializerContext(outer)) {
        outer = outer.DeclaringType;
      }
      if (!_isJsonSerializerContext(outer)) {
        continue;
      }
      var walked = type;
      while (!_isJsonSerializerContext(walked)
             && walked.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), inherit: false)) {
        walked = walked.DeclaringType!;
      }
      if (!_isJsonSerializerContext(walked)) {
        unreachable.Add(type.FullName!);
      }
    }

    await Assert.That(unreachable).IsEmpty()
      .Because("every type nested in the generated context is a compiler-generated helper of it; these stop the walk: "
             + string.Join(", ", unreachable.Take(10)));
  }

  private static bool _isJsonSerializerContext(Type type) =>
    typeof(System.Text.Json.Serialization.JsonSerializerContext).IsAssignableFrom(type);

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_LargeMessageSet_EveryEnvelopeRoundTripsThroughTheGeneratedContextAsync() {
    var probe = _largeSet.Value.Assembly.GetType($"{PROBE_NAMESPACE}.EnvelopeProbe", throwOnError: true)!;
    // On a thread with a 1 MB stack, the default on Windows: the resolver once checked every type in one method whose
    // frame alone overflowed it for this set, which crashed the process instead of serializing.
    string[] written = [];
    Exception? failure = null;
    var thread = new Thread(() => {
      try {
        written = (string[])probe.GetMethod("All")!.Invoke(null, null)!;
      } catch (Exception e) {
        failure = e;
      }
    }, maxStackSize: 1024 * 1024);
    thread.Start();
    thread.Join();
    if (failure is not null) {
      throw new InvalidOperationException("The envelope probe failed", failure);
    }

    // Every message type, stamped and unstamped: each was written, read back and written again identically.
    await Assert.That(written.Length).IsEqualTo(LARGE_MESSAGE_SET * 2);
    await Assert.That(written[0]).IsEqualTo(STAMPED_EVENT_WIRE)
      .Because("the envelope's wire is unchanged: every field under its name, in its order, an omitted one absent");
    await Assert.That(written[1]).IsEqualTo(UNSTAMPED_EVENT_WIRE)
      .Because("a field omitted when null or zero stays off the wire");
    await Assert.That(written[2]).IsEqualTo(STAMPED_COMMAND_WIRE);
    await Assert.That(written[3]).IsEqualTo(UNSTAMPED_COMMAND_WIRE);
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_EnvelopeFields_CostAConstantNotAPerMessageMethodAsync() {
    // The per-message cost of the generated context, measured as the difference between two message sets. Each
    // message has one property, so its own cost is fixed; an envelope field emitted per message type (a getter,
    // a ShouldSerialize) would add to it once per field, sixteen envelope properties in all.
    const int small = 10;
    const int large = 30;
    var perMessage = (_generatedMethodTotal(_compile(large, propertiesPerMessage: 1, withProbe: false))
                      - _generatedMethodTotal(_compile(small, propertiesPerMessage: 1, withProbe: false))) / (large - small);
    Console.WriteLine($"[#2840] generated methods per message type: {perMessage}");

    await Assert.That(perMessage).IsLessThanOrEqualTo(MAX_GENERATED_METHODS_PER_MESSAGE)
      .Because("the envelope's fields are the same for every MessageEnvelope<T>, so their accessors are emitted "
             + "once, not per message type; a per-message envelope accessor pushes a large set past the CLR limit");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_EnvelopeFieldWireNames_AppearOnceWhateverTheMessageCountAsync() {
    var one = _generatedContextSource(1);
    var many = _generatedContextSource(25);

    foreach (var wireName in _envelopeWireNames) {
      await Assert.That(_occurrences(many, wireName)).IsEqualTo(_occurrences(one, wireName))
        .Because($"the envelope field {wireName} is declared once in the shared envelope metadata, however many "
               + "message types the context carries");
    }
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_NamespaceDeclaringItsOwnEnvelopeTypes_StillCompilesTheGenericEnvelopeFactoryAsync() {
    // The generic envelope factory is emitted into every context, one with no message types too. The generated
    // namespace sits inside the assembly's, so a type the assembly declares under the same simple name as an envelope
    // type would capture an unqualified reference to it. The helper compiles assembly TestAssembly, whose context is
    // generated into TestAssembly.Generated.
    const string source = """
      namespace TestAssembly;

      public class MessageEnvelope<TMessage> { }
      public class MessageHop { }
      public readonly struct MessageId { }
      """;

    var errors = GeneratorTestHelper.GetGeneratedCompilationErrors(
      [new MessageJsonContextGenerator(), new WhizbangIdGenerator()], source);

    await Assert.That(errors).IsEmpty()
      .Because("the generic envelope factory names Whizbang's envelope, hop and id types fully qualified");
  }

  // The wire the generator wrote before #2840, captured from it: the change must not move a byte.
  private const string STAMPED_EVENT_WIRE =
    """
    {"id":"01938a4e-0000-7000-8000-000000000001","p":{"Id":"01938a4e-0000-7000-8000-000000000001","Name":"name-00000","Count":0},"h":[],"tgt":"target-service","sto":true,"pri":3,"v":2,"dc":{"m":2,"s":0,"d":false},"sid":"01938a4e-0000-7000-8000-000000000002","sseq":41,"cbid":"01938a4e-0000-7000-8000-000000000002","cbseq":40,"pseq":39,"ptyp":"Predecessor","sver":7,"dfp":12345}
    """;
  private const string UNSTAMPED_EVENT_WIRE =
    """
    {"id":"01938a4e-0000-7000-8000-000000000001","p":{"Id":"01938a4e-0000-7000-8000-000000000001","Name":"name-00000","Count":0},"h":[],"sto":false,"v":1,"dc":{"m":2,"s":0,"d":false},"sid":"00000000-0000-0000-0000-000000000000","sseq":0}
    """;
  private const string STAMPED_COMMAND_WIRE =
    """
    {"id":"01938a4e-0000-7000-8000-000000000001","p":{"Urgent":true,"Amount":1.5,"Note":"note-00001","Id":"01938a4e-0000-7000-8000-000000000001"},"h":[],"tgt":"target-service","sto":true,"pri":3,"v":2,"dc":{"m":2,"s":0,"d":false},"sid":"01938a4e-0000-7000-8000-000000000002","sseq":41,"cbid":"01938a4e-0000-7000-8000-000000000002","cbseq":40,"pseq":39,"ptyp":"Predecessor","sver":7,"dfp":12345}
    """;
  private const string UNSTAMPED_COMMAND_WIRE =
    """
    {"id":"01938a4e-0000-7000-8000-000000000001","p":{"Urgent":true,"Amount":1.5,"Note":"note-00001","Id":"01938a4e-0000-7000-8000-000000000001"},"h":[],"sto":false,"v":1,"dc":{"m":2,"s":0,"d":false},"sid":"00000000-0000-0000-0000-000000000000","sseq":0}
    """;

  private static readonly string[] _envelopeWireNames = [
    "\"id\"", "\"p\"", "\"h\"", "\"tgt\"", "\"sto\"", "\"pri\"", "\"v\"", "\"dc\"", "\"sid\"", "\"sseq\"",
    "\"cbid\"", "\"cbseq\"", "\"pseq\"", "\"ptyp\"", "\"sver\"", "\"dfp\"",
  ];

  private static int _occurrences(string text, string value) {
    var count = 0;
    for (var at = text.IndexOf(value, StringComparison.Ordinal); at >= 0; at = text.IndexOf(value, at + value.Length, StringComparison.Ordinal)) {
      count++;
    }
    return count;
  }

  [RequiresAssemblyFiles()]
  private static string _generatedContextSource(int messageCount) {
    var (result, _) = GeneratorTestHelper.RunGeneratorsWithFullReferences(
      [new MessageJsonContextGenerator(), new WhizbangIdGenerator()],
      _messages(messageCount, propertiesPerMessage: 1, probeAssemblyName: null), "MethodLimitProbe");
    return GeneratorTestHelper.GetRequiredGeneratedSource(result, "MessageJsonContext.g.cs");
  }

  /// <summary>The sum of methods across the generated context's types (the context, its nested and closure types).</summary>
  private static int _generatedMethodTotal(byte[] image) =>
    _methodCountsPerType(image).Where(static c => c.Key.Contains("MessageJsonContext", StringComparison.Ordinal)).Sum(static c => c.Value);

  /// <summary>
  /// A synthetic contracts assembly of <paramref name="messageCount"/> message types: events as positional records,
  /// commands as classes with init-only and settable members, the shapes a real contracts assembly carries. With a
  /// probe assembly name, it also carries a probe that round-trips an envelope of every message type through the
  /// generated context, stamped (every envelope field set) and unstamped (every optional field at its default).
  /// </summary>
  private static string _messages(int messageCount, int propertiesPerMessage, string? probeAssemblyName) {
    var source = new StringBuilder($$"""
      using System;
      using System.Text.Json;
      using System.Text.Json.Serialization.Metadata;
      using Whizbang.Core;
      using Whizbang.Core.Observability;
      using Whizbang.Core.ValueObjects;

      namespace {{PROBE_NAMESPACE}};

      """);
    var probeCalls = new StringBuilder();
    for (var i = 0; i < messageCount; i++) {
      var name = i.ToString("D5", CultureInfo.InvariantCulture);
      string construction;
      if (propertiesPerMessage == 1) {
        source.AppendLine(CultureInfo.InvariantCulture, $"public sealed record Event{name}(Guid Id) : IEvent;");
        construction = $"new Event{name}(EnvelopeProbe.Id)";
      } else if (i % 2 == 0) {
        source.AppendLine(CultureInfo.InvariantCulture,
          $"public sealed record Event{name}(Guid Id, string Name, int Count, long? Sequence) : IEvent;");
        construction = $"new Event{name}(EnvelopeProbe.Id, \"name-{name}\", {i}, null)";
      } else {
        source.AppendLine(CultureInfo.InvariantCulture,
          $"public sealed class Command{name} : ICommand {{ public Guid Id {{ get; init; }} public string? Note {{ get; set; }} public decimal Amount {{ get; init; }} public bool Urgent {{ get; set; }} }}");
        construction = $"new Command{name} {{ Id = EnvelopeProbe.Id, Note = \"note-{name}\", Amount = {i}.5m, Urgent = true }}";
      }
      probeCalls.AppendLine(CultureInfo.InvariantCulture, $"    written.Add(RoundTrip({construction}, stamped: true));");
      probeCalls.AppendLine(CultureInfo.InvariantCulture, $"    written.Add(RoundTrip({construction}, stamped: false));");
    }
    if (probeAssemblyName is not null) {
      source.Append(CultureInfo.InvariantCulture, $$"""

        public static class EnvelopeProbe {
          public static readonly Guid Id = Guid.Parse("01938a4e-0000-7000-8000-000000000001");
          private static readonly Guid _service = Guid.Parse("01938a4e-0000-7000-8000-000000000002");
          private static readonly JsonSerializerOptions _options = global::Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions();

          public static string[] All() {
            // The generated context of this assembly, registered by its module initializer.
            _ = global::{{probeAssemblyName}}.Generated.MessageJsonContext.Default;
            var written = new System.Collections.Generic.List<string>();
        {{probeCalls}}
            return [.. written];
          }

          private static string RoundTrip<T>(T payload, bool stamped) {
            var envelope = stamped
              ? new MessageEnvelope<T>(MessageId.From(Id), payload, [], 2, null) {
                  SourceServiceId = _service,
                  SourceCommitSequence = 41,
                  CausedByServiceId = _service,
                  CausedByCommitSequence = 40,
                  PredecessorCommitSequence = 39,
                  PredecessorType = "Predecessor",
                  SourceStreamVersion = 7,
                  DerivationFingerprint = 12345,
                  Target = "target-service",
                  StateOnly = true,
                  Priority = 3,
                }
              : new MessageEnvelope<T>(MessageId.From(Id), payload, []);
            var info = (JsonTypeInfo<MessageEnvelope<T>>)_options.GetTypeInfo(typeof(MessageEnvelope<T>));
            var json = JsonSerializer.Serialize(envelope, info);
            var again = JsonSerializer.Serialize(JsonSerializer.Deserialize(json, info)!, info);
            if (json != again) {
              throw new InvalidOperationException($"{typeof(T).Name} did not round-trip: {json} became {again}");
            }
            return json;
          }
        }
        """);
    }
    return source.ToString();
  }

  [RequiresAssemblyFiles()]
  private static byte[] _compile(int messageCount, int propertiesPerMessage, bool withProbe) {
    var assemblyName = "MethodLimitProbe" + Guid.CreateVersion7().ToString("N");
    var (_, output) = GeneratorTestHelper.RunGeneratorsWithFullReferences(
      [new MessageJsonContextGenerator(), new WhizbangIdGenerator()],
      _messages(messageCount, propertiesPerMessage, withProbe ? assemblyName : null),
      assemblyName);
    using var image = new MemoryStream();
    var emitted = output.Emit(image);
    if (!emitted.Success) {
      throw new InvalidOperationException("The synthetic message set does not compile: "
        + string.Join(Environment.NewLine, emitted.Diagnostics.Where(static d => d.Severity == DiagnosticSeverity.Error).Take(20)));
    }
    return image.ToArray();
  }

  /// <summary>Methods per type definition, read from the image's metadata tables, keyed by the nested type path.</summary>
  private static Dictionary<string, int> _methodCountsPerType(byte[] image) {
    using var pe = new PEReader(new MemoryStream(image));
    var metadata = pe.GetMetadataReader();
    var counts = new Dictionary<string, int>(StringComparer.Ordinal);
    foreach (var handle in metadata.TypeDefinitions) {
      var type = metadata.GetTypeDefinition(handle);
      counts[_path(metadata, type)] = type.GetMethods().Count;
    }
    return counts;
  }

  private static string _path(MetadataReader metadata, TypeDefinition type) {
    var name = metadata.GetString(type.Name);
    var declaring = type.GetDeclaringType();
    if (!declaring.IsNil) {
      return _path(metadata, metadata.GetTypeDefinition(declaring)) + "/" + name;
    }
    var ns = metadata.GetString(type.Namespace);
    return ns.Length == 0 ? name : ns + "." + name;
  }
}

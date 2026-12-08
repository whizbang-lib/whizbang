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
/// Issue #2859: a .NET type holds at most 65,535 methods, and past that the assembly fails to load at runtime with a
/// <see cref="TypeLoadException"/> while the build stays green. The generated <c>StreamIdExtractors</c> once held an
/// extractor, a Guid extractor and a writer per message type in one class, and the per-type table's lambdas in that
/// class's one closure class, about three methods per message type, so a contracts assembly reached the limit at roughly
/// 21,700 message types. These tests compile a large synthetic message set with the generator, load the result, bound the
/// method count of every type in it, show the bound does not grow with the message count, and run every message through
/// every generated entry point on a 1 MB stack to show the answers are unchanged.
/// </summary>
/// <remarks>
/// Component: the probe runs on a thread of its own with a 1 MB stack (docs/TEST-PROJECTS.md). The tests share one
/// compile of the large set.
/// </remarks>
/// <code-under-test>src/Whizbang.Generators/StreamIdGenerator.cs</code-under-test>
[Category("SourceGenerators")]
public class StreamIdExtractorsMethodLimitTests {

  /// <summary>The CLR's per-type method limit: a type's method list is indexed by a 16-bit row number.</summary>
  private const int CLR_METHODS_PER_TYPE_LIMIT = 65_535;

  /// <summary>The bound every generated type must stay under: half the limit, so growth has headroom.</summary>
  private const int SAFE_METHODS_PER_TYPE = CLR_METHODS_PER_TYPE_LIMIT / 2;

  /// <summary>
  /// The most methods a generated extractor type may hold, its closure class included: a bounded class, not one that
  /// grows with the message count. The unsharded class reached it at about 700 message types.
  /// </summary>
  private const int MAX_METHODS_PER_EXTRACTOR_TYPE = 2_048;

  /// <summary>A message set larger than any known consumer's, so the bound holds with margin.</summary>
  private const int LARGE_MESSAGE_SET = 5_000;

  /// <summary>The kinds of message the synthetic set cycles through, one per index modulo this count.</summary>
  private const int KINDS = 5;

  private const string PROBE_NAMESPACE = "StreamIdLimitProbe.Messages";

  /// <summary>The large set, compiled and loaded once.</summary>
  private static readonly Lazy<(byte[] Image, System.Reflection.Assembly Assembly)> _largeSet = new(() => {
    var assemblyName = "StreamIdLimitProbe" + Guid.CreateVersion7().ToString("N");
    var image = _compile(_messages(LARGE_MESSAGE_SET, withProbe: true, eventsOnly: false, assemblyName: assemblyName), assemblyName);
    return (image, System.Reflection.Assembly.Load(image));
  });

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_LargeMessageSet_EveryTypeStaysFarBelowTheClrMethodLimitAsync() {
    var counts = _methodCountsPerType(_largeSet.Value.Image);
    var largest = counts.MaxBy(static c => c.Value);
    var largestExtractor = counts.Where(static c => c.Key.Contains("StreamIdExtractors", StringComparison.Ordinal)).MaxBy(static c => c.Value);
    Console.WriteLine($"[#2859] {LARGE_MESSAGE_SET} message types: largest type {largest.Key} has {largest.Value} methods; "
      + $"largest extractor type {largestExtractor.Key} has {largestExtractor.Value}");

    await Assert.That(largest.Value).IsLessThan(SAFE_METHODS_PER_TYPE)
      .Because($"{largest.Key} has {largest.Value} methods for {LARGE_MESSAGE_SET} message types; a type past "
             + $"{CLR_METHODS_PER_TYPE_LIMIT} fails to load at runtime");
    await Assert.That(largestExtractor.Value).IsLessThanOrEqualTo(MAX_METHODS_PER_EXTRACTOR_TYPE)
      .Because($"{largestExtractor.Key} has {largestExtractor.Value} methods; the per-type extractors must be spread "
             + "across classes of bounded size, or one class grows with the message count until it fails to load");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_LargestExtractorType_DoesNotGrowWithTheMessageCountAsync() {
    // Both sets span several extractor classes, so a bounded layout gives the same largest class for each; a single
    // class doubles with the set.
    var smaller = _largestExtractorType(_compile(_messages(1_500, withProbe: false, eventsOnly: true, assemblyName: ""), "StreamIdLimitSmall"));
    var larger = _largestExtractorType(_compile(_messages(3_000, withProbe: false, eventsOnly: true, assemblyName: ""), "StreamIdLimitLarge"));
    Console.WriteLine($"[#2859] largest extractor type: {smaller} methods for 1,500 events, {larger} for 3,000");

    await Assert.That(larger).IsEqualTo(smaller)
      .Because("the largest generated extractor type must stay the same size however many message types the assembly carries");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_LargeMessageSet_AssemblyLoadsAndEveryTypeResolvesAsync() {
    var types = _largeSet.Value.Assembly.GetTypes();

    await Assert.That(types.Length).IsGreaterThan(LARGE_MESSAGE_SET)
      .Because("every message type and the generated extractors must load");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_LargeMessageSet_EveryMessageAnswersThroughEveryEntryPointAsync() {
    var probe = _largeSet.Value.Assembly.GetType($"{PROBE_NAMESPACE}.ExtractorProbe", throwOnError: true)!;
    // On a thread with a 1 MB stack, the default on Windows: a dispatch method that checks every type inline grows a
    // frame with the message count.
    string[] observed = [];
    Exception? failure = null;
    var thread = new Thread(() => {
      try {
        observed = (string[])probe.GetMethod("All")!.Invoke(null, null)!;
      } catch (Exception e) {
        failure = e;
      }
    }, maxStackSize: 1024 * 1024);
    thread.Start();
    thread.Join();
    if (failure is not null) {
      throw new InvalidOperationException("The extractor probe failed", failure);
    }

    var expected = _expectedAnswers(LARGE_MESSAGE_SET);
    var firstMismatch = Enumerable.Range(0, Math.Min(observed.Length, expected.Length))
      .FirstOrDefault(i => observed[i] != expected[i], -1);
    await Assert.That(observed.Length).IsEqualTo(expected.Length);
    await Assert.That(firstMismatch).IsEqualTo(-1)
      .Because(firstMismatch < 0 ? "" : $"line {firstMismatch}: expected {expected[firstMismatch]} but was {observed[firstMismatch]}");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_LargeMessageSet_GeneratedSourceDoesNotDependOnDeclarationOrderAsync() {
    var forward = _generatedSource(_messages(1_200, withProbe: false, eventsOnly: false, assemblyName: ""));
    var reversed = _generatedSource(_messages(1_200, withProbe: false, eventsOnly: false, assemblyName: "", reverse: true));

    await Assert.That(reversed).IsEqualTo(forward)
      .Because("the extractor classes are cut from a sorted list, so the generated file is the same whatever the declaration order");
  }

  // ========================================
  // The synthetic set
  // ========================================

  private static string _id(int i) => new Guid(i, 0, 0, new byte[8]).ToString();
  private static string _baseId(int i) => new Guid(i, 1, 0, new byte[8]).ToString();
  private const string WRITTEN = "01938a4e-0000-7000-8000-000000002859";

  /// <summary>
  /// What the probe reports: the table's size, then for each message its name and what Resolve, TryResolveAsGuid,
  /// GetStreamIdType, GetGenerationPolicy, its table entry, SetStreamId and a second TryResolveAsGuid answer.
  /// </summary>
  private static string[] _expectedAnswers(int messageCount) {
    var lines = new List<string> { $"entries={messageCount + _derivedCount(messageCount)}" };
    for (var i = 0; i < messageCount; i++) {
      var name = i.ToString("D5", CultureInfo.InvariantCulture);
      var id = _id(i);
      lines.Add((i % KINDS) switch {
        0 => $"Event{name}|{id}|{id}|Guid|(True, False)|{id}|True|{WRITTEN}",
        1 => $"Command{name}|{id}|{id}|Guid|(False, False)|{id}|True|{WRITTEN}",
        2 => $"Keyed{name}|{id}|{id}|Guid|(False, False)|{id}|False|{id}",
        3 => $"Derived{name}|{id}|{id}|Guid|(False, False)|{id}|True|{WRITTEN}",
        _ => $"Composite{name}||{id}|Guid|(False, False)|{id}|False|{id}",
      });
    }
    return [.. lines];
  }

  private static int _derivedCount(int messageCount) => Enumerable.Range(0, messageCount).Count(static i => i % KINDS == 3);

  /// <summary>
  /// A synthetic contracts assembly of <paramref name="messageCount"/> message types cycling through five kinds: an event
  /// with a settable Guid stream id and [GenerateStreamId], a command with a settable Guid, an event with a string stream
  /// id, a derived event with its own stream id over a base event with another, and a composite. A derived type sorts
  /// ahead of every base, so its check and its base's land in different extractor classes and the order across classes
  /// is exercised. With a probe, it also carries a probe that runs every message through every entry point of the
  /// extractors generated for <paramref name="assemblyName"/>.
  /// </summary>
  private static string _messages(int messageCount, bool withProbe, bool eventsOnly, string assemblyName, bool reverse = false) {
    var declarations = new List<string>();
    var probeCalls = new StringBuilder();
    for (var i = 0; i < messageCount; i++) {
      var name = i.ToString("D5", CultureInfo.InvariantCulture);
      var id = _id(i);
      var kind = eventsOnly ? 0 : i % KINDS;
      string construction;
      switch (kind) {
        case 0:
          declarations.Add($"[GenerateStreamId] public class Event{name} : IEvent {{ [StreamId] public Guid Id {{ get; set; }} }}");
          construction = $"new Event{name} {{ Id = new Guid(\"{id}\") }}";
          break;
        case 1:
          declarations.Add($"public class Command{name} : ICommand {{ [StreamId] public Guid Id {{ get; set; }} }}");
          construction = $"new Command{name} {{ Id = new Guid(\"{id}\") }}";
          break;
        case 2:
          declarations.Add($"public class Keyed{name} : IEvent {{ [StreamId] public string Key {{ get; init; }} = \"\"; }}");
          construction = $"new Keyed{name} {{ Key = \"{id}\" }}";
          break;
        case 3:
          declarations.Add($"public class Base{name} : IEvent {{ [StreamId] public virtual Guid BaseId {{ get; set; }} }}");
          declarations.Add($"public class Derived{name} : Base{name} {{ [StreamId] public Guid OwnId {{ get; set; }} }}");
          construction = $"new Derived{name} {{ BaseId = new Guid(\"{_baseId(i)}\"), OwnId = new Guid(\"{id}\") }}";
          break;
        default:
          declarations.Add($"public sealed class Composite{name} : global::Whizbang.Core.Minting.CompositeEventBase {{ }}");
          construction = $"new Composite{name} {{ StreamId = new Guid(\"{id}\") }}";
          break;
      }
      probeCalls.AppendLine(CultureInfo.InvariantCulture, $"    written.Add(Check({construction}));");
    }
    if (reverse) {
      declarations.Reverse();
    }

    var source = new StringBuilder($$"""
      using System;
      using Whizbang.Core;

      namespace {{PROBE_NAMESPACE}};

      """);
    foreach (var declaration in declarations) {
      source.AppendLine(declaration);
    }
    if (withProbe) {
      source.Append(CultureInfo.InvariantCulture, $$"""

        public static class ExtractorProbe {
          private static readonly Guid _written = new("{{WRITTEN}}");
          private static System.Collections.Generic.Dictionary<Type, global::Whizbang.Core.Registry.StreamIdTypeEntry> _entries = new();

          public static string[] All() {
            var table = global::{{assemblyName}}.Generated.StreamIdExtractors.TypeEntries();
            foreach (var entry in table) {
              _entries.Add(entry.MessageType, entry);
            }
            var written = new System.Collections.Generic.List<string> { $"entries={table.Length}" };
        {{probeCalls}}
            return [.. written];
          }

          private static string Check(object message) {
            var resolved = message switch {
              IEvent e => global::{{assemblyName}}.Generated.StreamIdExtractors.Resolve(e),
              ICommand c => global::{{assemblyName}}.Generated.StreamIdExtractors.Resolve(c),
              _ => "",
            };
            var tried = global::{{assemblyName}}.Generated.StreamIdExtractors.TryResolveAsGuid(message);
            var type = global::{{assemblyName}}.Generated.StreamIdExtractors.GetStreamIdType(message.GetType());
            var policy = global::{{assemblyName}}.Generated.StreamIdExtractors.GetGenerationPolicy(message);
            var fromEntry = _entries[message.GetType()].Extract(message);
            var set = global::{{assemblyName}}.Generated.StreamIdExtractors.SetStreamId(message, _written);
            var after = global::{{assemblyName}}.Generated.StreamIdExtractors.TryResolveAsGuid(message);
            return $"{message.GetType().Name}|{resolved}|{tried}|{type?.Name}|{policy}|{fromEntry}|{set}|{after}";
          }
        }
        """);
    }
    return source.ToString();
  }

  [RequiresAssemblyFiles()]
  private static string _generatedSource(string source) {
    var (result, _) = GeneratorTestHelper.RunGeneratorsWithFullReferences([new StreamIdGenerator()], source, "StreamIdLimitProbe");
    return GeneratorTestHelper.GetRequiredGeneratedSource(result, "StreamIdExtractors.g.cs");
  }

  [RequiresAssemblyFiles()]
  private static byte[] _compile(string source, string assemblyName) {
    var (_, output) = GeneratorTestHelper.RunGeneratorsWithFullReferences([new StreamIdGenerator()], source, assemblyName);
    using var image = new MemoryStream();
    var emitted = output.Emit(image);
    if (!emitted.Success) {
      throw new InvalidOperationException("The synthetic message set does not compile: "
        + string.Join(Environment.NewLine, emitted.Diagnostics.Where(static d => d.Severity == DiagnosticSeverity.Error).Take(20)));
    }
    return image.ToArray();
  }

  private static int _largestExtractorType(byte[] image) =>
    _methodCountsPerType(image).Where(static c => c.Key.Contains("StreamIdExtractors", StringComparison.Ordinal)).Max(static c => c.Value);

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

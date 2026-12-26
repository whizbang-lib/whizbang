// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3239: every string literal of an assembly shares one heap of 16,777,215 bytes, and past it the compiler refuses the
/// whole project (CS8103), so every test here stops running until someone acts. This is the repository's largest test
/// assembly, and each test adds about 1.5 KB: its name, its full name, and the text of each assertion. These tests measure
/// the heap of the assembly they are in, and fail on the change that crosses the line, well before the build would.
/// </summary>
/// <remarks>
/// Two settings in the project file keep the heap down. The compiler writes literals longer than 200 characters (SQL,
/// documents, generated declarations) to the data section, and the path of each file TUnit generates, which its test
/// attributes capture and nothing reads, is mapped to a short one. Hand-written files keep their real paths, so failure
/// locations, coverage and source links are as they were.
/// </remarks>
[Category("Unit")]
[Category("Shard1")]
public class UserStringHeapGuardTests {
  /// <summary>The most an assembly's user strings can take: a string's token has 24 bits for its offset.</summary>
  private const int HEAP_LIMIT = 0xFFFFFF;

  /// <summary>
  /// The part of the limit this assembly may fill. Past it: lower the literal length in the project file's
  /// <c>experimental-data-section-string-literals</c> feature, or split the project by area.
  /// </summary>
  private const double ALLOWED_SHARE = 0.85;

  /// <summary>The longest literal the project file leaves in the heap; longer ones go to the data section.</summary>
  private const int DATA_SECTION_LENGTH = 200;

  private sealed record HeapString(int Bytes, string Text);

  private static (int Size, List<HeapString> Strings) _heapOf(Stream assembly) {
    using var file = new PEReader(assembly);
    var metadata = file.GetMetadataReader();
    var size = metadata.GetHeapSize(HeapIndex.UserString);
    var strings = new List<HeapString>();
    for (var at = metadata.GetNextHandle(MetadataTokens.UserStringHandle(0)); !at.IsNil;) {
      var next = metadata.GetNextHandle(at);
      var end = next.IsNil ? size : metadata.GetHeapOffset(next);
      strings.Add(new HeapString(end - metadata.GetHeapOffset(at), metadata.GetUserString(at)));
      at = next;
    }
    return (size, strings);
  }

  private static (int Size, List<HeapString> Strings) _thisAssembly() {
    using var file = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Whizbang.Data.EFCore.Postgres.Tests.dll"));
    return _heapOf(file);
  }

  /// <summary>What a string is, by its look, so the report says what grew.</summary>
  private static string _kindOf(string text) {
    var endsInAsync = text.EndsWith("Async", StringComparison.Ordinal);
    return text switch {
      _ when text.EndsWith(".cs", StringComparison.Ordinal) && text.AsSpan().ContainsAny('/', '\\') => "source file paths",
      _ when endsInAsync && text.StartsWith("Whizbang.", StringComparison.Ordinal) => "full test names",
      _ when endsInAsync && text.All(c => char.IsLetterOrDigit(c) || c == '_') => "test and method names",
      _ when _sqlVerbs.Any(verb => text.Contains(verb, StringComparison.Ordinal)) => "SQL",
      _ => "other text (assertion expressions, reasons, values)",
    };
  }

  private static readonly string[] _sqlVerbs = ["SELECT ", "CREATE ", "INSERT ", "UPDATE "];

  /// <summary>What is wrong with a heap that fills more than <paramref name="allowed"/> bytes, naming what fills it; null when it does not.</summary>
  private static string? _problemWith(int size, List<HeapString> strings, int allowed) {
    if (size <= allowed) {
      return null;
    }
    var report = new StringBuilder();
    report.AppendLine(CultureInfo.InvariantCulture,
      $"The user-string heap holds {size:N0} bytes, over the {allowed:N0} allowed; at {HEAP_LIMIT:N0} the project stops compiling (CS8103).");
    report.AppendLine("By kind:");
    foreach (var kind in strings.GroupBy(s => _kindOf(s.Text)).OrderByDescending(g => g.Sum(s => s.Bytes))) {
      report.AppendLine(CultureInfo.InvariantCulture, $"  {kind.Sum(s => s.Bytes),12:N0} bytes in {kind.Count():N0} {kind.Key}");
    }
    report.AppendLine("The largest strings:");
    foreach (var one in strings.OrderByDescending(s => s.Bytes).Take(10)) {
      var start = one.Text.Length > 100 ? one.Text[..100] + "..." : one.Text;
      report.AppendLine(CultureInfo.InvariantCulture, $"  {one.Bytes,12:N0} bytes: {start.ReplaceLineEndings(" ")}");
    }
    return report.ToString();
  }

  [Test]
  public async Task ThisAssemblysStringHeap_HasRoomForMoreTestsAsync() {
    var (size, strings) = _thisAssembly();

    await Assert.That(strings.Count).IsGreaterThan(10_000).Because("a measure of the wrong file, or of no strings, proves nothing");
    await Assert.That(_problemWith(size, strings, (int)(HEAP_LIMIT * ALLOWED_SHARE))).IsNull();
  }

  /// <summary>
  /// The project's settings are in force. The feature is marked experimental and an unknown one is ignored in silence, so a
  /// compiler that drops it is caught here, by name.
  /// </summary>
  [Test]
  public async Task LongLiteralsAndGeneratedFilePaths_AreKeptOutOfTheHeapAsync() {
    var strings = _thisAssembly().Strings.ConvertAll(s => s.Text);

    var tooLong = strings.FindAll(s => s.Length > DATA_SECTION_LENGTH);
    var generatedPaths = strings.FindAll(s => s.Contains("TestMetadataGenerator", StringComparison.Ordinal)
      && s.AsSpan().ContainsAny('/', '\\'));

    await Assert.That(tooLong).IsEmpty().Because("the project's experimental-data-section-string-literals feature moves them to the data section");
    await Assert.That(generatedPaths).IsEmpty().Because("the project's PathMap shortens the path of every file TUnit generates");
  }

  [Test]
  public async Task AHeapPastItsShare_IsReported_NamingWhatFillsItAsync() {
    var big = new string('x', 5000);
    var source = $$"""
      class C {
        static string[] All => [
          "{{big}}", "SELECT 1 FROM one_table", "/repo/tests/One.cs", "ATest_DoesThisAsync", "Whizbang.One.ATest_DoesThisAsync"];
      }
      """;
    await using var assembly = new MemoryStream();
    var emitted = CSharpCompilation.Create("probe", [CSharpSyntaxTree.ParseText(source)],
      [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
      new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)).Emit(assembly);
    await Assert.That(emitted.Success).IsTrue().Because(string.Join("; ", emitted.Diagnostics));
    assembly.Position = 0;

    var (size, strings) = _heapOf(assembly);
    var problem = _problemWith(size, strings, allowed: 10_000);

    await Assert.That(strings.Select(s => s.Text)).IsEquivalentTo(
      [big, "SELECT 1 FROM one_table", "/repo/tests/One.cs", "ATest_DoesThisAsync", "Whizbang.One.ATest_DoesThisAsync"]);
    await Assert.That(strings.Sum(s => s.Bytes)).IsLessThanOrEqualTo(size);
    await Assert.That(strings[0].Bytes).IsEqualTo((5000 * 2) + 1 + 2).Because("two bytes a character, one flag byte and a two-byte length");
    await Assert.That(problem).IsNotNull();
    await Assert.That(problem!).Contains($"{strings[0].Bytes,12:N0} bytes: {new string('x', 100)}...")
      .And.Contains(" 1 SQL").And.Contains(" 1 source file paths").And.Contains(" 1 full test names")
      .And.Contains(" 1 test and method names").And.Contains(" 1 other text");
    await Assert.That(_problemWith(size, strings, allowed: size)).IsNull();
  }
}

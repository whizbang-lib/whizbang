// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Generators;

namespace Whizbang.Generators.Tests;

/// <summary>
/// #3375: the generated message JSON context reads a member under each name it had in an earlier version of its message.
/// The member is listed once more under that name, set only where its own name left it at its type's default when a
/// construction sets it, written only while a service may still read the name, and registered with the names it had. A
/// name that is another member's now, or was two members', is read by neither. #3372: a message above version 1, or with
/// a key of its own, is registered with them.
/// </summary>
/// <docs>fundamentals/events/message-contract-versions</docs>
/// <code-under-test>src/Whizbang.Generators/MessageJsonContextGenerator.cs</code-under-test>
[Category("SourceGenerators")]
[Category("JsonSerialization")]
[Category("MessageContracts")]
public class MessageJsonContextFormerNameTests {
  private const string HEADER = """
    #nullable enable
    using System;
    using System.Text.Json.Serialization;
    using Whizbang.Core;
    using Whizbang.Core.Attributes;
    using Whizbang.Core.ValueObjects;
    namespace TestApp;

    """;

  private const string WRITTEN = "global::Whizbang.Core.Serialization.FormerNameWriting.IsWritten";
  private const string REGISTER = "global::Whizbang.Core.Serialization.FormerMemberNames.Register(";
  private const string CONTRACT = "global::Whizbang.Core.Messaging.MessageContracts.Registered.Register(";

  [Test]
  [RequiresAssemblyFiles]
  public async Task ASettableMember_IsListedOnceMoreUnderItsFormerName_AndSetThroughItsSetterAsync() {
    var (context, initializer) = await _generateAsync("""
      public class Moved : IEvent {
        [FormerName("Street")] public string? Line { get; set; }
        public int Floor { get; set; }
      }
      """);

    await Assert.That(context).Contains("var properties = new JsonPropertyInfo[3];").Because("two members, and one of them once more");
    await Assert.That(context).Contains("// Line, under a name it had in an earlier version of the message.");
    await Assert.That(_listed(context, "Line as Street")).IsEqualTo(
      "properties[2] = CreateProperty<string?>(options, \"Line as Street\", \"Street\", static obj => ((global::TestApp.Moved)obj).Line, "
      + "static (obj, value) => ((global::TestApp.Moved)obj).Line = value!, context.GetOrCreateTypeInfo<string?>(options));\n"
      + $"properties[2].ShouldSerialize = {WRITTEN};");
    await Assert.That(context).DoesNotContain("InitAccessorFor_TestApp_Moved_").Because("a set accessor is called as it is");
    await Assert.That(_lines(initializer, REGISTER)).IsEquivalentTo([REGISTER + "typeof(global::TestApp.Moved), \"Line\", \"Street\");"]);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AnInitOnlyMember_IsSetUnderItsFormerNameThroughItsInitAccessorAsync() {
    var (context, _) = await _generateAsync("""
      public record Moved : IEvent {
        [FormerName("Street")] public string? Line { get; init; }
      }
      """);

    await Assert.That(_listed(context, "Line as Street")).IsEqualTo(
      "properties[1] = CreateProperty<string?>(options, \"Line as Street\", \"Street\", static obj => ((global::TestApp.Moved)obj).Line, "
      + "static (obj, value) => InitAccessorFor_TestApp_Moved_Line((global::TestApp.Moved)obj, value!), context.GetOrCreateTypeInfo<string?>(options));\n"
      + $"properties[1].ShouldSerialize = {WRITTEN};");
    await Assert.That(context).Contains("private static extern void InitAccessorFor_TestApp_Moved_Line(global::TestApp.Moved target, string? value);");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AMemberThePrimaryConstructorSets_TakesItsFormerNameOnlyWhereItsOwnLeftTheDefault_AndGetsAnAccessorForItAsync() {
    var (context, initializer) = await _generateAsync("""
      public record Moved([FormerName("Street")] string Line, int Floor) : IEvent;
      """);

    await Assert.That(_listed(context, "Line as Street")).IsEqualTo(
      "properties[2] = CreateProperty<string>(options, \"Line as Street\", \"Street\", static obj => ((global::TestApp.Moved)obj).Line, "
      + "static (obj, value) => { if (global::System.Collections.Generic.EqualityComparer<string>.Default.Equals(((global::TestApp.Moved)obj).Line, default!)) "
      + "{ InitAccessorFor_TestApp_Moved_Line((global::TestApp.Moved)obj, value!); } }, context.GetOrCreateTypeInfo<string>(options));\n"
      + $"properties[2].ShouldSerialize = {WRITTEN};");
    // The construction sets both members, so neither needs an accessor for its own name: only the former name does.
    await Assert.That(context).Contains("private static extern void InitAccessorFor_TestApp_Moved_Line(global::TestApp.Moved target, string value);");
    await Assert.That(context).DoesNotContain("InitAccessorFor_TestApp_Moved_Floor");
    await Assert.That(_lines(initializer, REGISTER)).IsEquivalentTo([REGISTER + "typeof(global::TestApp.Moved), \"Line\", \"Street\");"]);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ASettableMemberAConstructorSets_TakesItsFormerNameOnlyWhereItsOwnLeftTheDefaultAsync() {
    var (context, _) = await _generateAsync("""
      public class Moved(string line) : IEvent {
        [FormerName("Street")] public string Line { get; set; } = line;
      }
      """);

    await Assert.That(_listed(context, "Line as Street")).IsEqualTo(
      "properties[1] = CreateProperty<string>(options, \"Line as Street\", \"Street\", static obj => ((global::TestApp.Moved)obj).Line, "
      + "static (obj, value) => { if (global::System.Collections.Generic.EqualityComparer<string>.Default.Equals(((global::TestApp.Moved)obj).Line, default!)) "
      + "{ ((global::TestApp.Moved)obj).Line = value!; } }, context.GetOrCreateTypeInfo<string>(options));\n"
      + $"properties[1].ShouldSerialize = {WRITTEN};");
    await Assert.That(context).DoesNotContain("InitAccessorFor_TestApp_Moved_");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ANameTwoMembersHad_AndANameThatIsAnotherMembersNow_AreReadByNeither_InAnyCaseAsync() {
    // Nothing says which of them an old value belongs to, and a second property of one name would refuse every message.
    var (context, initializer) = await _generateAsync("""
      public class Cart : IEvent {
        [FormerName("Sum")] public decimal Net { get; set; }
        [FormerName("sum")] public decimal Gross { get; set; }
        [FormerName("coupon")] public string? Code { get; set; }
        public string? Coupon { get; set; }
        [FormerName("Buyer")] public string? Customer { get; set; }
      }
      """);

    await Assert.That(context).Contains("var properties = new JsonPropertyInfo[6];").Because("five members, and the one former name that is nobody else's");
    await Assert.That(_listed(context, "Customer as Buyer")).StartsWith("properties[5] = CreateProperty<string?>(options, \"Customer as Buyer\", \"Buyer\", ");
    await Assert.That(context).DoesNotContain(" as Sum\"");
    await Assert.That(context).DoesNotContain(" as sum\"");
    await Assert.That(context).DoesNotContain(" as coupon\"");
    await Assert.That(_lines(initializer, REGISTER)).IsEquivalentTo([REGISTER + "typeof(global::TestApp.Cart), \"Customer\", \"Buyer\");"]);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AMemberWithSeveralFormerNames_IsRegisteredOnce_UnderTheNameItIsWrittenWith_AndEachIsEscapedAsync() {
    var (context, initializer) = await _generateAsync("""
      public class Moved : IEvent {
        [JsonPropertyName("line_1"), FormerName("Street"), FormerName("Ro\"ad")] public string? Line { get; set; }
      }
      """);

    await Assert.That(context).Contains("var properties = new JsonPropertyInfo[3];");
    await Assert.That(_listed(context, "Line as Street")).StartsWith("properties[1] = CreateProperty<string?>(options, \"Line as Street\", \"Street\", ");
    await Assert.That(_listed(context, "Line as Ro\\\"ad")).StartsWith("properties[2] = CreateProperty<string?>(options, \"Line as Ro\\\"ad\", \"Ro\\\"ad\", ");
    await Assert.That(_lines(initializer, REGISTER))
      .IsEquivalentTo([REGISTER + "typeof(global::TestApp.Moved), \"line_1\", \"Street\", \"Ro\\\"ad\");"]);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AFormerName_IsLeftOutWhereverTheMemberItselfWouldBeAsync() {
    var (context, _) = await _generateAsync("""
      public class Moved : IEvent {
        [FormerName("Street"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public string? Line { get; set; }
        [FormerName("Level"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWriting)] public int Floor { get; set; }
        [FormerName("Town"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? City { get; set; }
      }
      """);

    await Assert.That(_listed(context, "Line as Street")).EndsWith(
      $"\nproperties[5].ShouldSerialize = static (obj, value) => {WRITTEN}(obj, value) && ShouldSerializeWhenNotDefault<string?>(obj, value);");
    await Assert.That(_listed(context, "Floor as Level")).EndsWith("\nproperties[4].ShouldSerialize = ShouldSerializeNever;");
    await Assert.That(_listed(context, "City as Town")).EndsWith($"\nproperties[3].ShouldSerialize = {WRITTEN};")
      .Because("null is never written under a former name, which is all that condition asks");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AVectorUnderAFormerName_IsReadByTheStoredVectorConverterTooAsync() {
    var (context, _) = await _generateAsync("""
      public class PassageEmbedded : IEvent {
        [FormerName("Vector")] public float[]? Embedding { get; set; }
      }
      """);

    await Assert.That(_listed(context, "Embedding as Vector")).EndsWith(
      $"\nproperties[1].ShouldSerialize = {WRITTEN};"
      + "\nproperties[1].CustomConverter = global::Whizbang.Core.Serialization.StoredVectorConverters.ForArray(\"Embedding\", context.GetOrCreateTypeInfo<float[]>(options));");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AProtectedMemberUnderAFormerName_IsReadByItsProtectedConverterTooAsync() {
    // Without it, a value sealed under the former name would be read as the plain text it is not.
    var (context, _) = await _generateAsync("""
      public sealed class CustomerRenamed : IEvent {
        [DataSubjectId] public Guid CustomerId { get; set; }
        [Protected(DataClass.PersonalData), FormerName("Name")] public string? FullName { get; set; }
      }
      """);

    await Assert.That(_listed(context, "FullName as Name")).EndsWith(
      $"\nproperties[2].ShouldSerialize = {WRITTEN};"
      + "\nproperties[2].CustomConverter = new global::Whizbang.Core.DataProtection.ProtectedFieldConverter<string?>("
      + "new global::Whizbang.Core.DataProtection.ProtectedMember(\"FullName\", \"PersonalData\", null, 0), context.GetOrCreateTypeInfo<string?>(options));");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AMessageAboveVersionOne_OrWithAKeyOfItsOwn_IsRegisteredWithThem_AndAnyOtherIsNotAsync() {
    var (context, initializer) = await _generateAsync("""
      public record Cart : IEvent {
        [InVersions(Through = 1, Name = "Customer", Reason = "Renamed")] public string? Buyer { get; init; }
      }
      [SchemaVersion("basket", 1)] public record Trolley : IEvent;
      public record Plain : IEvent;
      """);

    await Assert.That(_lines(initializer, CONTRACT)).IsEquivalentTo([
      CONTRACT + "typeof(global::TestApp.Cart), 2);",
      CONTRACT + "typeof(global::TestApp.Trolley), 1, \"basket\");",
    ]);
    // The name a member had in a version of its message is read like one [FormerName] gives.
    await Assert.That(_listed(context, "Buyer as Customer")).StartsWith("properties[1] = CreateProperty<string?>(options, \"Buyer as Customer\", \"Customer\", ");
    await Assert.That(_lines(initializer, REGISTER)).IsEquivalentTo([REGISTER + "typeof(global::TestApp.Cart), \"Buyer\", \"Customer\");"]);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task WhatIsGeneratedForFormerNames_CompilesAsync() {
    // The context's facade names a type WhizbangIdGenerator emits, so the two run together.
    var errors = GeneratorTestHelper.GetGeneratedCompilationErrors(
      [new MessageJsonContextGenerator(), new WhizbangIdGenerator()],
      HEADER + """
        public class Moved : IEvent {
          [FormerName("Street"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public string? Line { get; set; }
          [FormerName("Level"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWriting)] public int Floor { get; set; }
          [FormerName("Town")] public string? City { get; init; }
        }
        public record Placed([FormerName("Street")] string Line, int Floor) : IEvent;
        public class Sent(string line) : IEvent {
          [FormerName("Street")] public string Line { get; set; } = line;
        }
        public class PassageEmbedded : IEvent {
          [FormerName("Vector")] public float[]? Embedding { get; set; }
        }
        """);

    var messages = errors.Select(static d => d.ToString()).OrderBy(static m => m, StringComparer.Ordinal).ToArray();
    await Assert.That(messages).IsEmpty().Because($"the generated code has to be valid C#: [{string.Join("; ", messages)}]");
  }

  [RequiresAssemblyFiles]
  private static async Task<(string Context, string Initializer)> _generateAsync(string source) {
    var result = GeneratorTestHelper.RunGenerator<MessageJsonContextGenerator>(HEADER + source);
    await Assert.That(result.Diagnostics).DoesNotContain(d => d.Severity == DiagnosticSeverity.Error);
    var context = GeneratorTestHelper.GetGeneratedSource(result, "MessageJsonContext.g.cs");
    var initializer = GeneratorTestHelper.GetGeneratedSource(result, "MessageJsonContextInitializer.g.cs");
    await Assert.That(context).IsNotNull();
    await Assert.That(initializer).IsNotNull();
    return (context!, initializer!);
  }

  /// <summary>
  /// The statements that list a member under a former name, each without its indentation: from the one that creates the
  /// property labeled <paramref name="label"/> to the last that follows it about the same property. Empty when there is none.
  /// </summary>
  private static string _listed(string context, string label) {
    var lines = context.Split('\n').Select(static l => l.Trim()).ToList();
    var at = lines.FindIndex(l => l.Contains($"\"{label}\"", StringComparison.Ordinal));
    if (at < 0) {
      return "";
    }
    var property = Regex.Match(lines[at], @"^properties\[\d+\]", RegexOptions.None, TimeSpan.FromSeconds(5)).Value;
    return string.Join("\n", lines.Skip(at).TakeWhile(l => l.StartsWith(property, StringComparison.Ordinal)));
  }

  /// <summary>Every line of <paramref name="code"/> that starts with <paramref name="call"/>, without its indentation.</summary>
  private static string[] _lines(string code, string call) =>
    [.. code.Split('\n').Select(static l => l.Trim()).Where(l => l.StartsWith(call, StringComparison.Ordinal))];
}

// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Generators;

namespace Whizbang.Generators.Tests;

/// <summary>
/// Issue #2850: the generated message JSON context attaches the protected-member converter to every <c>[Protected]</c>
/// member of a command or event (the attribute read from the property or its primary-constructor parameter), enters each
/// protected object's subject ids around its serialization, and registers the type with its subject id accessor.
/// </summary>
/// <code-under-test>src/Whizbang.Generators/MessageJsonContextGenerator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Generators/Utilities/ProtectedDataResolver.cs</code-under-test>
[Category("SourceGenerators")]
[Category("JsonSerialization")]
public class ProtectedDataGeneratorTests {
  private const string HEADER = """
    #nullable enable
    using System;
    using System.Text.Json.Serialization;
    using Whizbang.Core;
    using Whizbang.Core.Attributes;
    using Whizbang.Core.ValueObjects;
    namespace TestApp;
    """;

  private static async Task<(string Context, string Initializer)> _generateAsync(string source) {
    var result = GeneratorTestHelper.RunGenerator<MessageJsonContextGenerator>(HEADER + source);
    await Assert.That(result.Diagnostics).DoesNotContain(d => d.Severity == DiagnosticSeverity.Error);
    var context = GeneratorTestHelper.GetGeneratedSource(result, "MessageJsonContext.g.cs");
    var initializer = GeneratorTestHelper.GetGeneratedSource(result, "MessageJsonContextInitializer.g.cs");
    await Assert.That(context).IsNotNull();
    await Assert.That(initializer).IsNotNull();
    return (context!, initializer!);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_AProtectedAttributeWithNoDataClass_StillGenerates_WithAnEmptyClass_AndTheCompilerOrKeyRefusesItAsync() {
    // No argument is a compile error (CS7036) and a null one fails when its key is created (SubjectKeyRef refuses an empty
    // class); the generator must not throw on either while the code is being edited.
    var result = GeneratorTestHelper.RunGenerator<MessageJsonContextGenerator>(HEADER + """
      public sealed record CustomerRenamed(
          [DataSubjectId] Guid CustomerId,
          [Protected] string FullName,
          [Protected(null!)] string? Email) : IEvent;
      """);
    var context = GeneratorTestHelper.GetGeneratedSource(result, "MessageJsonContext.g.cs");

    await Assert.That(context).IsNotNull();
    await Assert.That(context!).Contains("new global::Whizbang.Core.DataProtection.ProtectedMember(\"FullName\", \"\", null, 0)");
    await Assert.That(context!).Contains("new global::Whizbang.Core.DataProtection.ProtectedMember(\"Email\", \"\", null, 0)");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_APositionalProtectedEvent_AttachesTheConverterToEachProtectedMember_AndRegistersTheTypeAsync() {
    var (context, initializer) = await _generateAsync("""
      public sealed record CustomerRegistered(
          [DataSubjectId] Guid CustomerId,
          [Protected(DataClass.PersonalData)] string FullName,
          [Protected(DataClass.Financial)] string? TaxId,
          [Protected(DataClass.PersonalData, purpose: "Marketing")] int? Score,
          string Country) : IEvent;
      """);

    await Assert.That(context).Contains(
      "new global::Whizbang.Core.DataProtection.ProtectedFieldConverter<string>(new global::Whizbang.Core.DataProtection.ProtectedMember(\"FullName\", \"PersonalData\", null, 0)");
    await Assert.That(context).Contains(
      "new global::Whizbang.Core.DataProtection.ProtectedFieldConverter<string?>(new global::Whizbang.Core.DataProtection.ProtectedMember(\"TaxId\", \"Financial\", null, 0)");
    await Assert.That(context).Contains(
      "new global::Whizbang.Core.DataProtection.ProtectedMember(\"Score\", \"PersonalData\", \"Marketing\", 0)");
    await Assert.That(context).DoesNotContain("ProtectedMember(\"Country\"");
    await Assert.That(context).Contains("jsonTypeInfo.OnSerializing = global::Whizbang.Core.DataProtection.SubjectKeyLeaseScope.EnterObject;");
    await Assert.That(context).Contains("jsonTypeInfo.OnSerialized = global::Whizbang.Core.DataProtection.SubjectKeyLeaseScope.ExitObject;");
    await Assert.That(initializer).Contains("global::Whizbang.Core.DataProtection.ProtectedTypes.Register(typeof(global::TestApp.CustomerRegistered)");
    await Assert.That(initializer).Contains("global::Whizbang.Core.DataProtection.ProtectedTypes.SubjectIdOf(((global::TestApp.CustomerRegistered)p).CustomerId)");
    await Assert.That(initializer).Contains("new string[] { \"CustomerId\" }");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_AClassWithAttributedProperties_AndTwoSubjects_KeysEachMemberByItsSubjectAsync() {
    var (context, initializer) = await _generateAsync("""
      public sealed class PaymentSent : IEvent {
        [DataSubjectId] public Guid PayerId { get; init; }
        [DataSubjectId, JsonPropertyName("payee")] public MessageId PayeeId { get; init; }
        [Protected(DataClass.PersonalData, Subject = nameof(PayerId))] public string? PayerName { get; init; }
        [Protected(DataClass.PersonalData, Subject = nameof(PayeeId))] public string? PayeeName { get; init; }
      }
      """);

    await Assert.That(context).Contains("ProtectedMember(\"PayerName\", \"PersonalData\", null, 0)");
    await Assert.That(context).Contains("ProtectedMember(\"PayeeName\", \"PersonalData\", null, 1)");
    await Assert.That(initializer).Contains("new string[] { \"PayerId\", \"payee\" }");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_AnEventWithNothingProtected_GetsNoProtectionAsync() {
    var (context, initializer) = await _generateAsync("""
      public sealed record OrderPlaced([property: DataSubjectId] Guid CustomerId, string Item) : IEvent;
      """);

    await Assert.That(context).DoesNotContain("ProtectedFieldConverter");
    await Assert.That(context).DoesNotContain("SubjectKeyLeaseScope");
    await Assert.That(initializer).DoesNotContain("ProtectedTypes.Register");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_AMemberWhoseSubjectIsUnknown_StillGetsItsConverter_SoAWriteFailsRatherThanLeakAsync() {
    var result = GeneratorTestHelper.RunGenerator<MessageJsonContextGenerator>(HEADER + """
      public sealed record Orphaned([Protected(DataClass.Health)] string Diagnosis) : IEvent;
      """);
    var context = GeneratorTestHelper.GetGeneratedSource(result, "MessageJsonContext.g.cs");

    await Assert.That(context!).Contains("ProtectedMember(\"Diagnosis\", \"Health\", null, -1)");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_APerspectiveModelsProtectedMembers_GetTheDocumentConverter_AnOwnedGetter_AndTheirStorageAsync() {
    var (context, initializer) = await _generateAsync("""
      public sealed record AccountOpened([property: StreamId] Guid AccountId) : IEvent;

      public sealed record AccountModel {
        [DataSubjectId] public Guid AccountId { get; init; }
        [Protected(DataClass.PersonalData, purpose: "Contact", Indexed = true)] public string? Email { get; init; }
        [Protected(DataClass.PersonalData, Storage = ProtectedStorage.Plaintext)] public string? Nickname { get; init; }
        [Protected(DataClass.Financial, Storage = ProtectedStorage.Ciphertext, Indexed = true)] public int Score { get; init; }
        public string Region { get; init; } = "";
      }

      public sealed class AccountPerspective : Whizbang.Core.Perspectives.IPerspectiveFor<AccountModel, AccountOpened> {
        public AccountModel Apply(AccountModel current, AccountOpened @event) => current;
      }
      """);

    await Assert.That(context).Contains(
      "new global::Whizbang.Core.DataProtection.ProtectedDocumentFieldConverter<string?>(new global::Whizbang.Core.DataProtection.ProtectedMember(\"Email\", \"PersonalData\", \"Contact\", 0) { Indexed = true }");
    await Assert.That(context).Contains(
      "new global::Whizbang.Core.DataProtection.ProtectedMember(\"Nickname\", \"PersonalData\", null, 0) { Storage = global::Whizbang.Core.Attributes.ProtectedStorage.Plaintext }");
    await Assert.That(context).Contains(
      "new global::Whizbang.Core.DataProtection.ProtectedMember(\"Score\", \"Financial\", null, 0) { Storage = global::Whizbang.Core.Attributes.ProtectedStorage.Ciphertext, Indexed = true }");
    await Assert.That(context).Contains("].Get = global::Whizbang.Core.DataProtection.ProtectedDocuments.Owned(properties[");
    await Assert.That(context).DoesNotContain("ProtectedMember(\"Region\"");
    await Assert.That(context).DoesNotContain("ProtectedFieldConverter<string?>(new global::Whizbang.Core.DataProtection.ProtectedMember(\"Email\"")
      .Because("a model member is stored by the document converter, never the message one");
    await Assert.That(initializer).Contains("ProtectedTypes.RegisterDocument(typeof(global::TestApp.AccountModel)");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_AModelNamedOnlyByItsPerspective_IsProtectedToo_AndAMessageGetsNoOwnedGetterAsync() {
    var (context, initializer) = await _generateAsync("""
      public sealed record PatientSeen([property: StreamId, DataSubjectId] Guid PatientId, [Protected(DataClass.Health)] string Note) : IEvent;

      public sealed class ChartPerspective : Whizbang.Core.Perspectives.IPerspectiveFor<ChartPerspective.Chart, PatientSeen> {
        public sealed record Chart([property: DataSubjectId] Guid PatientId, [property: Protected(DataClass.Health)] string? LastNote);

        public Chart Apply(Chart current, PatientSeen @event) => current;
      }
      """);

    await Assert.That(context).Contains("ProtectedDocumentFieldConverter<string?>(new global::Whizbang.Core.DataProtection.ProtectedMember(\"LastNote\", \"Health\", null, 0)");
    await Assert.That(context).Contains("ProtectedFieldConverter<string>(new global::Whizbang.Core.DataProtection.ProtectedMember(\"Note\", \"Health\", null, 0)");
    await Assert.That(initializer).Contains("ProtectedTypes.RegisterDocument(typeof(global::TestApp.ChartPerspective.Chart)");
    await Assert.That(initializer).Contains("ProtectedTypes.Register(typeof(global::TestApp.PatientSeen)")
      .Because("a message registers as a message, never a document");
    await Assert.That(context.Split("ProtectedDocuments.Owned").Length - 1).IsEqualTo(1);
  }
}

// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.CodeAnalysis;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Generators.Tests;

/// <summary>
/// Tests for <see cref="ProtectedDataAnalyzer"/> (#2850): WHIZ149, a protected member with no subject; WHIZ144, a subject
/// id that is itself protected; WHIZ145, a protected value used as an identifier or key; WHIZ146, a protected member whose
/// subject is ambiguous or unknown; WHIZ147, a protected member outside a command or event; WHIZ148, a subject id of a
/// type that cannot name a subject. Every one is an error.
/// </summary>
/// <code-under-test>src/Whizbang.Generators/ProtectedDataAnalyzer.cs</code-under-test>
[Category("Analyzers")]
public class ProtectedDataAnalyzerTests {
  private const string HEADER = """
    using System;
    using System.Collections.Generic;
    using Whizbang.Core;
    using Whizbang.Core.Attributes;
    using Whizbang.Core.ValueObjects;
    namespace TestApp;

    """;

  private static async Task<Diagnostic[]> _diagnosticsAsync(string source) =>
    [.. (await AnalyzerTestHelper.GetDiagnosticsAsync<ProtectedDataAnalyzer>(HEADER + source)).Where(d => d.Id.StartsWith("WHIZ1", StringComparison.Ordinal))];

  [Test]
  [RequiresAssemblyFiles]
  public async Task AValidDeclaration_ReportsNothingAsync() {
    var diagnostics = await _diagnosticsAsync("""
      [DataSubject]
      public sealed record Customer(Guid Id);
      public sealed record CustomerRegistered(
          [DataSubjectId] Guid CustomerId,
          [Protected(DataClass.PersonalData)] string FullName,
          [Protected(DataClass.Financial, purpose: "Tax")] string TaxId) : IEvent;
      public sealed record Transfer(
          [DataSubjectId] Guid? PayerId,
          [DataSubjectId] MessageId PayeeId,
          [Protected(DataClass.PersonalData, Subject = nameof(PayerId))] string Payer,
          [Protected(DataClass.PersonalData, Subject = nameof(PayeeId))] string Payee) : ICommand;
      """);

    await Assert.That(diagnostics.Length).IsEqualTo(0);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AProtectedMember_WithNoSubjectId_ReportsWHIZ149Async() {
    var diagnostics = await _diagnosticsAsync("""
      public sealed record PatientAdmitted([Protected(DataClass.Health)] string Diagnosis) : IEvent;
      """);

    var found = diagnostics.Where(d => d.Id == "WHIZ149").ToArray();
    await Assert.That(found.Length).IsEqualTo(1);
    await Assert.That(found[0].Severity).IsEqualTo(DiagnosticSeverity.Error);
    await Assert.That(found[0].GetMessage(CultureInfo.InvariantCulture)).Contains("PatientAdmitted");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ASubjectIdOnABaseType_SatisfiesADerivedEventsProtectedMemberAsync() {
    var diagnostics = await _diagnosticsAsync("""
      public abstract record PatientEvent([property: DataSubjectId] Guid PatientId) : IEvent;
      public sealed record PatientAdmitted(Guid PatientId, [property: Protected(DataClass.Health)] string Diagnosis) : PatientEvent(PatientId);
      """);

    await Assert.That(diagnostics.Length).IsEqualTo(0);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ASubjectIdThatIsProtected_ReportsWHIZ144Async() {
    var diagnostics = await _diagnosticsAsync("""
      public sealed record Registered([DataSubjectId, Protected(DataClass.PersonalData)] Guid CustomerId) : IEvent;
      """);

    var found = diagnostics.Where(d => d.Id == "WHIZ144").ToArray();
    await Assert.That(found.Length).IsEqualTo(1);
    await Assert.That(found[0].Severity).IsEqualTo(DiagnosticSeverity.Error);
    await Assert.That(found[0].GetMessage(CultureInfo.InvariantCulture)).Contains("CustomerId");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AProtectedStreamIdOrSupersedingKey_ReportsWHIZ145Async() {
    var diagnostics = await _diagnosticsAsync("""
      public sealed record EmailChanged(
          [DataSubjectId] Guid CustomerId,
          [property: StreamId, Protected(DataClass.PersonalData)] Guid Account,
          [SupersedingKey, Protected(DataClass.PersonalData)] string Email) : IEvent;
      """);

    var found = diagnostics.Where(d => d.Id == "WHIZ145").ToArray();
    await Assert.That(found.Length).IsEqualTo(2);
    await Assert.That(found.All(d => d.Severity == DiagnosticSeverity.Error)).IsTrue();
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task TwoSubjects_AndAMemberNamingNone_OrNamingANonSubject_ReportWHIZ146Async() {
    var diagnostics = await _diagnosticsAsync("""
      public sealed record Transfer(
          [DataSubjectId] Guid PayerId,
          [DataSubjectId] Guid PayeeId,
          [Protected(DataClass.PersonalData)] string Note,
          [Protected(DataClass.PersonalData, Subject = "Nobody")] string Memo) : IEvent;
      """);

    var found = diagnostics.Where(d => d.Id == "WHIZ146").ToArray();
    await Assert.That(found.Length).IsEqualTo(2);
    await Assert.That(found.Any(d => d.GetMessage(CultureInfo.InvariantCulture).Contains("Note"))).IsTrue();
    await Assert.That(found.Any(d => d.GetMessage(CultureInfo.InvariantCulture).Contains("Nobody"))).IsTrue();
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AProtectedMemberOutsideACommandOrEvent_ReportsWHIZ147Async() {
    var diagnostics = await _diagnosticsAsync("""
      public sealed class Address {
        [DataSubjectId] public Guid OwnerId { get; set; }
        [Protected(DataClass.PersonalData)] public string? Street { get; set; }
      }
      """);

    var found = diagnostics.Where(d => d.Id == "WHIZ147").ToArray();
    await Assert.That(found.Length).IsEqualTo(1);
    await Assert.That(found[0].GetMessage(CultureInfo.InvariantCulture)).Contains("Street");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AProtectedMemberOfAPerspectiveModel_IsNotWHIZ147_WhereverTheModelIsDeclaredAsync() {
    var diagnostics = await _diagnosticsAsync("""
      public sealed record AccountOpened([property: StreamId] Guid AccountId) : IEvent;
      public sealed record AccountModel {
        [DataSubjectId] public Guid AccountId { get; init; }
        [Protected(DataClass.PersonalData, Storage = ProtectedStorage.Plaintext)] public string? Email { get; init; }
      }
      public sealed class AccountPerspective : Whizbang.Core.Perspectives.IPerspectiveFor<AccountModel, AccountOpened> {
        public AccountModel Apply(AccountModel current, AccountOpened @event) => current;
      }
      public static class Elsewhere {
        public sealed record Chart([property: DataSubjectId] Guid PatientId, [property: Protected(DataClass.Health)] string? Note);
      }
      public sealed class ChartPerspective : Whizbang.Core.Perspectives.IPerspectiveFor<Elsewhere.Chart, AccountOpened> {
        public Elsewhere.Chart Apply(Elsewhere.Chart current, AccountOpened @event) => current;
      }
      """);

    await Assert.That(diagnostics.Length).IsEqualTo(0);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task APerspectiveModel_WithNoSubject_OrAnAmbiguousOne_ReportsWHIZ149AndWHIZ146Async() {
    var diagnostics = await _diagnosticsAsync("""
      public sealed record Opened([property: StreamId] Guid Id) : IEvent;
      public sealed record NoSubject([property: Protected(DataClass.Health)] string? Note);
      public sealed record TwoSubjects(
          [property: DataSubjectId] Guid PayerId,
          [property: DataSubjectId] Guid PayeeId,
          [property: Protected(DataClass.Financial)] string? Memo);
      public sealed class NoSubjectPerspective : Whizbang.Core.Perspectives.IPerspectiveFor<NoSubject, Opened> {
        public NoSubject Apply(NoSubject current, Opened @event) => current;
      }
      public sealed class TwoSubjectsPerspective : Whizbang.Core.Perspectives.IPerspectiveFor<TwoSubjects, Opened> {
        public TwoSubjects Apply(TwoSubjects current, Opened @event) => current;
      }
      """);

    await Assert.That(diagnostics.Select(d => d.Id)).IsEquivalentTo(["WHIZ149", "WHIZ146"]);
    await Assert.That(diagnostics.Single(d => d.Id == "WHIZ146").GetMessage(CultureInfo.InvariantCulture)).Contains("Memo");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AProtectedModelMember_ThatIsPromotedOrNotAScalar_ReportsWHIZ153Async() {
    var diagnostics = await _diagnosticsAsync("""
      public sealed record Opened([property: StreamId] Guid Id) : IEvent;
      public sealed record Address(string Street);
      public enum Tier { Basic, Gold }
      public sealed record Profile {
        [DataSubjectId] public Guid OwnerId { get; init; }
        [Protected(DataClass.PersonalData), Whizbang.Core.Perspectives.PhysicalField] public string? Promoted { get; init; }
        [Protected(DataClass.PersonalData)] public Address? Home { get; init; }
        [Protected(DataClass.PersonalData)] public List<string>? Aliases { get; init; }
        [Protected(DataClass.PersonalData)] public Tier Level { get; init; }
        [Protected(DataClass.PersonalData)] public string? Name { get; init; }
        [Protected(DataClass.PersonalData)] public DateTime? Born { get; init; }
        [Protected(DataClass.Financial)] public decimal Balance { get; init; }
        [Protected(DataClass.Financial)] public Guid Account { get; init; }
      }
      public sealed class ProfilePerspective : Whizbang.Core.Perspectives.IPerspectiveFor<Profile, Opened> {
        public Profile Apply(Profile current, Opened @event) => current;
      }
      public sealed class NotAModel {
        [DataSubjectId] public Guid OwnerId { get; init; }
        [Protected(DataClass.PersonalData)] public List<string>? Ignored { get; init; }
      }
      """);

    var found = diagnostics.Where(d => d.Id == "WHIZ153").Select(d => d.GetMessage(CultureInfo.InvariantCulture)).ToArray();
    await Assert.That(found.Length).IsEqualTo(4);
    await Assert.That(found).Contains(m => m.Contains("'Promoted'") && m.Contains("[PhysicalField]"));
    await Assert.That(found).Contains(m => m.Contains("'Home'"));
    await Assert.That(found).Contains(m => m.Contains("'Aliases'"));
    await Assert.That(found).Contains(m => m.Contains("'Level'"));
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ASubjectIdOfAnotherType_ReportsWHIZ148Async() {
    var diagnostics = await _diagnosticsAsync("""
      public sealed record Registered(
          [DataSubjectId] string CustomerId,
          [DataSubjectId] Guid[] HouseholdIds,
          [Protected(DataClass.PersonalData, Subject = nameof(CustomerId))] string Name) : IEvent;
      """);

    var found = diagnostics.Where(d => d.Id == "WHIZ148").ToArray();
    await Assert.That(found.Length).IsEqualTo(2);
    await Assert.That(found.Any(d => d.GetMessage(CultureInfo.InvariantCulture).Contains("CustomerId"))).IsTrue();
    await Assert.That(found.Any(d => d.GetMessage(CultureInfo.InvariantCulture).Contains("HouseholdIds"))).IsTrue();
  }
}

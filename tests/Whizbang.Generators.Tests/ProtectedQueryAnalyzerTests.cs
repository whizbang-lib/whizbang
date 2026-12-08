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
/// Tests for <see cref="ProtectedQueryAnalyzer"/> (#2918): WHIZ152 for every lens query operator the database cannot answer
/// over a protected perspective model member stored sealed, and nothing for a plaintext member, a projection, or an
/// equality lookup on an indexed member.
/// </summary>
/// <code-under-test>src/Whizbang.Generators/ProtectedQueryAnalyzer.cs</code-under-test>
[Category("Analyzers")]
public class ProtectedQueryAnalyzerTests {
  private const string MODEL = """
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using Whizbang.Core;
    using Whizbang.Core.Attributes;
    using Whizbang.Core.DataProtection;
    using Whizbang.Core.Lenses;
    namespace TestApp;

    public sealed record Account {
      [DataSubjectId] public Guid AccountId { get; init; }
      [Protected(DataClass.PersonalData)] public string? Email { get; init; }
      [Protected(DataClass.PersonalData, Indexed = true)] public string? Phone { get; init; }
      [Protected(DataClass.PersonalData, Storage = ProtectedStorage.Plaintext)] public string? Nickname { get; init; }
      [Protected(DataClass.Financial, Storage = ProtectedStorage.Ciphertext)] public int Score { get; init; }
      public string Region { get; init; } = "";
    }

    public sealed record Owner { public Guid Id { get; init; } public string? Email { get; init; } }

    public static class Queries {
      public static void Run(IQueryable<PerspectiveRow<Account>> rows, IQueryable<Owner> owners, string value, List<string> values) {

    """;

  private const string END = """

      }

      public static bool Check(string? value) => value is null;

      public static IQueryable<PerspectiveRow<Account>> Select(this IQueryable<PerspectiveRow<Account>> rows) => rows;
    }
    """;

  private static async Task<Diagnostic[]> _diagnosticsAsync(string body) =>
    [.. (await AnalyzerTestHelper.GetDiagnosticsAsync<ProtectedQueryAnalyzer>(MODEL + body + END)).Where(d => d.Id == "WHIZ152")];

  [Test]
  [RequiresAssemblyFiles]
  public async Task EveryOperatorTheDatabaseCannotAnswer_ReportsWHIZ152Async() {
    var diagnostics = await _diagnosticsAsync("""
          _ = rows.Where(r => r.Data.Email == value);
          _ = rows.Where(r => string.Compare(r.Data.Email, value) < 0);
          _ = rows.Where(r => r.Data.Email!.Contains("@"));
          _ = rows.Where(r => r.Data.Email!.StartsWith("a"));
          _ = rows.OrderBy(r => r.Data.Email);
          _ = rows.OrderBy(r => r.Id).ThenBy(r => r.Data.Score);
          _ = rows.GroupBy(r => r.Data.Email);
          _ = rows.Join(owners, r => r.Data.Email, o => o.Email, (r, o) => r.Id);
          _ = rows.Any(r => r.Data.Score > 3);
          _ = rows.Where(r => r.Data.Phone!.StartsWith("1"));
          _ = rows.OrderBy(r => r.Data.Phone);
          _ = rows.Select(r => r.Data.Email).Where(e => e == value);
          _ = rows.Select(r => r.Data.Score).Distinct();
          _ = rows.Select(r => (r.Data.Email)).Distinct();
          _ = rows.Where(r => (r.Data.Phone + "") == value);
          _ = rows.Where(r => string.Equals(r.Data.Phone, value));
          _ = rows.Where(r => Check(r.Data.Phone));
          _ = rows.Where(r => new Tuple<string?>(r.Data.Phone).Item1 == value);
      """);

    await Assert.That(diagnostics.Length).IsEqualTo(18);
    var messages = diagnostics.Select(d => d.GetMessage(CultureInfo.InvariantCulture)).ToArray();
    await Assert.That(messages).Contains(m => m.Contains("'Account.Email'") && m.Contains("'OrderBy'"));
    await Assert.That(messages).Contains(m => m.Contains("'Account.Phone'") && m.Contains("equality and Contains only"));
    await Assert.That(messages).Contains(m => m.Contains("'Distinct'") && m.Contains("still sealed"));
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task APlaintextMember_AProjection_AndAnIndexedEqualityLookup_ReportNothingAsync() {
    var diagnostics = await _diagnosticsAsync("""
          _ = rows.Where(r => r.Data.Nickname == value).OrderBy(r => r.Data.Nickname);
          _ = rows.Select(r => new { r.Data.Email, r.Data.Score });
          _ = rows.Select(r => r.Data.Email).Take(3);
          _ = rows.Where(r => r.Data.Phone == value || r.Data.Phone != null);
          _ = rows.Where(r => values.Contains(r.Data.Phone!));
          _ = rows.Where(r => r.Data.Region == value).OrderBy(r => r.Data.Region);
          var row = rows.First();
          _ = row.Data.Email == value;
          _ = new[] { row }.Where(r => r.Data.Email == value);
          _ = rows.Select(r => r.Data.Nickname).Distinct();
          _ = rows.Where(r => (string?)r.Data.Phone == value);
          System.Linq.Expressions.Expression<Func<PerspectiveRow<Account>, string?>> selector = r => r.Data.Nickname;
          _ = rows.Select(selector).Distinct();
          _ = rows.First().ToString();
          _ = rows.Select(r => r.Data.Email).SelectMany(e => e!).ToList();
          _ = rows.Select().Where(r => r.Data.Region == value);
          _ = rows.Where(r => ProtectedIndex.Stored(r.Data.Phone) == value);
      """);

    await Assert.That(diagnostics.Length).IsEqualTo(0);
  }
}

// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.Postgres.DataProtection.Integration.Tests;

/// <summary>
/// A protected perspective model read through generated GraphQL lens fields over the turnkey Entity Framework Core
/// registration: a field answers what the lens answers, the opened value of each protected member, on every field shape
/// (paged, a plain list, projection off), and never the form the row stores it in. Filters and sorts over a sealed member
/// are refused as the lens refuses them; an indexed member answers equality.
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/QueryTranslation/ProtectedQueryRewriter.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/QueryTranslation/ProtectedQueryCompiler.cs</code-under-test>
[Category("Integration")]
[Category("Postgres")]
[ClassDataSource<GraphQLLensHost>(Shared = SharedType.PerClass)]
public sealed class GraphQLProtectedLensTests(GraphQLLensHost host) {
  private const string MEMBERS = "name nickname secret email score";

  public static IEnumerable<Func<(string Field, string Query)>> SelectingQueries() {
    yield return () => ("profiles", $"{{ profiles(where: {{ data: {{ name: {{ eq: \"one\" }} }} }}) {{ nodes {{ data {{ {MEMBERS} }} }} }} }}");
    yield return () => ("profileList", $"{{ profileList(where: {{ data: {{ name: {{ eq: \"one\" }} }} }}) {{ data {{ {MEMBERS} }} }} }}");
    yield return () => ("wholeProfiles", $"{{ wholeProfiles(where: {{ data: {{ name: {{ eq: \"one\" }} }} }}) {{ nodes {{ data {{ {MEMBERS} }} }} }} }}");
  }

  [Test]
  [MethodDataSource(nameof(SelectingQueries))]
  public async Task ALensField_ReturnsEachProtectedMembersValue_NeverItsStoredFormAsync(string field, string query) {
    var response = await host.ExecuteAsync(query);

    var data = _rows(response, field).Single();
    await Assert.That(data.GetProperty("name").GetString()).IsEqualTo("one").Because(response);
    await Assert.That(data.GetProperty("nickname").GetString()).IsEqualTo("ada");
    await Assert.That(data.GetProperty("secret").GetString()).IsEqualTo("secret-1");
    await Assert.That(data.GetProperty("email").GetString()).IsEqualTo("ada@example.com");
    await Assert.That(data.GetProperty("score").GetInt32()).IsEqualTo(11);
    await _assertNothingStoredAsync(response);
  }

  [Test]
  public async Task AnIndexedMember_AnswersEqualityAndIn_ThroughALensFieldAsync() {
    var eq = await host.ExecuteAsync("{ profiles(where: { data: { email: { eq: \"bob@example.com\" } } }) { nodes { data { name email } } } }");
    var @in = await host.ExecuteAsync("{ profiles(where: { data: { email: { in: [\"ada@example.com\"] } } }) { nodes { data { name } } } }");

    await Assert.That(_rows(eq, "profiles").Select(r => r.GetProperty("name").GetString()!)).IsEquivalentTo(["two"]).Because(eq);
    await Assert.That(_rows(eq, "profiles").Single().GetProperty("email").GetString()).IsEqualTo("bob@example.com");
    await Assert.That(_rows(@in, "profiles").Select(r => r.GetProperty("name").GetString()!)).IsEquivalentTo(["one"]).Because(@in);
    await _assertNothingStoredAsync(eq);
  }

  public static IEnumerable<Func<string>> RefusedQueries() {
    yield return () => "{ profiles(where: { data: { secret: { eq: \"secret-1\" } } }) { nodes { data { name } } } }";
    yield return () => "{ profiles(where: { data: { email: { contains: \"ada\" } } }) { nodes { data { name } } } }";
    yield return () => "{ profiles(where: { data: { score: { gt: 1 } } }) { nodes { data { name } } } }";
    yield return () => "{ profiles(order: [{ data: { secret: ASC } }]) { nodes { data { name } } } }";
    yield return () => "{ profiles(order: [{ data: { email: DESC } }]) { nodes { data { name } } } }";
    yield return () => "{ profileList(order: [{ data: { score: ASC } }]) { data { name } } }";
  }

  [Test]
  [MethodDataSource(nameof(RefusedQueries))]
  public async Task AFilterOrSortOnASealedMember_IsRefused_AnsweringNoRowsAsync(string query) {
    var response = await host.ExecuteAsync(query);

    using var json = JsonDocument.Parse(response);
    await Assert.That(json.RootElement.TryGetProperty("errors", out var errors)).IsTrue().Because(response);
    await Assert.That(errors.GetRawText()).Contains("protected member stored sealed").Because(response);
    var answered = json.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
      && data.EnumerateObject().Any(f => f.Value.ValueKind != JsonValueKind.Null);
    await Assert.That(answered).IsFalse().Because("a refused query answers no rows: " + response);
  }

  [Test]
  public async Task APlaintextMember_IsFilteredAndSorted_AsAnyOtherAsync() {
    var response = await host.ExecuteAsync(
      "{ profiles(where: { data: { nickname: { in: [\"ada\", \"bob\"] } } }, order: [{ data: { nickname: DESC } }]) { nodes { data { name } } } }");

    await Assert.That(_rows(response, "profiles").Select(r => r.GetProperty("name").GetString()!)).IsEquivalentTo(["two", "one"]).Because(response);
  }

  // Nothing of either stored document's sealed values (ciphertext, nonce, key id, hash) is in the response.
  private async Task _assertNothingStoredAsync(string response) {
    foreach (var profile in new[] { GraphQLLensHost.Ada.ProfileId, GraphQLLensHost.Bob.ProfileId }) {
      using var stored = JsonDocument.Parse(await host.StoredDocumentAsync(profile));
      foreach (var member in new[] { "Secret", "Email", "Score" }) {
        var envelope = stored.RootElement.GetProperty(member);
        await Assert.That(envelope.ValueKind).IsEqualTo(JsonValueKind.Object).Because($"{member} is stored sealed");
        foreach (var part in envelope.EnumerateObject().Where(p => p.Name is "ct" or "nonce" or "dek" or "h")) {
          await Assert.That(response).DoesNotContain(part.Value.GetString()!).Because($"{member}.{part.Name} stays in the row");
        }
      }
    }
    await Assert.That(response).DoesNotContain("\\u0022ct\\u0022").And.DoesNotContain("\\\"ct\\\"");
  }

  private static List<JsonElement> _rows(string response, string field) {
    var root = JsonElement.Parse(response);
    if (root.GetProperty("data").ValueKind != JsonValueKind.Object
        || root.GetProperty("data").GetProperty(field) is not { ValueKind: JsonValueKind.Object or JsonValueKind.Array } result) {
      throw new InvalidOperationException($"{field} answered no rows: {response}");
    }
    var rows = result.ValueKind == JsonValueKind.Array ? result : result.GetProperty("nodes");
    return [.. rows.EnumerateArray().Select(r => r.GetProperty("data"))];
  }
}

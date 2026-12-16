// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using HotChocolate;
using HotChocolate.Execution;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Transports.HotChocolate.Postgres.Integration.Tests.Baseline;

/// <summary>
/// What each generated lens field answers today, over every kind of member, through the turnkey Entity Framework Core
/// registration against a real PostgreSQL (#3166). The SQL provider replaces this path and has to give the same answer
/// to every case in <see cref="BaselineCases"/>, except the intentional differences recorded there.
/// </summary>
/// <code-under-test>src/Whizbang.Transports.HotChocolate.Generators/GraphQLLensTypeGenerator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCorePostgresLensQuery.cs</code-under-test>
[Category("Integration")]
[Category("Postgres")]
[ClassDataSource<BaselineHost>(Shared = SharedType.PerTestSession)]
public sealed class LensQueryBaselineTests(BaselineHost host) {
  /// <summary>The baseline cases, one test each.</summary>
  public static IEnumerable<Func<BaselineCase>> Cases() => BaselineCases.All.Select(c => (Func<BaselineCase>)(() => c));

  [Test]
  [MethodDataSource(nameof(Cases))]
  public async Task Lens_AnswersTheBaselineCaseAsync(BaselineCase @case) {
    var expected = BaselineCases.IntentionalDifferences.TryGetValue(@case, out var difference) ? difference.Today : @case.Expected;

    var actual = await AnswerAsync(host, @case);

    await Assert.That(Matches(expected, actual)).IsTrue().Because($"{@case}: expected {expected}, got {actual}");
  }

  [Test]
  public async Task PagedLens_TheNextPage_ContinuesFromTheCursorAsync() {
    var first = _json(await host.ExecuteAsync(
      "{ scalarItems(first: 2, order: [{ data: { count: ASC } }]) { nodes { key: id } pageInfo { hasNextPage endCursor } } }"));
    var cursor = first.RootElement.GetProperty("data").GetProperty("scalarItems").GetProperty("pageInfo").GetProperty("endCursor").GetString();

    var second = await host.ExecuteAsync(
      $"{{ scalarItems(first: 2, after: \"{cursor}\", order: [{{ data: {{ count: ASC }} }}]) {{ nodes {{ key: id }} pageInfo {{ hasNextPage }} }} }}");

    var secondJson = _json(second);
    await Assert.That(_labels(first, ordered: true)).IsEqualTo("s1,s2");
    await Assert.That(_hasNextPage(first)).IsTrue();
    await Assert.That(_labels(secondJson, ordered: true)).IsEqualTo("s3,s4");
    await Assert.That(_hasNextPage(secondJson)).IsFalse();
  }

  /// <summary>
  /// Today a sealed member selected through a lens field comes back as the envelope stored in the row (its ciphertext,
  /// key ids and, for an indexed member, its lookup hash), not as its value: the projection reads the stored member
  /// directly, past the converter that opens it. A plaintext member comes back as its value. This is wrong today and is
  /// an intentional difference for the SQL provider, which returns the opened value (#3166).
  /// </summary>
  [Test]
  public async Task ProtectedLens_ProjectsASealedMemberAsItsStoredEnvelopeTodayAsync() {
    var result = _json(await host.ExecuteAsync(
      "{ protectedItems(where: { data: { name: { eq: \"one\" } } }) { nodes { data { nickname secret email } } } }"));

    var data = result.RootElement.GetProperty("data").GetProperty("protectedItems").GetProperty("nodes")[0].GetProperty("data");
    using var secret = JsonDocument.Parse(data.GetProperty("secret").GetString()!);
    using var email = JsonDocument.Parse(data.GetProperty("email").GetString()!);
    await Assert.That(data.GetProperty("nickname").GetString()).IsEqualTo("ada");
    await Assert.That(secret.RootElement.TryGetProperty("ct", out _)).IsTrue();
    await Assert.That(email.RootElement.TryGetProperty("ct", out _)).IsTrue();
    await Assert.That(email.RootElement.TryGetProperty("h", out _)).IsTrue();
  }

  /// <summary>Runs <paramref name="case"/> and writes its answer in the form <see cref="BaselineCase.Expected"/> takes.</summary>
  public static async Task<string> AnswerAsync(BaselineHost host, BaselineCase @case) =>
    Outcome(await host.ExecuteAsync(QueryOf(@case)), @case.Ordered);

  /// <summary>The query a case runs: its lens field, its arguments, and the key of each row it returns.</summary>
  public static string QueryOf(BaselineCase @case) {
    var arguments = @case.Arguments.Length == 0 ? "" : $"({@case.Arguments})";
    var selection = @case.Lens switch {
      "orders" or "products" => "nodes { data { key: id } }",
      "filteredItems" => "data { key: id }",
      "catalogProducts" or "catalogInventory" => "nodes { data { key: productId } }",
      _ => "nodes { key: id }",
    };
    return $"{{ {@case.Lens}{arguments} {{ {selection} }} }}";
  }

  /// <summary>Whether an answer matches the expected one; an expected error matches any error containing its fragment.</summary>
  public static bool Matches(string expected, string actual) =>
    expected.StartsWith("error: ", StringComparison.Ordinal)
      ? actual.StartsWith("error: ", StringComparison.Ordinal) && actual.Contains(expected["error: ".Length..], StringComparison.Ordinal)
      : string.Equals(expected, actual, StringComparison.Ordinal);

  /// <summary>A result as an answer: <c>error: </c> and the messages, <c>none</c>, or the labels of the rows.</summary>
  public static string Outcome(IExecutionResult result, bool ordered) {
    var json = _json(result);
    if (json.RootElement.TryGetProperty("errors", out var errors)) {
      return "error: " + string.Join(" | ", errors.EnumerateArray().Select(_errorText));
    }
    return _labels(json, ordered);
  }

  private static bool _hasNextPage(JsonDocument json) =>
    json.RootElement.GetProperty("data").GetProperty("scalarItems").GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean();

  // An error's message, and the exception's when the host includes exception details (extensions.exception.message).
  private static string _errorText(JsonElement error) {
    var message = error.GetProperty("message").GetString();
    return error.TryGetProperty("extensions", out var extensions)
        && extensions.TryGetProperty("exception", out var exception)
        && exception.TryGetProperty("message", out var detail)
      ? $"{message} ({detail.GetString()})"
      : message!;
  }

  private static JsonDocument _json(IExecutionResult result) => JsonDocument.Parse(result.ToJson());

  private static string _labels(JsonDocument json, bool ordered) {
    var labels = new List<string>();
    _collect(json.RootElement, labels);
    if (labels.Count == 0) {
      return "none";
    }
    return string.Join(",", ordered ? labels : labels.Order(StringComparer.Ordinal));
  }

  private static void _collect(JsonElement element, List<string> labels) {
    switch (element.ValueKind) {
      case JsonValueKind.Object:
        foreach (var property in element.EnumerateObject()) {
          if (property.Name == "key" && property.Value.ValueKind == JsonValueKind.String) {
            labels.Add(BaselineSeed.LabelOf(Guid.Parse(property.Value.GetString()!)));
          } else {
            _collect(property.Value, labels);
          }
        }
        break;
      case JsonValueKind.Array:
        foreach (var item in element.EnumerateArray()) {
          _collect(item, labels);
        }
        break;
    }
  }
}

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
/// Every baseline case on both engines (#3166): what each generated lens field answers on Entity Framework Core's LINQ
/// pipeline, as before the SQL engine existed, and on Whizbang's SQL engine, through the turnkey registration against a
/// real PostgreSQL. A case answers the same on both unless it is a recorded fix (<see cref="BaselineCases.IntentionalDifferences"/>),
/// where Entity Framework Core keeps today's answer and the SQL engine gives the correct one. Any other difference fails.
/// </summary>
/// <code-under-test>src/Whizbang.Transports.HotChocolate.Generators/GraphQLLensTypeGenerator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Transports.HotChocolate/QueryEngine/WhizbangSqlProviders.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Querying/PostgresPerspectiveSqlDialect.cs</code-under-test>
[Category("Integration")]
[Category("Postgres")]
[ClassDataSource<EFCoreEngineBaselineHost, SqlEngineBaselineHost>(Shared = [SharedType.PerTestSession, SharedType.PerTestSession])]
public sealed class LensQueryBaselineTests(EFCoreEngineBaselineHost efCore, SqlEngineBaselineHost sql) {
  /// <summary>The baseline cases, one test each.</summary>
  public static IEnumerable<Func<BaselineCase>> Cases() => BaselineCases.All.Select(c => (Func<BaselineCase>)(() => c));

  [Test]
  [MethodDataSource(nameof(Cases))]
  public async Task BothEngines_AnswerTheCase_AndDifferOnlyWhereAFixIsRecordedAsync(BaselineCase @case) {
    var efExpected = BaselineCases.EFCoreAnswer(@case);

    var efActual = await AnswerAsync(efCore, @case);
    var sqlActual = await AnswerAsync(sql, @case);

    await Assert.That(Matches(efExpected, efActual)).IsTrue().Because($"EFCore engine, {@case}: expected {efExpected}, got {efActual}");
    await Assert.That(Matches(@case.Expected, sqlActual)).IsTrue().Because($"WhizbangSql engine, {@case}: expected {@case.Expected}, got {sqlActual}");
  }

  [Test]
  public async Task PagedLens_TheNextPage_ContinuesFromTheCursor_OnBothEnginesAsync() {
    foreach (var host in new BaselineHost[] { efCore, sql }) {
      var first = _json(await host.ExecuteAsync(
        "{ scalarItems(first: 2, order: [{ data: { count: ASC } }]) { nodes { key: id } pageInfo { hasNextPage endCursor } } }"));
      var cursor = first.RootElement.GetProperty("data").GetProperty("scalarItems").GetProperty("pageInfo").GetProperty("endCursor").GetString();

      var second = _json(await host.ExecuteAsync(
        $"{{ scalarItems(first: 2, after: \"{cursor}\", order: [{{ data: {{ count: ASC }} }}]) {{ nodes {{ key: id }} pageInfo {{ hasNextPage }} }} }}"));

      await Assert.That(_labels(first, ordered: true)).IsEqualTo("s1,s2").Because(host.Engine.ToString());
      await Assert.That(_hasNextPage(first)).IsTrue().Because(host.Engine.ToString());
      await Assert.That(_labels(second, ordered: true)).IsEqualTo("s3,s4").Because(host.Engine.ToString());
      await Assert.That(_hasNextPage(second)).IsFalse().Because(host.Engine.ToString());
    }
  }

  /// <summary>
  /// A split model's promoted members, read back into its document, are the same on both engines
  /// (#3166).
  /// </summary>
  [Test]
  public async Task ASplitModelsPromotedMembers_AreTheSameOnBothEnginesAsync() {
    const string QUERY = "{ physicalSplitItems(order: [{ data: { name: ASC } }]) { nodes { data { name sku price stock } } } }";
    var answers = new List<string>();

    foreach (var host in new BaselineHost[] { efCore, sql }) {
      var response = await host.ExecuteAsync(QUERY);
      var json = _json(response).RootElement;
      await Assert.That(json.TryGetProperty("errors", out _)).IsFalse().Because(host.Engine + ": " + json.GetRawText());
      var items = json.GetProperty("data").GetProperty("physicalSplitItems");
      await Assert.That(items.GetProperty("nodes").GetArrayLength()).IsEqualTo(3).Because(host.Engine.ToString());
      var first = items.GetProperty("nodes")[0].GetProperty("data");
      await Assert.That(first.GetProperty("name").GetString()).IsEqualTo("one").Because(host.Engine.ToString());
      await Assert.That(first.GetProperty("sku").GetString()).IsEqualTo("sku-1").Because(host.Engine.ToString());
      await Assert.That(first.GetProperty("stock").GetInt32()).IsEqualTo(5).Because(host.Engine.ToString());
      answers.Add(items.GetRawText());
    }
    await Assert.That(answers[1]).IsEqualTo(answers[0]);
  }

  /// <summary>
  /// A host that replaces the lens query Whizbang registers for a model keeps it running on both engines (#3166): the
  /// orders lens reads through the replacement, and the answer is the same.
  /// </summary>
  [Test]
  public async Task AReplacedModelLensQuery_RunsOnBothEnginesAsync() {
    const string QUERY = "{ orders(where: { data: { status: { eq: \"Open\" } } }) { nodes { data { customerName } } } }";

    foreach (var host in new BaselineHost[] { efCore, sql }) {
      var before = host.OrderLensQueryReads;
      var response = await host.ExecuteAsync(QUERY);
      var names = _json(response).RootElement.GetProperty("data").GetProperty("orders").GetProperty("nodes").EnumerateArray()
        .Select(n => n.GetProperty("data").GetProperty("customerName").GetString()).Order(StringComparer.Ordinal);
      await Assert.That(string.Join(",", names)).IsEqualTo("Ada,Cy").Because(host.Engine.ToString());
      await Assert.That(host.OrderLensQueryReads).IsGreaterThan(before).Because(host.Engine.ToString());
    }
  }

  /// <summary>
  /// A sealed member selected through a lens field comes back as its value on both engines (#3166, #3187), never the
  /// envelope stored in the row.
  /// </summary>
  [Test]
  public async Task AProjectedSealedMember_IsItsValue_OnBothEnginesAsync() {
    const string QUERY = "{ protectedItems(where: { data: { name: { eq: \"one\" } } }) { nodes { data { nickname secret email } } } }";

    foreach (var host in new BaselineHost[] { efCore, sql }) {
      var response = await host.ExecuteAsync(QUERY);
      var row = _json(response).RootElement.GetProperty("data").GetProperty("protectedItems").GetProperty("nodes")[0].GetProperty("data");
      await Assert.That(row.GetProperty("nickname").GetString()).IsEqualTo("ada").Because(host.Engine.ToString());
      await Assert.That(row.GetProperty("secret").GetString()).IsEqualTo("secret-1").Because(host.Engine.ToString());
      await Assert.That(row.GetProperty("email").GetString()).IsEqualTo("ada@example.com").Because(host.Engine.ToString());
    }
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

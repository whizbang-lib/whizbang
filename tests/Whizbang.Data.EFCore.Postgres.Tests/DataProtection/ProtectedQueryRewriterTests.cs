// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;
using System.Linq.Expressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Lenses;
using Whizbang.Data.EFCore.Postgres.Perspectives;
using Whizbang.Data.EFCore.Postgres.QueryTranslation;

namespace Whizbang.Data.EFCore.Postgres.Tests.DataProtection;

/// <summary>
/// Unit tests of the protected query guard and hashed-lookup rewrite (#2918) over expression trees alone, and of the
/// buffered reader an asynchronous lens query materializes from. No database.
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/QueryTranslation/ProtectedQueryRewriter.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/Perspectives/ProtectedReadInterceptor.cs</code-under-test>
[Category("Shard4")]
public class ProtectedQueryRewriterTests {
  private static readonly IQueryable<PerspectiveRow<ProtectedAccountModel>> _rows =
    new List<PerspectiveRow<ProtectedAccountModel>>().AsQueryable();

  private static Expression _rewrite(IQueryable query, ProtectedStorage serviceDefault = ProtectedStorage.Ciphertext) =>
    ProtectedQueryRewriter.Rewrite(query.Expression, serviceDefault);

  private static string _text(Expression expression) => expression.ToString();

  [Test]
  public async Task AnIndexedLookup_EitherWayRound_IsRewrittenToTheStoredHash_AndAValueSideIsLeftForTheClientAsync() {
    var value = "ada@example.com";

    var left = _text(_rewrite(_rows.Where(r => r.Data.Email == value)));
    var right = _text(_rewrite(_rows.Where(r => value != r.Data.Email)));

    await Assert.That(left).Contains("Stored(Convert(r.Data.Email").And.Contains("Hash(\"PersonalData\", \"Contact\"");
    await Assert.That(right).Contains("Stored(Convert(r.Data.Email").And.Contains("!=");
  }

  [Test]
  public async Task AContainsLookup_OverAListAnArrayOrAnEnumerable_IsRewrittenToTheHashesAsync() {
    List<string> list = ["a"];
    string[] array = ["a"];
    IEnumerable<string> sequence = list;

    foreach (var query in new IQueryable[] {
      _rows.Where(r => list.Contains(r.Data.Email!)),
      _rows.Where(r => array.Contains(r.Data.Email!)),
      _rows.Where(r => sequence.Contains(r.Data.Email!)),
    }) {
      await Assert.That(_text(_rewrite(query))).Contains("HashAll(\"PersonalData\", \"Contact\"").And.Contains("Stored(");
    }
  }

  // Each of these is a query the build refuses (WHIZ152): the guard is tested on what the analyzer reports.
#pragma warning disable WHIZ152
  [Test]
  public async Task ALookupAgainstTheRow_ARowsList_OrAStringsOwnContains_IsRefusedAsync() {
    await Assert.That(() => _rewrite(_rows.Where(r => r.Data.Email == r.Data.Nickname))).Throws<ProtectedDataException>();
    await Assert.That(() => _rewrite(_rows.Where(r => new[] { r.Data.Nickname! }.Contains(r.Data.Email!)))).Throws<ProtectedDataException>();
    await Assert.That(() => _rewrite(_rows.Where(r => r.Data.Email!.Contains('@')))).Throws<ProtectedDataException>()
      .WithMessageContaining("==, != and Contains only");
    await Assert.That(() => _rewrite(_rows.Where(r => r.Data.OpenedAt > DateTime.MinValue))).Throws<ProtectedDataException>()
      .WithMessageContaining("filtering would find nothing");
  }
#pragma warning restore WHIZ152

  [Test]
  public async Task AConvertedMember_IsStillRecognized_AndAListOfAPlaintextMemberIsLeftAloneAsync() {
    List<string> list = ["a"];
    var converted = _text(_rewrite(_rows.Where(r => (object?)r.Data.Email == (object)"a")));
    var plaintext = _rows.Where(r => list.Contains(r.Data.Nickname!));

    await Assert.That(converted).Contains("Stored(");
    await Assert.That(_text(_rewrite(plaintext))).IsEqualTo(_text(plaintext.Expression));
#pragma warning disable WHIZ152 // the projected sealed value is compared: what the guard refuses
    await Assert.That(() => _rewrite(_rows.Select(r => (object)r.Data.Score).Distinct())).Throws<ProtectedDataException>();
#pragma warning restore WHIZ152
  }

  [Test]
  public async Task AProjectedSealedMember_IsReadFromItsDocumentOpenedOnTheClient_AndAPlaintextOneAsStoredAsync() {
    var sealedMembers = _text(_rewrite(_rows.Select(r => new { r.Data.Email, r.Data.Score, r.Data.Nickname, r.Data.Region })));

    await Assert.That(sealedMembers).Contains("Convert(Opened(Convert(r.Data, Object)), ProtectedAccountModel).Email")
      .And.Contains("Convert(Opened(Convert(r.Data, Object)), ProtectedAccountModel).Score")
      .And.Contains("Nickname = r.Data.Nickname").And.Contains("Region = r.Data.Region");
  }

  [Test]
  public async Task AMemberConvertingToPlaintext_IsOpenedOnTheClient_AndRefusedForFilterAndSort_UntilItsRowsAreRewrittenAsync() {
    // #3186: Nickname is stored as plaintext now, but its rows may still hold the envelope an earlier storage wrote.
    var conversions = new ProtectedStorageConversions();
    conversions.Replace([(typeof(ProtectedAccountModel), nameof(ProtectedAccountModel.Nickname))]);
    var projected = _rows.Select(r => r.Data.Nickname);

    var opened = _text(ProtectedQueryRewriter.Rewrite(projected.Expression, ProtectedStorage.Ciphertext, conversions));

    await Assert.That(opened).Contains("Convert(Opened(Convert(r.Data, Object)), ProtectedAccountModel).Nickname");
    await Assert.That(() => ProtectedQueryRewriter.Rewrite(
        _rows.Where(r => r.Data.Nickname == "Ada").Expression, ProtectedStorage.Ciphertext, conversions))
      .Throws<ProtectedDataException>();
    await Assert.That(() => ProtectedQueryRewriter.Rewrite(
        _rows.OrderBy(r => r.Data.Nickname).Expression, ProtectedStorage.Ciphertext, conversions))
      .Throws<ProtectedDataException>();

    conversions.Replace([]);

    await Assert.That(_text(ProtectedQueryRewriter.Rewrite(projected.Expression, ProtectedStorage.Ciphertext, conversions)))
      .IsEqualTo(_text(projected.Expression)).Because("once its rows are rewritten the database projects it as stored");
  }

  [Test]
  public async Task AProjectionRewrittenOnce_IsLeftAsItIs_WhenRewrittenAgainAsync() {
    var once = ProtectedQueryRewriter.Rewrite(_rows.Select(r => r.Data.Email).Expression, ProtectedStorage.Ciphertext);

    var twice = ProtectedQueryRewriter.Rewrite(once, ProtectedStorage.Ciphertext);

    await Assert.That(_text(twice)).IsEqualTo(_text(once));
  }

  [Test]
  public async Task ADocumentReachedThroughAnyOtherConversion_IsOpenedTooAsync() {
    var cast = _text(_rewrite(_rows.Select(r => ((ProtectedAccountModel)(object)r.Data).Email)));
    var called = _text(_rewrite(_rows.Select(r => ((ProtectedAccountModel)_same(r.Data)).Email)));

    await Assert.That(cast).Contains("Opened(Convert(Convert(Convert(r.Data, Object), ProtectedAccountModel), Object))");
    await Assert.That(called).Contains("Opened(Convert(Convert(_same(r.Data), ProtectedAccountModel), Object))");
  }

  private static object _same(object document) => document;

  [Test]
  public async Task TheOpenedStandIn_IsTheDocumentItself_OnTheClientAsync() {
    var document = new ProtectedAccountModel { Email = "ada@example.com" };

    await Assert.That(ProtectedQueryRewriter.Opened(document)).IsSameReferenceAs(document);
  }

  [Test]
  public async Task Projections_PlaintextMembers_AndOperatorsThatCompareNothing_PassAsTheyAreAsync() {
    var projected = _rows.Select(r => r.Data.Nickname).Take(3).Skip(1);
    var plaintext = _rows.Where(r => r.Data.Nickname == "Ada").OrderBy(r => r.Data.Region);
#pragma warning disable WHIZ152 // queryable under the plaintext default this test runs the guard with
    var resolvedPlaintext = _rows.Where(r => r.Data.OpenedAt > DateTime.MinValue).OrderBy(r => r.Data.Email);
#pragma warning restore WHIZ152

    await Assert.That(_text(_rewrite(projected))).IsEqualTo(_text(projected.Expression));
    await Assert.That(_text(_rewrite(plaintext))).IsEqualTo(_text(plaintext.Expression));
    await Assert.That(_text(_rewrite(resolvedPlaintext, ProtectedStorage.Plaintext))).IsEqualTo(_text(resolvedPlaintext.Expression))
      .Because("under a plaintext default a member that names no storage is stored plaintext");
  }

  [Test]
  public async Task TheBufferedReader_ServesEveryValueAsTheSourceDid_AndNamesTheKeysOfItsSealedValuesAsync() {
    var subject = Guid.CreateVersion7();
    var sealedValue = $$"""{"Email":{"dek":"{{Guid.CreateVersion7()}}","ver":1,"alg":"A256GCM","nonce":"AA==","ct":"AA==","sub":"{{subject}}","cls":"Health"},"List":[{"dek":"{{Guid.CreateVersion7()}}","ct":"AA=="}]}""";
    using var first = new DataTable();
    first.Columns.Add("text", typeof(string));
    first.Columns.Add("flag", typeof(bool));
    first.Columns.Add("small", typeof(short));
    first.Columns.Add("number", typeof(int));
    first.Columns.Add("big", typeof(long));
    first.Columns.Add("single", typeof(float));
    first.Columns.Add("double", typeof(double));
    first.Columns.Add("money", typeof(decimal));
    first.Columns.Add("id", typeof(Guid));
    first.Columns.Add("when", typeof(DateTime));
    first.Columns.Add("byte", typeof(byte));
    first.Columns.Add("char", typeof(char));
    first.Columns.Add("bytes", typeof(byte[]));
    first.Columns.Add("nothing", typeof(string));
    var id = Guid.CreateVersion7();
    var when = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
    first.Rows.Add(sealedValue, true, (short)2, 3, 4L, 5f, 6d, 7m, id, when, (byte)8, 'c', new byte[] { 1, 2, 3 }, DBNull.Value);
    first.Rows.Add("plain", false, (short)0, 0, 0L, 0f, 0d, 0m, Guid.Empty, when, (byte)0, 'd', Array.Empty<byte>(), DBNull.Value);
    using var second = new DataTable();
    second.Columns.Add("only", typeof(string));
    await using var source = new DataTableReader([first, second]);

    await using var reader = await BufferedDataReader.ReadAsync(source, CancellationToken.None);

    await Assert.That(reader.KeyReferences()).IsEquivalentTo([new SubjectKeyRef(subject, "Health")]);
    await Assert.That(reader.HasRows).IsTrue();
    await Assert.That(reader.FieldCount).IsEqualTo(14);
    await Assert.That(reader.Depth).IsEqualTo(0);
    await Assert.That(reader.RecordsAffected).IsEqualTo(source.RecordsAffected);
    await Assert.That(await reader.ReadAsync()).IsTrue();
    await Assert.That(reader.GetName(1)).IsEqualTo("flag");
    await Assert.That(reader.GetOrdinal("number")).IsEqualTo(3);
    await Assert.That(reader.GetFieldType(3)).IsEqualTo(typeof(int));
    await Assert.That(reader.GetDataTypeName(3)).IsNotNull();
    await Assert.That(reader.GetString(0)).IsEqualTo(sealedValue);
    await Assert.That(reader[0]).IsEqualTo(sealedValue);
    await Assert.That((bool)reader["flag"]).IsTrue();
    await Assert.That(reader.GetBoolean(1)).IsTrue();
    await Assert.That(reader.GetInt16(2)).IsEqualTo((short)2);
    await Assert.That(reader.GetInt32(3)).IsEqualTo(3);
    await Assert.That(reader.GetInt64(4)).IsEqualTo(4L);
    await Assert.That(reader.GetFloat(5)).IsEqualTo(5f);
    await Assert.That(reader.GetDouble(6)).IsEqualTo(6d);
    await Assert.That(reader.GetDecimal(7)).IsEqualTo(7m);
    await Assert.That(reader.GetGuid(8)).IsEqualTo(id);
    await Assert.That(reader.GetDateTime(9)).IsEqualTo(when);
    await Assert.That(reader.GetByte(10)).IsEqualTo((byte)8);
    await Assert.That(reader.GetChar(11)).IsEqualTo('c');
    await Assert.That(reader.GetBytes(12, 0, null, 0, 0)).IsEqualTo(3L);
    var bytes = new byte[3];
    await Assert.That(reader.GetBytes(12, 1, bytes, 0, 3)).IsEqualTo(2L);
    await Assert.That(reader.GetChars(0, 0, null, 0, 0)).IsEqualTo((long)sealedValue.Length);
    var chars = new char[2];
    await Assert.That(reader.GetChars(0, 0, chars, 0, 2)).IsEqualTo(2L);
    await Assert.That(new string(chars)).IsEqualTo(sealedValue[..2]);
    await Assert.That(reader.IsDBNull(13)).IsTrue();
    await Assert.That(reader.IsDBNull(0)).IsFalse();
    await Assert.That(reader.GetFieldValue<int>(3)).IsEqualTo(3);
    await using (var stream = reader.GetStream(0)) {
      await Assert.That(await new StreamReader(stream).ReadToEndAsync()).IsEqualTo(sealedValue);
    }
    using (var text = reader.GetTextReader(0)) {
      await Assert.That(await text.ReadToEndAsync()).IsEqualTo(sealedValue);
    }
    var values = new object[20];
    await Assert.That(reader.GetValues(values)).IsEqualTo(14);
    await Assert.That(await reader.ReadAsync()).IsTrue();
    await Assert.That(await reader.ReadAsync()).IsFalse();
    await Assert.That(await reader.NextResultAsync()).IsTrue();
    await Assert.That(reader.HasRows).IsFalse();
    await Assert.That(reader.GetEnumerator()).IsNotNull();
    await Assert.That(await reader.NextResultAsync()).IsFalse();
    await Assert.That(reader.IsClosed).IsFalse();
    await reader.CloseAsync();
    await Assert.That(reader.IsClosed).IsTrue();
  }
}

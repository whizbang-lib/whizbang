// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections;
using System.Collections.Concurrent;
using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Lenses;

namespace Whizbang.Data.EFCore.Postgres.Perspectives;

/// <summary>
/// Resolves, before Entity Framework materializes them, the keys the sealed members of the rows an asynchronous query read
/// name (#2918): it reads the rows of a query over a protected perspective model into memory, collects the key each sealed
/// value names, fetches the missing ones from the key store in one asynchronous call, and hands Entity Framework the rows.
/// The document readers then find every key cached, so an asynchronous lens query never holds a thread waiting for the key
/// store.
/// </summary>
/// <remarks>
/// A synchronous query cannot await, so its rows are not buffered: a sealed member whose key is not cached waits for the key
/// store on the reading thread, bounded by <c>Whizbang:DataProtection:KeyFetchTimeout</c>. Prefer the asynchronous query
/// methods for a lens over a protected model.
/// </remarks>
/// <docs>fundamentals/security/subject-data-protection#reading-protected-projections</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DataProtection/ProtectedQueryRewriterTests.cs</tests>
public sealed class ProtectedReadInterceptor : DbCommandInterceptor {
  /// <summary>The single instance every Whizbang context uses.</summary>
  public static ProtectedReadInterceptor Instance { get; } = new();

  private static readonly ConditionalWeakTable<IModel, string[]> _protectedTables = [];

  private ProtectedReadInterceptor() {
  }

  /// <inheritdoc/>
  public override async ValueTask<DbDataReader> ReaderExecutedAsync(
      DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentNullException.ThrowIfNull(eventData);
    ArgumentNullException.ThrowIfNull(result);
    if (ProtectedDocuments.Current is not { } leases || eventData.Context is not { } context || !_readsAProtectedModel(context, command.CommandText)) {
      return result;
    }
    var buffered = await BufferedDataReader.ReadAsync(result, cancellationToken).ConfigureAwait(false);
    await leases.PrefetchStoredKeysAsync(buffered.KeyReferences(), cancellationToken).ConfigureAwait(false);
    return buffered;
  }

  // Whether the statement reads the table, or the view a row with a shared vector field is mapped to, of a perspective
  // model with protected members.
  private static bool _readsAProtectedModel(DbContext context, string commandText) {
    var tables = _protectedTables.GetValue(context.Model, static model => [..
      model.GetEntityTypes()
        .Where(static e => e.FindComplexProperty(nameof(PerspectiveRow<>.Data)) is { } data && ProtectedTypes.IsDocument(data.ClrType))
        .SelectMany(static e => new[] { PerspectiveRowTables.TableOf(e), e.GetViewName() })
        .OfType<string>()]);
    return Array.Exists(tables, table => commandText.Contains(table, StringComparison.Ordinal));
  }
}

/// <summary>The result sets of a query, read into memory, and the subject keys their sealed values name.</summary>
internal sealed class BufferedDataReader : DbDataReader {
  private readonly List<ResultSet> _sets;
  private int _set;
  private int _row = -1;
  private bool _closed;

  private sealed record ResultSet(string[] Names, FieldType[] Types, string[] DataTypeNames, List<object[]> Rows);

  // A column's type as the source reader reported it, with the annotation its GetFieldType carries.
  private sealed class FieldType(
      [System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(COLUMN_MEMBERS)] Type type) {
    [System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(COLUMN_MEMBERS)]
    public Type Type { get; } = type;
  }

  private const System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes COLUMN_MEMBERS =
    System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicFields | System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicProperties;

  private BufferedDataReader(List<ResultSet> sets, int recordsAffected) {
    _sets = sets;
    RecordsAffected = recordsAffected;
  }

  /// <summary>Reads every result set of <paramref name="reader"/> and disposes it.</summary>
  public static async Task<BufferedDataReader> ReadAsync(DbDataReader reader, CancellationToken cancellationToken) {
    List<ResultSet> sets = [];
    await using (reader.ConfigureAwait(false)) {
      do {
        var names = new string[reader.FieldCount];
        var types = new FieldType[reader.FieldCount];
        var dataTypes = new string[reader.FieldCount];
        for (var i = 0; i < reader.FieldCount; i++) {
          names[i] = reader.GetName(i);
          types[i] = new FieldType(reader.GetFieldType(i));
          dataTypes[i] = reader.GetDataTypeName(i);
        }
        List<object[]> rows = [];
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
          var values = new object[reader.FieldCount];
          reader.GetValues(values);
          rows.Add(values);
        }
        sets.Add(new ResultSet(names, types, dataTypes, rows));
      } while (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false));
      return new BufferedDataReader(sets, reader.RecordsAffected);
    }
  }

  /// <summary>The key every sealed document value the rows hold names.</summary>
  public IReadOnlyCollection<SubjectKeyRef> KeyReferences() {
    HashSet<SubjectKeyRef> refs = [];
    foreach (var text in _sets.SelectMany(static s => s.Rows).SelectMany(static r => r).OfType<string>()) {
      if (!text.Contains("\"ct\"", StringComparison.Ordinal)) {
        continue;
      }
      using var document = JsonDocument.Parse(text);
      ProtectedDocuments.CollectKeyReferences(document.RootElement, refs);
    }
    return refs;
  }

  private ResultSet _current => _sets[_set];

  private object _value(int ordinal) => _current.Rows[_row][ordinal];

  /// <inheritdoc/>
  public override int Depth => 0;

  /// <inheritdoc/>
  public override int FieldCount => _current.Names.Length;

  /// <inheritdoc/>
  public override bool HasRows => _current.Rows.Count > 0;

  /// <inheritdoc/>
  public override bool IsClosed => _closed;

  /// <inheritdoc/>
  public override int RecordsAffected { get; }

  /// <inheritdoc/>
  public override object this[int ordinal] => GetValue(ordinal);

  /// <inheritdoc/>
  public override object this[string name] => GetValue(GetOrdinal(name));

  /// <inheritdoc/>
  public override bool Read() => ++_row < _current.Rows.Count;

  /// <inheritdoc/>
  public override bool NextResult() {
    _row = -1;
    return ++_set < _sets.Count;
  }

  /// <inheritdoc/>
  public override void Close() => _closed = true;

  /// <inheritdoc/>
  public override string GetName(int ordinal) => _current.Names[ordinal];

  /// <inheritdoc/>
  public override int GetOrdinal(string name) => Array.IndexOf(_current.Names, name);

  /// <inheritdoc/>
  [return: System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(COLUMN_MEMBERS)]
  public override Type GetFieldType(int ordinal) => _current.Types[ordinal].Type;

  /// <inheritdoc/>
  public override string GetDataTypeName(int ordinal) => _current.DataTypeNames[ordinal];

  /// <inheritdoc/>
  public override object GetValue(int ordinal) => _value(ordinal);

  /// <inheritdoc/>
  public override int GetValues(object[] values) {
    ArgumentNullException.ThrowIfNull(values);
    var count = Math.Min(values.Length, FieldCount);
    Array.Copy(_current.Rows[_row], values, count);
    return count;
  }

  /// <inheritdoc/>
  public override bool IsDBNull(int ordinal) => _value(ordinal) is DBNull;

  /// <inheritdoc/>
  public override T GetFieldValue<T>(int ordinal) {
    var value = _value(ordinal);
    if (value is string text && typeof(T) == typeof(Stream)) {
      return (T)(object)new MemoryStream(Encoding.UTF8.GetBytes(text), writable: false);
    }
    if (value is string reader && typeof(T) == typeof(TextReader)) {
      return (T)(object)new StringReader(reader);
    }
    return (T)value;
  }

  /// <inheritdoc/>
  public override Stream GetStream(int ordinal) => GetFieldValue<Stream>(ordinal);

  /// <inheritdoc/>
  public override TextReader GetTextReader(int ordinal) => GetFieldValue<TextReader>(ordinal);

  /// <inheritdoc/>
  public override bool GetBoolean(int ordinal) => (bool)_value(ordinal);

  /// <inheritdoc/>
  public override byte GetByte(int ordinal) => (byte)_value(ordinal);

  /// <inheritdoc/>
  public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) {
    var bytes = (byte[])_value(ordinal);
    if (buffer is null) {
      return bytes.Length;
    }
    var count = (int)Math.Min(length, bytes.Length - dataOffset);
    Array.Copy(bytes, dataOffset, buffer, bufferOffset, count);
    return count;
  }

  /// <inheritdoc/>
  public override char GetChar(int ordinal) => (char)_value(ordinal);

  /// <inheritdoc/>
  public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) {
    var chars = ((string)_value(ordinal)).ToCharArray();
    if (buffer is null) {
      return chars.Length;
    }
    var count = (int)Math.Min(length, chars.Length - dataOffset);
    Array.Copy(chars, dataOffset, buffer, bufferOffset, count);
    return count;
  }

  /// <inheritdoc/>
  public override DateTime GetDateTime(int ordinal) => (DateTime)_value(ordinal);

  /// <inheritdoc/>
  public override decimal GetDecimal(int ordinal) => (decimal)_value(ordinal);

  /// <inheritdoc/>
  public override double GetDouble(int ordinal) => (double)_value(ordinal);

  /// <inheritdoc/>
  public override float GetFloat(int ordinal) => (float)_value(ordinal);

  /// <inheritdoc/>
  public override Guid GetGuid(int ordinal) => (Guid)_value(ordinal);

  /// <inheritdoc/>
  public override short GetInt16(int ordinal) => (short)_value(ordinal);

  /// <inheritdoc/>
  public override int GetInt32(int ordinal) => (int)_value(ordinal);

  /// <inheritdoc/>
  public override long GetInt64(int ordinal) => (long)_value(ordinal);

  /// <inheritdoc/>
  public override string GetString(int ordinal) => (string)_value(ordinal);

  /// <inheritdoc/>
  public override IEnumerator GetEnumerator() => new DbEnumerator(this);
}

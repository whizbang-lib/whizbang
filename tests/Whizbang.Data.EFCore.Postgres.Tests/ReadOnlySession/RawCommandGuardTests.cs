// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.ReadOnlySession;

/// <summary>
/// #3019 gravity: every statement the Postgres drivers send goes through <c>WhizbangNpgsqlCommand</c>, so it is
/// attributed and a pooled session another client left read-only is healed. A statement sent any other way (a command
/// Npgsql constructs or a connection or data source creates, a batch, a reader read through Npgsql's own non-virtual
/// method, which skips the heal, or a copy) would skip both. The drivers compile against a banned-symbol list that refuses
/// those calls; this reads the compiled drivers, and the schema extensions the generator writes into a consumer, call by
/// call, so a call the list cannot see (generated code, a list entry removed) fails here.
/// </summary>
/// <docs>fundamentals/workers/transient-database-failures#a-read-only-session</docs>
[Category("Shard1")]
public class RawCommandGuardTests {
  /// <summary>Each banned member, as declaring type and member name.</summary>
  private static readonly (string Type, string Member)[] _banned = [
    ("Npgsql.NpgsqlCommand", ".ctor"),
    ("Npgsql.NpgsqlCommand", "ExecuteReader"),
    ("Npgsql.NpgsqlCommand", "ExecuteReaderAsync"),
    ("Npgsql.NpgsqlConnection", "CreateCommand"),
    ("Npgsql.NpgsqlConnection", "CreateBatch"),
    ("Npgsql.NpgsqlConnection", "BeginBinaryImport"),
    ("Npgsql.NpgsqlConnection", "BeginBinaryImportAsync"),
    ("Npgsql.NpgsqlConnection", "BeginTextImport"),
    ("Npgsql.NpgsqlConnection", "BeginTextImportAsync"),
    ("Npgsql.NpgsqlConnection", "BeginRawBinaryCopy"),
    ("Npgsql.NpgsqlConnection", "BeginRawBinaryCopyAsync"),
    ("Npgsql.NpgsqlDataSource", "CreateCommand"),
    ("Npgsql.NpgsqlDataSource", "CreateBatch"),
    ("Npgsql.NpgsqlBatch", ".ctor"),
    ("System.Data.Common.DbConnection", "CreateCommand"),
    ("System.Data.Common.DbDataSource", "CreateCommand"),
    ("System.Data.IDbConnection", "CreateCommand"),
  ];

  /// <summary>
  /// The types allowed a banned call, each for its reason: the command itself (it is an Npgsql command), the heal (its
  /// retry is a batch, or a command of its own, on the session it heals), and the copy loader, whose failed copy falls
  /// back to statements that heal.
  /// </summary>
  public static readonly string[] Allowed = [
    "Whizbang.Data.Postgres.WhizbangNpgsqlCommand",
    "Whizbang.Data.Postgres.ReadOnlySessionHeal",
    "Whizbang.Data.Postgres.Perspectives.PostgresPerspectiveCopyLoader",
  ];

  [Test]
  public async Task TheDrivers_SendNoStatementAroundTheFrameworksCommandAsync() {
    List<string> offenders = [];
    foreach (var assembly in new[] {
        typeof(WhizbangCommand).Assembly,
        typeof(Whizbang.Data.Dapper.Postgres.PostgresConnectionFactory).Assembly,
        typeof(Whizbang.Data.EFCore.Postgres.Functions.WhizbangDbContextOptionsExtensions).Assembly,
      }) {
      offenders.AddRange(Scan(assembly.Location, static type => !Allowed.Any(a => type == a || type.StartsWith(a + "/", StringComparison.Ordinal))));
    }

    await Assert.That(offenders).IsEmpty()
      .Because("a statement sent around WhizbangNpgsqlCommand is neither attributed nor healed (#3019): " + string.Join("; ", offenders));
  }

  [Test]
  public async Task TheGeneratedSchemaExtensions_SendNoStatementAroundTheFrameworksCommandAsync() {
    var location = typeof(RawCommandGuardTests).Assembly.Location;
    var generated = Scan(location, static _ => true, static type => type.Contains(".Generated.", StringComparison.Ordinal)
      && type.Contains("SchemaExtensions", StringComparison.Ordinal));
    var extensions = Types(location).Count(t => t.Contains(".Generated.", StringComparison.Ordinal) && t.EndsWith("SchemaExtensions", StringComparison.Ordinal));

    await Assert.That(extensions).IsGreaterThan(0).Because("the scan must see the generator's schema extensions, or it proves nothing");
    await Assert.That(generated).IsEmpty()
      .Because("the schema extensions run every startup step, on the consumer's pooled connection: " + string.Join("; ", generated));
  }

  /// <summary>The scan finds a banned call where one is, so an empty answer means none is there.</summary>
  [Test]
  public async Task TheScan_FindsARawCommandAsync() {
    var found = Scan(typeof(RawCommandGuardTests).Assembly.Location, static _ => true,
      static type => type.EndsWith("RawCommandGuardTests/Specimen", StringComparison.Ordinal));

    await Assert.That(found.Count).IsEqualTo(4).Because("the specimen constructs two commands, creates one, and reads one: " + string.Join("; ", found));
  }

  [Test]
  public async Task TheBannedSymbols_RefuseEveryRawRoute_InTheDriversAsync() {
    var root = _repoRoot();
    var banned = (await File.ReadAllLinesAsync(Path.Combine(root, "BannedSymbols.Npgsql.txt")))
      .Select(l => l.Split(';')[0].Trim()).ToHashSet(StringComparer.Ordinal);
    foreach (var symbol in new[] {
        "M:Npgsql.NpgsqlCommand.#ctor",
        "M:Npgsql.NpgsqlCommand.#ctor(System.String)",
        "M:Npgsql.NpgsqlCommand.#ctor(System.String,Npgsql.NpgsqlConnection)",
        "M:Npgsql.NpgsqlCommand.#ctor(System.String,Npgsql.NpgsqlConnection,Npgsql.NpgsqlTransaction)",
        "M:Npgsql.NpgsqlCommand.ExecuteReader(System.Data.CommandBehavior)",
        "M:Npgsql.NpgsqlCommand.ExecuteReaderAsync(System.Threading.CancellationToken)",
        "M:Npgsql.NpgsqlCommand.ExecuteReaderAsync(System.Data.CommandBehavior,System.Threading.CancellationToken)",
        "M:Npgsql.NpgsqlConnection.CreateCommand",
        "M:Npgsql.NpgsqlConnection.CreateBatch",
        "M:Npgsql.NpgsqlDataSource.CreateCommand(System.String)",
        "M:Npgsql.NpgsqlDataSource.CreateBatch",
        "M:Npgsql.NpgsqlBatch.#ctor(Npgsql.NpgsqlConnection,Npgsql.NpgsqlTransaction)",
        "M:System.Data.Common.DbConnection.CreateCommand",
        "M:System.Data.Common.DbDataSource.CreateCommand(System.String)",
        "M:System.Data.IDbConnection.CreateCommand",
        "M:Npgsql.NpgsqlConnection.BeginBinaryImportAsync(System.String,System.Threading.CancellationToken)",
      }) {
      await Assert.That(banned).Contains(symbol);
    }
    foreach (var project in new[] { "Whizbang.Data.Postgres", "Whizbang.Data.Dapper.Postgres", "Whizbang.Data.EFCore.Postgres" }) {
      var csproj = await File.ReadAllTextAsync(Path.Combine(root, "src", project, project + ".csproj"));
      await Assert.That(csproj).Contains("BannedSymbols.Npgsql.txt").Because(project + " compiles against the list");
    }
  }

  /// <summary>Every banned call in <paramref name="path"/>'s method bodies, as <c>type::method -> member</c>.</summary>
  /// <param name="path">The assembly to read.</param>
  /// <param name="reported">Whether a call in this type (its full name, nested types after a slash) is reported.</param>
  /// <param name="scanned">Which types to read at all; every type when not given.</param>
  /// <returns>The offending calls.</returns>
  public static List<string> Scan(string path, Func<string, bool> reported, Func<string, bool>? scanned = null) {
    using var stream = File.OpenRead(path);
    using var pe = new PEReader(stream);
    var md = pe.GetMetadataReader();
    List<string> found = [];
    foreach (var typeHandle in md.TypeDefinitions) {
      var typeName = _typeDefName(md, typeHandle);
      if ((scanned is not null && !scanned(typeName)) || !reported(typeName)) {
        continue;
      }
      foreach (var methodHandle in md.GetTypeDefinition(typeHandle).GetMethods()) {
        var method = md.GetMethodDefinition(methodHandle);
        if (method.RelativeVirtualAddress == 0) {
          continue;
        }
        var il = pe.GetMethodBody(method.RelativeVirtualAddress).GetILReader();
        while (il.RemainingBytes > 0) {
          var opCode = _readOpCode(ref il);
          if (opCode.OperandType == OperandType.InlineMethod) {
            var token = il.ReadInt32();
            if (_bannedTarget(md, MetadataTokens.EntityHandle(token)) is { } target) {
              found.Add($"{typeName}::{md.GetString(method.Name)} -> {target}");
            }
          } else {
            _skipOperand(ref il, opCode.OperandType);
          }
        }
      }
    }
    return found;
  }

  /// <summary>Every type defined in <paramref name="path"/>, by full name.</summary>
  /// <param name="path">The assembly to read.</param>
  /// <returns>The names.</returns>
  public static List<string> Types(string path) {
    using var stream = File.OpenRead(path);
    using var pe = new PEReader(stream);
    var md = pe.GetMetadataReader();
    return [.. md.TypeDefinitions.Select(t => _typeDefName(md, t))];
  }

  private static string? _bannedTarget(MetadataReader md, EntityHandle handle) {
    if (handle.Kind == HandleKind.MethodSpecification) {
      handle = md.GetMethodSpecification((MethodSpecificationHandle)handle).Method;
    }
    if (handle.Kind != HandleKind.MemberReference) {
      return null;   // a method this assembly defines is never one of Npgsql's or the BCL's
    }
    var reference = md.GetMemberReference((MemberReferenceHandle)handle);
    var name = md.GetString(reference.Name);
    var parent = reference.Parent.Kind switch {
      HandleKind.TypeReference => _typeRefName(md, (TypeReferenceHandle)reference.Parent),
      _ => null,
    };
    return parent is not null && _banned.Any(b => b.Type == parent && b.Member == name) ? $"{parent}.{name}" : null;
  }

  private static string _typeRefName(MetadataReader md, TypeReferenceHandle handle) {
    var type = md.GetTypeReference(handle);
    var ns = md.GetString(type.Namespace);
    return ns.Length == 0 ? md.GetString(type.Name) : ns + "." + md.GetString(type.Name);
  }

  private static string _typeDefName(MetadataReader md, TypeDefinitionHandle handle) {
    var type = md.GetTypeDefinition(handle);
    var name = md.GetString(type.Name);
    var declaring = type.GetDeclaringType();
    if (!declaring.IsNil) {
      return _typeDefName(md, declaring) + "/" + name;
    }
    var ns = md.GetString(type.Namespace);
    return ns.Length == 0 ? name : ns + "." + name;
  }

  private static readonly Dictionary<short, OpCode> _opCodes = typeof(OpCodes)
    .GetFields(BindingFlags.Public | BindingFlags.Static)
    .Select(f => (OpCode)f.GetValue(null)!)
    .ToDictionary(o => o.Value);

  private static OpCode _readOpCode(ref BlobReader il) {
    var first = il.ReadByte();
    return first == 0xFE ? _opCodes[unchecked((short)(0xFE00 | il.ReadByte()))] : _opCodes[first];
  }

  private static void _skipOperand(ref BlobReader il, OperandType operand) {
    switch (operand) {
      case OperandType.InlineNone:
        break;
      case OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar:
        il.Offset++;
        break;
      case OperandType.InlineVar:
        il.Offset += 2;
        break;
      case OperandType.InlineI8 or OperandType.InlineR:
        il.Offset += 8;
        break;
      case OperandType.InlineSwitch:
        // The count is read before the offset is: a compound assignment would add the targets to the offset it read first.
        var targets = il.ReadInt32();
        il.Offset += 4 * targets;
        break;
      default:
        il.Offset += 4;
        break;
    }
  }

  private static string _repoRoot() {
    var dir = AppContext.BaseDirectory;
    while (dir is not null && !Directory.Exists(Path.Combine(dir, "src", "Whizbang.Data.Postgres"))) {
      dir = Path.GetDirectoryName(dir);
    }
    return dir ?? throw new InvalidOperationException("Could not locate the repository root from " + AppContext.BaseDirectory);
  }

  /// <summary>Four raw calls, for the scan to find; never run.</summary>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S1144", Justification = "Read by the scan, never called.")]
  internal static class Specimen {
#pragma warning disable CA2000, CA1849
    internal static object Raw(NpgsqlConnection connection) =>
      (new NpgsqlCommand("SELECT 1", connection), connection.CreateCommand(), new NpgsqlCommand().ExecuteReaderAsync());
#pragma warning restore CA2000, CA1849
  }
}

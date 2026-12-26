// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.EFCore.Postgres.QueryTranslation;

namespace Whizbang.Data.EFCore.Postgres.Tests.QueryTranslation;

/// <summary>
/// #3317: every jsonb containment test the library builds, <c>column @&gt; document</c>, is built through the Npgsql
/// provider's public <c>NpgsqlSqlExpressionFactory.Contains</c>, on both EF Core lines, rather than through the provider's
/// internal arbitrary-operator expression. Read from the compiled library, call by call, so a containment test built the
/// old way anywhere (a new rewrite, a merge) fails here rather than in a provider upgrade.
/// </summary>
/// <remarks>
/// The internal expression is still constructed for the operators the public factory cannot build on both lines, and
/// those are listed here by the method that builds each, so the list cannot grow unnoticed: <c>@&gt; ANY</c> (the
/// provider's ANY expression knows only equality and pattern matching), <c>||</c> (Npgsql 10 has no public form) and
/// <c>-&gt;&gt;</c> over the event store's scope (not containment; see <c>StoredScopeMember.EmitText</c>).
/// </remarks>
/// <docs>fundamentals/perspectives/jsonb-containment#provider-versions</docs>
[Category("Shard1")]
public class ContainmentOperatorConstructionTests {
  private const string INTERNAL_OPERATOR = "Npgsql.EntityFrameworkCore.PostgreSQL.Query.Expressions.Internal.PgUnknownBinaryExpression";
  private const string PUBLIC_FACTORY = "Npgsql.EntityFrameworkCore.PostgreSQL.Query.NpgsqlSqlExpressionFactory";
  private const string NS = "Whizbang.Data.EFCore.Postgres.QueryTranslation.";

  private static readonly string _library = typeof(JsonbContainment).Assembly.Location;

  /// <summary>No method of the library builds <c>@&gt;</c> through the internal arbitrary-operator expression.</summary>
  [Test]
  public async Task NoMethod_BuildsTheContainmentOperatorThroughTheInternalExpressionAsync() {
    var offenders = Scan(_library)
      .Where(m => m.BuildsInternalOperator && m.Strings.Contains("@>"))
      .Select(m => m.Name)
      .ToList();

    await Assert.That(offenders).IsEmpty()
      .Because("containment is built by NpgsqlSqlExpressionFactory.Contains, the provider's public API (#3317): "
        + string.Join("; ", offenders));
  }

  /// <summary>The internal expression is built only where the public factory cannot build the operator.</summary>
  [Test]
  public async Task TheInternalExpression_IsBuiltOnlyForTheOperatorsThePublicFactoryCannotBuildAsync() {
    var builders = Scan(_library).Where(m => m.BuildsInternalOperator).Select(m => m.Name).Order(StringComparer.Ordinal).ToList();

    await Assert.That(builders).IsEquivalentTo(new[] {
      NS + "ConvertedScopeMembers::_member",
      NS + "JsonbContainment::_containsAny",
      NS + "JsonbDocument::EmitMerge",
      NS + "StoredScopeMember::EmitText",
    }).Because(string.Join("; ", builders));
  }

  /// <summary>
  /// Every containment builder reaches the public factory, so the empty answer above is not a scan that saw nothing:
  /// the member's builder, the equality rewrite's builder, and the converted scope's builder (#3297, dotnet/efcore#40026).
  /// </summary>
  [Test]
  public async Task EveryContainmentBuilder_CallsThePublicFactoryAsync() {
    var callers = Scan(_library).Where(m => m.CallsPublicContains).Select(m => m.Name).ToList();

    await Assert.That(callers).Contains(NS + "JsonbContainment::_contains").Because(string.Join("; ", callers));
    await Assert.That(callers).Contains(NS + "Containment.JsonbContainmentSql::TryBuild").Because(string.Join("; ", callers));
    await Assert.That(callers).Contains(NS + "JsonbContainment::ConvertedScopeContainment").Because(string.Join("; ", callers));
    await Assert.That(callers).Contains(NS + "ConvertedScopeMembers::_containsExtension").Because(string.Join("; ", callers));
    await Assert.That(callers).Contains(NS + "ConvertedScopeMembers::EmitHasAllowedPrincipal").Because(string.Join("; ", callers));
  }

  /// <summary>What one method body does that these tests ask about.</summary>
  /// <param name="Name">The method, as <c>type::method</c>, nested types after a slash.</param>
  /// <param name="BuildsInternalOperator">Whether it constructs the provider's internal arbitrary-operator expression.</param>
  /// <param name="CallsPublicContains">Whether it calls the provider's public containment factory.</param>
  /// <param name="Strings">The string literals it loads.</param>
  public sealed record MethodFacts(string Name, bool BuildsInternalOperator, bool CallsPublicContains, HashSet<string> Strings);

  /// <summary>The facts of every method body in an assembly.</summary>
  /// <param name="path">The assembly to read.</param>
  /// <returns>One entry per method with a body.</returns>
  public static List<MethodFacts> Scan(string path) {
    using var stream = File.OpenRead(path);
    using var pe = new PEReader(stream);
    var md = pe.GetMetadataReader();
    List<MethodFacts> facts = [];
    foreach (var typeHandle in md.TypeDefinitions) {
      var typeName = _typeDefName(md, typeHandle);
      foreach (var methodHandle in md.GetTypeDefinition(typeHandle).GetMethods()) {
        var method = md.GetMethodDefinition(methodHandle);
        if (method.RelativeVirtualAddress == 0) {
          continue;
        }

        var (builds, calls, strings) = (false, false, new HashSet<string>(StringComparer.Ordinal));
        var il = pe.GetMethodBody(method.RelativeVirtualAddress).GetILReader();
        while (il.RemainingBytes > 0) {
          var opCode = _readOpCode(ref il);
          if (opCode.OperandType == OperandType.InlineString) {
            strings.Add(md.GetUserString((UserStringHandle)MetadataTokens.Handle(il.ReadInt32())));
          } else if (opCode.OperandType == OperandType.InlineMethod) {
            var target = _target(md, MetadataTokens.EntityHandle(il.ReadInt32()));
            builds |= target == (INTERNAL_OPERATOR, ".ctor");
            calls |= target == (PUBLIC_FACTORY, "Contains");
          } else {
            _skipOperand(ref il, opCode.OperandType);
          }
        }

        facts.Add(new MethodFacts($"{typeName}::{md.GetString(method.Name)}", builds, calls, strings));
      }
    }

    return facts;
  }

  private static (string? Type, string Member) _target(MetadataReader md, EntityHandle handle) {
    if (handle.Kind == HandleKind.MethodSpecification) {
      handle = md.GetMethodSpecification((MethodSpecificationHandle)handle).Method;
    }

    if (handle.Kind != HandleKind.MemberReference) {
      return (null, string.Empty);   // a method this assembly defines is never the provider's
    }

    var reference = md.GetMemberReference((MemberReferenceHandle)handle);
    var parent = reference.Parent.Kind == HandleKind.TypeReference ? _typeRefName(md, (TypeReferenceHandle)reference.Parent) : null;
    return (parent, md.GetString(reference.Name));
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
}

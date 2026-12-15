// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.EFCore.Postgres.QueryTranslation.Containment;

namespace Whizbang.Data.EFCore.Postgres.Tests.QueryTranslation;

/// <summary>
/// EF Core's <c>ReplaceService&lt;TService, TImplementation&gt;</c> carries no trimming annotation, so a trimmed
/// or native AOT build drops <c>TImplementation</c>'s constructors and EF's service provider fails with
/// "A suitable constructor for type '...ContainmentPostprocessorFactory' could not be located". Every method in
/// this assembly that calls it therefore declares a <see cref="DynamicDependencyAttribute"/> keeping the
/// replacement's public constructors. The test reads each method's IL for the call, so a replacement added later
/// without the attribute fails here.
/// </summary>
[Category("Shard5")]
public class ReplaceServiceTrimRootsTests {
  [SuppressMessage("Sonar", "S3011:Reflection should not be used to increase accessibility of classes, methods, or fields", Justification = "Reads method bodies across the assembly to enforce a structural rule; nothing is invoked or assigned.")]
  private const BindingFlags _everyDeclaredMember =
    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

  [Test]
  public async Task ReplaceServiceCallers_EveryReplacement_KeepsItsConstructorsForTheTrimmerAsync() {
    var callers = _replaceServiceCalls(typeof(ContainmentPostprocessorFactory).Assembly).ToList();

    // The sites known when this was written; a smaller count means the scan stopped seeing them.
    await Assert.That(callers.Count).IsGreaterThanOrEqualTo(6);
    var missing = callers
      .Where(call => !call.Caller.GetCustomAttributes<DynamicDependencyAttribute>().Any(dependency =>
        dependency.Type == call.Implementation
        && dependency.MemberTypes.HasFlag(DynamicallyAccessedMemberTypes.PublicConstructors)))
      .Select(call => $"{call.Caller.DeclaringType!.Name}.{call.Caller.Name} -> {call.Implementation.Name}")
      .ToList();
    await Assert.That(missing).IsEmpty();
  }

  private static IEnumerable<(MethodBase Caller, Type Implementation)> _replaceServiceCalls(Assembly assembly) {
    foreach (var type in assembly.GetTypes()) {
      foreach (var method in type.GetMethods(_everyDeclaredMember).Cast<MethodBase>()
                 .Concat(type.GetConstructors(_everyDeclaredMember))) {
        foreach (var implementation in _replacementsCalledBy(method)) {
          yield return (method, implementation);
        }
      }
    }
  }

  /// <summary>
  /// The <c>TImplementation</c> of each <c>ReplaceService</c> call in <paramref name="method"/>'s IL. A call or
  /// callvirt opcode (0x28, 0x6F) is followed by a four-byte method token; operand bytes that happen to match
  /// an opcode resolve to nothing or to another method and are skipped.
  /// </summary>
  private static IEnumerable<Type> _replacementsCalledBy(MethodBase method) {
    var il = method.GetMethodBody()?.GetILAsByteArray();
    if (il is null) {
      yield break;
    }
    var typeArguments = method.DeclaringType!.IsGenericType ? method.DeclaringType.GetGenericArguments() : null;
    var methodArguments = method.IsGenericMethod ? method.GetGenericArguments() : null;
    for (var i = 0; i + 4 < il.Length; i++) {
      if (il[i] is not (0x28 or 0x6F)) {
        continue;
      }
      var called = _resolve(method.Module, BitConverter.ToInt32(il, i + 1), typeArguments, methodArguments);
      if (called is MethodInfo { Name: "ReplaceService", IsGenericMethod: true } replace
          && typeof(DbContextOptionsBuilder).IsAssignableFrom(replace.DeclaringType)) {
        yield return replace.GetGenericArguments()[^1];
      }
    }
  }

  private static MethodBase? _resolve(Module module, int token, Type[]? typeArguments, Type[]? methodArguments) {
    try {
      return module.ResolveMethod(token, typeArguments, methodArguments);
    } catch (ArgumentException) {
      return null; // operand bytes, not a method token
    }
  }
}

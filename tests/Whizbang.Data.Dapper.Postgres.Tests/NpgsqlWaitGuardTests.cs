// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Tests.PostgresNotifications;

/// <summary>
/// #3126: a test that waits for a notification by canceling Npgsql's wait can hang to the run's timeout, because Npgsql
/// 10.0.1 can lose that cancel (#3124). Every test waits through <see cref="PgNotificationWait"/>, which wakes the
/// connection itself. This test reads the IL of every method in the assembly, lambdas and async state machines included,
/// and fails on any call to <see cref="NpgsqlConnection"/>'s <c>Wait</c> or <c>WaitAsync</c> outside that helper, so the
/// pattern cannot come back. A class whose subject is Npgsql's wait itself says so with
/// <see cref="CharacterizesNpgsqlWaitAttribute"/>.
/// </summary>
/// <remarks>
/// <para>
/// The compile-time rule is RS0030: every test project bans the wait (<c>BannedSymbols.Tests.Npgsql.txt</c>). This test
/// stays as the runtime proof because the analyzer's exception is a <c>#pragma warning disable RS0030</c>, which any file
/// can add without review of why; here an exception exists only as the helper itself or a class that carries
/// <see cref="CharacterizesNpgsqlWaitAttribute"/> with its reason. It also reads the compiled assembly, so it fails if
/// the banned-symbols file is ever unwired from these projects.
/// </para>
/// <para>
/// Shared by the Dapper and EF Core Postgres test projects, which hold every LISTEN test. The shard category places it in
/// the EF Core project's CI slices; the Dapper project runs unsharded and ignores it.
/// </para>
/// </remarks>
[Category("Shard1")]
public class NpgsqlWaitGuardTests {
  [SuppressMessage("Sonar", "S3011:Reflection should not be used to increase accessibility of classes, methods, or fields", Justification = "Reads method bodies across the assembly to enforce a structural rule; nothing is invoked or assigned.")]
  private const BindingFlags EVERY_DECLARED_MEMBER =
    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

  [Test]
  public async Task Tests_NeverCallNpgsqlsWaitDirectly_OutsideTheHelperAsync() {
    var calls = _npgsqlWaitCalls(typeof(NpgsqlWaitGuardTests).Assembly).ToList();

    // The helper's own call proves the scan sees calls inside lambdas and nested types; none seen means it stopped seeing.
    await Assert.That(calls.Count(call => _outermost(call.DeclaringType!) == typeof(PgNotificationWait))).IsGreaterThanOrEqualTo(1);
    var direct = calls
      .Where(call => _outermost(call.DeclaringType!) is var owner
        && owner != typeof(PgNotificationWait)
        && owner.GetCustomAttribute<CharacterizesNpgsqlWaitAttribute>() is null)
      .Select(call => $"{_outermost(call.DeclaringType!).FullName} ({call.DeclaringType!.Name}.{call.Name})")
      .Distinct()
      .Order(StringComparer.Ordinal)
      .ToList();
    await Assert.That(direct).IsEmpty()
      .Because("a test waits for a notification through PgNotificationWait.TryWaitAsync or ExpectAsync, which end even "
             + "when Npgsql loses the cancel (#3124); a direct NpgsqlConnection.Wait/WaitAsync can hang to the timeout");
  }

  /// <summary>The type a compiler-generated closure, lambda or state machine was written in.</summary>
  private static Type _outermost(Type type) {
    while (type.DeclaringType is { } outer) {
      type = outer;
    }
    return type;
  }

  /// <summary>Every method or constructor in <paramref name="assembly"/> whose IL calls, or takes a delegate to, Npgsql's wait.</summary>
  private static IEnumerable<MethodBase> _npgsqlWaitCalls(Assembly assembly) {
    foreach (var type in assembly.GetTypes()) {
      foreach (var method in type.GetMethods(EVERY_DECLARED_MEMBER).Cast<MethodBase>()
                 .Concat(type.GetConstructors(EVERY_DECLARED_MEMBER))) {
        if (_callsNpgsqlWait(method)) {
          yield return method;
        }
      }
    }
  }

  /// <summary>
  /// Whether <paramref name="method"/>'s IL calls <see cref="NpgsqlConnection"/>'s <c>Wait</c> or <c>WaitAsync</c>. A call
  /// or callvirt opcode (0x28, 0x6F), or an ldftn or ldvirtftn (0xFE 0x06, 0xFE 0x07), is followed by a four-byte method
  /// token; operand bytes that happen to match an opcode resolve to nothing or to another method and are skipped.
  /// </summary>
  private static bool _callsNpgsqlWait(MethodBase method) {
    var il = method.GetMethodBody()?.GetILAsByteArray();
    if (il is null) {
      return false;
    }
    var typeArguments = method.DeclaringType!.IsGenericType ? method.DeclaringType.GetGenericArguments() : null;
    var methodArguments = method.IsGenericMethod ? method.GetGenericArguments() : null;
    for (var i = 0; i + 4 < il.Length; i++) {
      var tokenAt = il[i] switch {
        0x28 or 0x6F => i + 1,
        0xFE when il[i + 1] is 0x06 or 0x07 && i + 5 < il.Length => i + 2,
        _ => -1,
      };
      if (tokenAt < 0) {
        continue;
      }
      var called = _resolve(method.Module, BitConverter.ToInt32(il, tokenAt), typeArguments, methodArguments);
      if (called is { Name: "Wait" or "WaitAsync" } && called.DeclaringType == typeof(NpgsqlConnection)) {
        return true;
      }
    }
    return false;
  }

  private static MethodBase? _resolve(Module module, int token, Type[]? typeArguments, Type[]? methodArguments) {
    try {
      return module.ResolveMethod(token, typeArguments, methodArguments);
    } catch (ArgumentException) {
      return null; // operand bytes, not a method token
    }
  }
}

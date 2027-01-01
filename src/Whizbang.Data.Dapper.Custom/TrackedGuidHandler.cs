// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;
using System.Runtime.CompilerServices;
using Dapper;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.Dapper.Custom;

/// <summary>
/// Dapper type handler for TrackedGuid value objects.
/// Converts TrackedGuid to Guid for database storage and Guid to TrackedGuid on read.
/// </summary>
/// <remarks>
/// This handler is automatically registered with Dapper's runtime mapper via the
/// <see cref="DapperTypeHandlerInitializer"/> module initializer when the assembly is loaded, where the process can run
/// that mapper (not under native AOT, #3136).
/// </remarks>
public sealed class TrackedGuidHandler : SqlMapper.TypeHandler<TrackedGuid> {
  /// <summary>
  /// Parses a database value to TrackedGuid.
  /// </summary>
  /// <param name="value">The database value (expected to be Guid).</param>
  /// <returns>A TrackedGuid created from the database value.</returns>
  public override TrackedGuid Parse(object value) {
    if (value is Guid guid) {
      return TrackedGuid.FromExternal(guid);
    }
    throw new InvalidCastException($"Cannot convert {value?.GetType()} to TrackedGuid");
  }

  /// <summary>
  /// Sets a TrackedGuid value on a database parameter.
  /// </summary>
  /// <param name="parameter">The database parameter to set.</param>
  /// <param name="value">The TrackedGuid value to store.</param>
  public override void SetValue(IDbDataParameter parameter, TrackedGuid value) {
    // TrackedGuid has implicit conversion to Guid
    parameter.Value = (Guid)value;
  }
}

/// <summary>
/// Module initializer to register Dapper type handlers when the assembly is loaded.
/// </summary>
/// <remarks>
/// Dapper's runtime registration (<see cref="SqlMapper.AddTypeHandler{T}(SqlMapper.TypeHandler{T})"/>) builds code at
/// run time and throws <see cref="NotSupportedException"/> under native AOT, which, from a module initializer, aborted the
/// process before <c>Main</c> (#3136). It serves only Dapper's runtime mapper, which a native AOT process cannot run
/// either: there every call site is generated at build time by Dapper.AOT. So the registration runs only where
/// dynamic code is supported, and the native compiler removes it, with everything it reaches, from a native executable.
/// </remarks>
/// <tests>tests/Whizbang.Data.Tests/TrackedGuidHandlerTests.cs</tests>
/// <tests>tests/Whizbang.NativeAot.Integration.Tests/Dapper/DapperPerspectiveTests.cs</tests>
internal static class DapperTypeHandlerInitializer {
  /// <summary>
  /// Registers Whizbang type handlers with Dapper at module load time, where the process can run Dapper's runtime mapper.
  /// </summary>
  /// <remarks>
  /// Excluded from coverage: its one branch is the platform's (<see cref="RuntimeFeature.IsDynamicCodeSupported"/>), which
  /// is true in every JIT test process and false only in a native AOT executable, where the native AOT test host runs it
  /// (a registration that reached a native executable aborts it before <c>Main</c>). The registration it guards,
  /// <see cref="RegisterRuntimeHandlers"/>, is measured.
  /// </remarks>
  // CA2255: Intentional use of ModuleInitializer in library code for Dapper handler registration
#pragma warning disable CA2255
  [ModuleInitializer]
#pragma warning restore CA2255
  [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage(Justification = "The guard is the platform's feature switch: true under the JIT, false only in a native AOT executable, which the native AOT test host runs (#3136).")]
  public static void Initialize() {
    // A feature guard the native compiler evaluates at build time: the call below is not compiled into a native
    // executable, so Dapper's runtime mapper, which it reaches, is not either.
    if (RuntimeFeature.IsDynamicCodeSupported) {
      RegisterRuntimeHandlers();
    }
  }

  /// <summary>
  /// Registers the TrackedGuid handler with Dapper's runtime mapper, which converts TrackedGuid to and from the
  /// database's uuid for a call site Dapper.AOT did not generate.
  /// </summary>
  internal static void RegisterRuntimeHandlers() => SqlMapper.AddTypeHandler(new TrackedGuidHandler());
}

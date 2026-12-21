// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core;

[assembly: WhizbangTurnkeyPackage(typeof(Whizbang.Sagas.Generated.SagasJsonContextInitializer))]

namespace Whizbang.Sagas.Generated;

/// <summary>
/// The turnkey registrar of Whizbang.Sagas: loads the assembly, so the message registration the build generated for it
/// is in place before a host that only references the package receives its first saga message.
/// </summary>
/// <remarks>
/// <para>
/// Whizbang.Sagas is compiled with the framework-package build of the generators (#3248), so every message it declares is
/// registered by generated module initializers, the same code a consumer's own messages get: the JSON metadata
/// (<see cref="MessageJsonContext"/>), the bare and enveloped wire names and the former names its committed pinned-type
/// ledger records, the polymorphic routes (<see cref="MessageJsonContextInitializer"/>), and the message-type catalog
/// (<see cref="GeneratedMessageTypeCatalog"/>). Adding a message to the package needs no hand edit.
/// </para>
/// <para>
/// A module initializer runs only when its assembly is loaded, and an assembly no code touches is never loaded. Every
/// assembly compiled with <c>Whizbang.Generators</c> calls <see cref="Register"/> from its own module initializer through
/// <see cref="WhizbangTurnkeyPackageAttribute"/>, which loads this one and so runs its registration.
/// </para>
/// </remarks>
/// <docs>fundamentals/sagas/closing-the-books#the-closing-event</docs>
/// <tests>tests/Whizbang.Sagas.Tests/Generated/SagasJsonContextTests.cs:SagasAssembly_DeclaresTurnkeyRegistrar_AndRegisterIsIdempotentAsync</tests>
/// <tests>tests/Whizbang.Sagas.Tests/Generated/SagasJsonContextTests.cs:Initialize_TheEarlierName_LeavesTheRegistrationInPlace_AndAddsNothingWhenRepeatedAsync</tests>
/// <tests>tests/Whizbang.Sagas.Tests/Generated/SagasMessageTypeCatalogTests.cs</tests>
public static class SagasJsonContextInitializer {
  /// <summary>
  /// Ensures the generated message registration of Whizbang.Sagas is in place. Safe to call any number of times; invoked
  /// automatically by consumer assemblies compiled with <c>Whizbang.Generators</c> via
  /// <see cref="WhizbangTurnkeyPackageAttribute"/>.
  /// </summary>
  /// <remarks>Reading the generated context runs this module's initializers first, which register everything once.</remarks>
  public static void Register() => _ = MessageJsonContext.Default;

  /// <summary>The same as <see cref="Register"/>, kept under the name earlier releases exposed.</summary>
  public static void Initialize() => Register();
}

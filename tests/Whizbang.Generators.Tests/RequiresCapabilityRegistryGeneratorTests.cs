// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;

namespace Whizbang.Generators.Tests;

/// <summary>
/// #2714: the generator records every class carrying [RequiresCapability] with its capability, so the operating state
/// is applied to a receptor without reflection, and reports one it cannot name rather than leave it ungated.
/// </summary>
/// <code-under-test>src/Whizbang.Generators/RequiresCapabilityRegistryGenerator.cs</code-under-test>
public class RequiresCapabilityRegistryGeneratorTests {
  private const string SOURCE = """
    using Whizbang.Core.OperatingMode;

    namespace MyApp;

    [RequiresCapability("billing.email")]
    public sealed class SendInvoiceEmail;

    [RequiresCapability("partners.\"quoted\"")]
    internal sealed class CallPartner;

    public sealed class NoCapability;

    public static class Holder {
      [RequiresCapability("hidden.effect")]
      private sealed class Hidden;
    }

    [RequiresCapability("generic.effect")]
    public sealed class Generic<T>;

    public class Outer {
      [RequiresCapability("protected.effect")]
      protected sealed class Protected;

      [RequiresCapability("private.protected.effect")]
      private protected sealed class PrivateProtected;

      [RequiresCapability("nested.effect")]
      public sealed class Nested;
    }
    """;

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_RegistersEachAttributedReceptorWithItsCapabilityAsync() {
    var (result, output) = GeneratorTestHelper.RunGeneratorWithFullReferences(new RequiresCapabilityRegistryGenerator(), SOURCE);
    var generated = GeneratorTestHelper.GetGeneratedSource(result, "RequiredCapabilities.g.cs");

    await Assert.That(generated).Contains(
      "global::Whizbang.Core.OperatingMode.RequiredCapabilities.Register(typeof(global::MyApp.SendInvoiceEmail), \"billing.email\");");
    await Assert.That(generated).Contains("typeof(global::MyApp.CallPartner), \"partners.\\\"quoted\\\"\"");
    await Assert.That(generated).Contains("[global::System.Runtime.CompilerServices.ModuleInitializer]");
    await Assert.That(generated).DoesNotContain("NoCapability");
    await Assert.That(output.GetDiagnostics().Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error && d.Id.StartsWith("CS", StringComparison.Ordinal)))
      .IsEmpty();
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_AnUnnameableReceptor_IsReportedNotRegisteredAsync() {
    var result = GeneratorTestHelper.RunGenerator<RequiresCapabilityRegistryGenerator>(SOURCE);
    var generated = GeneratorTestHelper.GetGeneratedSource(result, "RequiredCapabilities.g.cs");

    await Assert.That(generated).DoesNotContain("Hidden");
    await Assert.That(generated).DoesNotContain("Generic");
    var errors = result.Diagnostics.Where(d => d.Id == "WHIZ181").ToList();
    await Assert.That(errors).Count().IsEqualTo(4);
    await Assert.That(generated).Contains("typeof(global::MyApp.Outer.Nested), \"nested.effect\"");
    await Assert.That(errors.All(e => e.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)).IsTrue();
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_NoAttributedReceptor_GeneratesNothingAsync() {
    var result = GeneratorTestHelper.RunGenerator<RequiresCapabilityRegistryGenerator>("namespace MyApp; public sealed class Plain;");

    await Assert.That(GeneratorTestHelper.GetGeneratedSource(result, "RequiredCapabilities.g.cs")).IsNull();
  }
}

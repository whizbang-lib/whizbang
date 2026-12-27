// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Data.EFCore.Postgres.Functions;
using Whizbang.Data.EFCore.Postgres.QueryTranslation;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.CompiledModel.Tests;

/// <summary>
/// The compiled model generated for a generated context loads: its initialization runs to the end and a context
/// built on it sees every row the model built at run time has (#3327).
/// </summary>
/// <remarks>
/// <para>
/// The model initializes on a thread of its own, so an exception there ends the process instead of failing a call.
/// The load runs in a child process (<see cref="CompiledModelLoadProbe"/>, run by this test host with a filter that
/// selects only it), so a crash fails this test rather than taking the test host down with it.
/// </para>
/// <para>
/// It crashed on both Entity Framework Core lines because the Npgsql provider renders the sentinel of a required
/// <see cref="JsonElement"/> property, <c>default(JsonElement)</c>, as <c>JsonDocument.Parse("")</c>
/// (<c>NpgsqlJsonTypeMapping.GenerateCodeLiteral</c>), which throws.
/// </para>
/// </remarks>
/// <docs>operations/deployment/native-aot</docs>
public class CompiledModelLoadTests {
  private static readonly TimeSpan _childTimeout = TimeSpan.FromMinutes(5);

  [Test]
  public async Task GeneratedContext_CompiledModel_LoadsInAProcessOfItsOwnAsync() {
    using var timeout = new CancellationTokenSource(_childTimeout);
    var filter = $"/*/*/{nameof(CompiledModelLoadProbe)}/{nameof(CompiledModelLoadProbe.LoadCompiledModelAsync)}";
    var probe = await ProcessRunner.RunAsync(
      _dotnetHost(),
      $"exec \"{typeof(CompiledModelLoadProbe).Assembly.Location}\" --treenode-filter \"{filter}\" --progress off --output detailed",
      timeout.Token);
    var output = probe.StandardOutput + probe.StandardError;

    await Assert.That(probe.ExitCode).IsEqualTo(0)
      .Because($"the compiled model must load; the child process reported:{Environment.NewLine}{output}");
    await Assert.That(probe.StandardOutput).Contains(CompiledModelLoadProbe.LOADED_LINE)
      .Because($"an exit code of 0 proves nothing unless the probe itself ran to its end:{Environment.NewLine}{output}");
  }

  // The host that runs this process's runtime: <root>/shared/Microsoft.NETCore.App/<version>/ is the runtime's directory.
  private static string _dotnetHost() {
    var root = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
    return Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
  }
}

/// <summary>
/// The child process's half of <see cref="CompiledModelLoadTests"/>: generates, compiles and loads the compiled model.
/// Explicit, so it runs only when the parent asks for it by name; loading a model that crashes would end the host.
/// </summary>
public class CompiledModelLoadProbe {
  /// <summary>
  /// The line the probe writes to its standard output once the model has loaded and been checked. The test host
  /// captures a test's output, and prints it to the process's own output only with <c>--output detailed</c>.
  /// </summary>
  internal const string LOADED_LINE = "compiled-model-probe: loaded";

  private const string MODEL_TYPE = CompiledModelHarness.MODEL_NAMESPACE + ".CompiledModelDbContextModel";
  private const string UNUSED_CONNECTION = "Host=localhost;Database=compiled-model;Username=u;Password=p";

  [Test]
  [Explicit]
  public async Task LoadCompiledModelAsync() {
    await using var context = CompiledModelHarness.NewContext();
    var compilation = CompiledModelHarness.Compile(CompiledModelHarness.Generate(context));
    await using var image = new MemoryStream();
    var emitted = compilation.Emit(image);
    await Assert.That(emitted.Success).IsTrue();
    image.Position = 0;

    var assembly = AssemblyLoadContext.Default.LoadFromStream(image);
    var model = (IModel)assembly.GetType(MODEL_TYPE, throwOnError: true)!
      .GetProperty("Instance")!.GetValue(null)!;

    await using var compiled = new CompiledModelDbContext(new DbContextOptionsBuilder<CompiledModelDbContext>()
      .UseModel(model)
      .UseNpgsql(UNUSED_CONNECTION, npgsql => npgsql.UseWhizbangFunctions())
      .UseWhizbangPhysicalFields()
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options);

    var eventData = compiled.Model.FindEntityType(typeof(EventBodyRecord))!.FindProperty(nameof(EventBodyRecord.EventData))!;
    await Assert.That(eventData.IsNullable).IsFalse();
    await Assert.That(compiled.Model.GetEntityTypes().Select(e => e.Name).Order())
      .IsEquivalentTo(context.Model.GetEntityTypes().Select(e => e.Name).Order());

    Console.WriteLine($"{LOADED_LINE} {model.GetType().FullName}");
  }
}

// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Testing.Containers;

namespace Whizbang.Core.Integration.Tests.ContractLocks;

/// <summary>One build of a <see cref="ContractLockProject"/>.</summary>
/// <param name="Built">Whether it built.</param>
/// <param name="Output">What the build said.</param>
internal sealed record ContractLockBuild(bool Built, string Output);

/// <summary>One run of <c>whizbang contracts</c> on a <see cref="ContractLockProject"/>.</summary>
/// <param name="Exit">Its exit code.</param>
/// <param name="Output">What it said, errors included.</param>
internal sealed record ContractLockCliRun(int Exit, string Output);

/// <summary>
/// A real project in a temporary Git repository, built by a real <c>dotnet build</c> with the generators package's own
/// analyzer and build files, as an application that references the package would be.
/// </summary>
internal sealed class ContractLockProject : IDisposable {
  // Every wait here ends when a process exits. This only bounds a process that never does.
  private static readonly TimeSpan _deadline = TimeSpan.FromMinutes(5);

  private static readonly string _dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";

  private readonly string _root = Path.Combine(Path.GetTempPath(), "whizbang-contract-locks-" + Guid.NewGuid().ToString("N"));

  private ContractLockProject() { }

  /// <summary>The project's folder.</summary>
  public string Folder => Path.Combine(_root, "app");

  /// <summary>Where its locks are.</summary>
  public string Locks => Path.Combine(Folder, ".whizbang", "contracts");

  // The package's files are imported once a framework is chosen, as NuGet does: the outer build of a project with several
  // sees none of them.
  /// <summary>Makes the project, with <paramref name="source"/> as its one source file, and restores it.</summary>
  public static async Task<ContractLockProject> CreateAsync(string source, string? frameworks = null) {
    var project = new ContractLockProject();
    var package = Path.Combine(AppContext.BaseDirectory, "contract-locks");
    Directory.CreateDirectory(project.Folder);
    // Empty, so nothing above the temporary folder reaches the build.
    foreach (var name in new[] { "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props" }) {
      await File.WriteAllTextAsync(Path.Combine(project._root, name), "<Project />");
    }
    await File.WriteAllTextAsync(Path.Combine(project.Folder, "App.csproj"), $"""
        <Project Sdk="Microsoft.NET.Sdk">
          <Import Project="{package}/SoftwareExtravaganza.Whizbang.Generators.props" Condition="'$(TargetFramework)' != ''" />
          <PropertyGroup>
            <TargetFrameworks>{frameworks ?? $"net{Environment.Version.Major}.0"}</TargetFrameworks>
            <Nullable>enable</Nullable>
            <ImplicitUsings>enable</ImplicitUsings>
            <EnableWindowsTargeting>true</EnableWindowsTargeting>
            <NuGetAudit>false</NuGetAudit>
            <WhizbangGuidInterceptionEnabled>false</WhizbangGuidInterceptionEnabled>
          </PropertyGroup>
          <ItemGroup>
            <Reference Include="{AppContext.BaseDirectory}/Whizbang.Core.dll;{AppContext.BaseDirectory}/Microsoft.Extensions.*.dll" />
            <Analyzer Include="{package}/Whizbang.Generators.dll" />
          </ItemGroup>
          <Import Project="{package}/SoftwareExtravaganza.Whizbang.Generators.targets" Condition="'$(TargetFramework)' != ''" />
        </Project>
        """);
    await project.WriteAsync(source);
    await _runAsync(_dotnet, $"restore \"{project.Folder}\"", mustSucceed: true);
    return project;
  }

  /// <summary>Replaces the project's source.</summary>
  public Task WriteAsync(string source) => File.WriteAllTextAsync(Path.Combine(Folder, "Messages.cs"), $"""
      using Whizbang.Core;
      using Whizbang.Core.Attributes;
      namespace Shop;
      {source}
      """);

  /// <summary>Builds the project, and returns whether it built and what the build said.</summary>
  public async Task<ContractLockBuild> BuildAsync(string? mode = null, string arguments = "") {
    var asked = mode is null ? "" : $"-p:WhizbangLockContracts={mode}";
    var result = await _runAsync(_dotnet, $"build \"{Folder}\" --no-restore -nodeReuse:false -tl:off {asked} {arguments}", mustSucceed: false);
    return new(result.ExitCode == 0, result.StandardOutput + result.StandardError);
  }

  /// <summary>Adds properties and items to the project file, and restores it again.</summary>
  public async Task ExtendAsync(string properties, string items = "") {
    var file = Path.Combine(Folder, "App.csproj");
    var text = await File.ReadAllTextAsync(file);
    await File.WriteAllTextAsync(file, text
      .Replace("<Nullable>enable</Nullable>", "<Nullable>enable</Nullable>" + properties, StringComparison.Ordinal)
      .Replace("<Reference Include=", items + "<Reference Include=", StringComparison.Ordinal));
    await _runAsync(_dotnet, $"restore \"{Folder}\"", mustSucceed: true);
  }

  /// <summary>Packs the project, and returns the folder the package is in.</summary>
  public async Task<string> PackAsync() {
    var packages = Path.Combine(_root, "packages");
    await _runAsync(_dotnet, $"pack \"{Folder}\" --no-restore -nodeReuse:false -tl:off --output \"{packages}\"", mustSucceed: true);
    return packages;
  }

  /// <summary>Runs <c>whizbang contracts</c> on the project, with no terminal.</summary>
  public async Task<ContractLockCliRun> RunCliAsync(string arguments) {
    var cli = Path.Combine(AppContext.BaseDirectory, "Whizbang.CLI.dll");
    var result = await _runAsync(_dotnet, $"\"{cli}\" contracts {arguments} --project \"{Folder}\"", mustSucceed: false);
    return new(result.ExitCode, result.StandardOutput + result.StandardError);
  }

  /// <summary>Every lock file, by its path under the contracts folder, with its text.</summary>
  public SortedDictionary<string, string> ReadLocks() => new(
    Directory.Exists(Locks)
      ? Directory.EnumerateFiles(Locks, "*", SearchOption.AllDirectories)
        .ToDictionary(f => Path.GetRelativePath(Locks, f).Replace('\\', '/'), File.ReadAllText)
      : [], StringComparer.Ordinal);

  /// <summary>Makes the folder a Git repository, with a shared one named origin beside it.</summary>
  public async Task InitializeGitAsync() {
    await GitAsync("init --quiet --initial-branch=main");
    await File.WriteAllTextAsync(Path.Combine(Folder, ".gitignore"), "bin/\nobj/\n");
    await _runAsync("git", $"init --quiet --bare --initial-branch=main \"{_root}/origin.git\"", mustSucceed: true);
    await GitAsync($"remote add origin \"{_root}/origin.git\"");
  }

  /// <summary>Commits everything, and shares it when <paramref name="push"/> is set.</summary>
  public async Task CommitAsync(bool push) {
    await GitAsync("add --all");
    await GitAsync("-c user.name=Test -c user.email=test@example.invalid -c commit.gpgsign=false commit --quiet --message change");
    if (push) {
      await GitAsync("push --quiet --set-upstream origin main");
    }
  }

  /// <summary>Runs one Git command in the project's folder.</summary>
  public Task GitAsync(string arguments) => _runAsync("git", $"-C \"{Folder}\" {arguments}", mustSucceed: true);

  /// <inheritdoc />
  public void Dispose() {
    if (!Directory.Exists(_root)) {
      return;
    }
    // Git marks its objects read-only, which stops a delete on Windows.
    foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) {
      File.SetAttributes(file, FileAttributes.Normal);
    }
    Directory.Delete(_root, recursive: true);
  }

  private static async Task<ProcessRunner.Result> _runAsync(string file, string arguments, bool mustSucceed) {
    using var deadline = new CancellationTokenSource(_deadline);
    var result = await ProcessRunner.RunAsync(file, arguments, deadline.Token);
    return result.ExitCode == 0 || !mustSucceed
      ? result
      : throw new InvalidOperationException($"{file} {arguments} exited with {result.ExitCode}\n{result.StandardOutput}\n{result.StandardError}");
  }
}

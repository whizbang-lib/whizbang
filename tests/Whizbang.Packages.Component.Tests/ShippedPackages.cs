// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Reflection;
using Assembly = System.Reflection.Assembly;

namespace Whizbang.Packages.Component.Tests;

/// <summary>Finds the runtime packages in <c>src/</c> and their types mechanically, so no test keeps a list of them.</summary>
internal static class ShippedPackages {
  public static IEnumerable<Type> LoadableTypes(Assembly assembly) {
    try {
      return assembly.GetTypes();
    } catch (ReflectionTypeLoadException ex) {
      return ex.Types.Where(t => t is not null)!;
    }
  }

  // A runtime package: a project under src/ that packs (no IsPackable false) and is not an analyzer.
  public static IEnumerable<string> RuntimePackageNames() =>
    Directory.EnumerateFiles(Path.Combine(RepoRoot(), "src"), "*.csproj", SearchOption.AllDirectories)
      .Where(path => {
        if (path.EndsWith(".RoslynBaseline.csproj", StringComparison.Ordinal)) {
          return false;
        }
        var project = File.ReadAllText(path);
        return !project.Contains("<IsPackable>false</IsPackable>", StringComparison.Ordinal)
          && !project.Contains("<IsRoslynComponent>true</IsRoslynComponent>", StringComparison.Ordinal);
      })
      .Select(Path.GetFileNameWithoutExtension)
      .Select(name => name!)
      .Order(StringComparer.Ordinal);

  public static string RepoRoot() {
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Whizbang.slnx"))) {
      dir = dir.Parent;
    }
    return dir?.FullName ?? throw new InvalidOperationException("Whizbang.slnx not found above the test binary.");
  }
}

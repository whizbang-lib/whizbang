// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

// Checks this machine for what the ECommerce sample needs to build and run, on Windows, macOS and Linux, and says how
// to install anything missing. Run from the repository root:
//
//   dotnet run samples/ECommerce/tools/check-prerequisites/check-prerequisites.cs
//
// Exit code 0: everything required is present. 1: something required is missing (each one is listed with its fix).
// Optional items (native AOT toolchain, Azure CLI) are reported but never fail the check.
//
// --build-only checks only what building needs: what running needs (a container runtime, Node.js) is reported as a
// warning instead. CI uses it on runners that build the sample but don't run it.

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

var os = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";
var results = new List<Result>();
var buildOnly = args.Contains("--build-only", StringComparer.OrdinalIgnoreCase);

// Something needed to run the sample, not to build it: required by default, a warning under --build-only.
Result runRequirement(string name, string detail, string fix) =>
  buildOnly ? Result.Warn(name, $"{detail} (needed to run, not to build)", fix) : Result.Fail(name, detail, fix);

Console.WriteLine($"ECommerce sample prerequisites{(buildOnly ? ", to build" : "")} ({RuntimeInformation.OSDescription.Trim()}, {RuntimeInformation.OSArchitecture})");
Console.WriteLine();

// --- .NET SDK -------------------------------------------------------------------------------------------------------
// The repository's global.json pins the SDK. A machine without a matching SDK can't even start this tool (dotnet
// reports "A compatible .NET SDK was not found"), so reaching this line already proves one is installed; the check
// still names the version, so the report is complete.
var required = _requiredSdk();
var sdks = _run("dotnet", "--list-sdks");
var sdkVersions = sdks.Ok
  ? sdks.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split(' ')[0].Trim()).ToList()
  : [];
var matching = sdkVersions.Where(v => required is null || _sdkSatisfies(v, required)).ToList();
results.Add(matching.Count > 0
  ? Result.Pass(".NET SDK", $"{string.Join(", ", matching)}{(required is null ? "" : $" (global.json asks for {required} or later)")}")
  : Result.Fail(".NET SDK", $"none matches global.json ({required}); found: {(sdkVersions.Count == 0 ? "none" : string.Join(", ", sdkVersions))}",
      "Install the .NET SDK named in global.json: https://dotnet.microsoft.com/download"));

// --- PowerShell 7 ---------------------------------------------------------------------------------------------------
// Required to BUILD: the sample's Directory.Build.targets runs extract-registry.ps1 with `pwsh` after every project
// build. Windows PowerShell 5.1 (powershell.exe) is not enough; it has to be PowerShell 7.
var pwsh = _run("pwsh", "-NoProfile", "-Command", "$PSVersionTable.PSVersion.ToString()");
results.Add(pwsh.Ok
  ? Result.Pass("PowerShell 7 (pwsh)", pwsh.Output.Trim())
  : Result.Fail("PowerShell 7 (pwsh)", "not found; the build runs a PowerShell 7 script after compiling each project",
      os switch {
        "windows" => "winget install --id Microsoft.PowerShell --source winget",
        "macos" => "brew install powershell/tap/powershell",
        _ => "https://learn.microsoft.com/powershell/scripting/install/installing-powershell-on-linux",
      }));

// --- Container runtime ----------------------------------------------------------------------------------------------
// Required to RUN: the Aspire AppHost starts PostgreSQL, RabbitMQ and the Azure Service Bus emulator as containers,
// and the integration tests do the same. `docker info` fails when the CLI exists but the engine isn't running.
var docker = _run("docker", "info", "--format", "{{.ServerVersion}}");
var podman = docker.Ok ? docker : _run("podman", "info", "--format", "{{.Version.Version}}");
if (docker.Ok) {
  results.Add(Result.Pass("Container runtime", $"Docker {docker.Output.Trim()}"));
} else if (podman.Ok) {
  results.Add(Result.Pass("Container runtime", $"Podman {podman.Output.Trim()}"));
} else {
  var cliPresent = _run("docker", "--version").Ok;
  results.Add(runRequirement("Container runtime",
    cliPresent ? "the docker CLI is installed but the engine isn't running" : "neither Docker nor Podman found",
    cliPresent
      ? "Start Docker Desktop (or the docker service), then run this again"
      : os switch {
        "linux" => "Install Docker Engine: https://docs.docker.com/engine/install/",
        _ => "Install Docker Desktop: https://www.docker.com/products/docker-desktop/",
      }));
}

// --- Node.js and pnpm -----------------------------------------------------------------------------------------------
// Required to RUN the UI: the AppHost starts the Angular app (ECommerce.UI), which uses pnpm. Node also runs the
// optional merge-registries.mjs step after the OrderService build (that step only warns when node is missing).
var node = _run("node", "--version");
var nodeMajor = node.Ok && int.TryParse(node.Output.Trim().TrimStart('v').Split('.')[0], out var m) ? m : 0;
results.Add(!node.Ok
  ? runRequirement("Node.js", "not found; the AppHost starts the Angular UI with it",
      os switch {
        "windows" => "winget install --id OpenJS.NodeJS.LTS",
        "macos" => "brew install node",
        _ => "https://nodejs.org/en/download/package-manager",
      })
  : nodeMajor < 20
    ? runRequirement("Node.js", $"{node.Output.Trim()} is older than 20", "Install the current Node.js LTS: https://nodejs.org/")
    : Result.Pass("Node.js", node.Output.Trim()));

var pnpm = _run("pnpm", "--version");
results.Add(pnpm.Ok
  ? Result.Pass("pnpm", pnpm.Output.Trim())
  : Result.Warn("pnpm", "not found; ECommerce.UI's lock file is pnpm's, so installing the UI's packages by hand needs it",
      "corepack enable pnpm   (ships with Node.js; or: npm install -g pnpm)"));

// --- HTTPS development certificate ----------------------------------------------------------------------------------
// The AppHost dashboard and the services serve HTTPS on localhost. An untrusted certificate shows up as browser
// warnings and failed calls between services, not as a build error, so this is a warning.
var cert = _run("dotnet", "dev-certs", "https", "--check", "--trust");
results.Add(cert.Ok
  ? Result.Pass("HTTPS dev certificate", "present and trusted")
  : Result.Warn("HTTPS dev certificate", "missing or not trusted",
      os == "linux"
        ? "dotnet dev-certs https --trust   (on Linux, browsers may need it imported too: https://learn.microsoft.com/aspnet/core/security/enforcing-ssl#trust-https-certificate-on-linux)"
        : "dotnet dev-certs https --trust"));

// --- Windows long paths ---------------------------------------------------------------------------------------------
// Generated sources land under each project's .whizbang/cache, several folders deep, below long test project names.
// Windows limits paths to 260 characters unless long paths are enabled for the OS and for git.
if (OperatingSystem.IsWindows()) {
  var reg = _run("reg", "query", @"HKLM\SYSTEM\CurrentControlSet\Control\FileSystem", "/v", "LongPathsEnabled");
  var osLong = reg.Ok && reg.Output.Contains("0x1", StringComparison.Ordinal);
  var gitLong = _run("git", "config", "--get", "core.longpaths");
  var gitOn = gitLong.Ok && gitLong.Output.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
  results.Add(osLong && gitOn
    ? Result.Pass("Long paths", "enabled for Windows and git")
    : Result.Warn("Long paths",
        $"{(osLong ? "" : "Windows long paths are off; ")}{(gitOn ? "" : "git core.longpaths is off; ")}deep generated paths can fail",
        "As administrator: New-ItemProperty -Path HKLM:\\SYSTEM\\CurrentControlSet\\Control\\FileSystem -Name LongPathsEnabled -Value 1 -PropertyType DWORD -Force; then: git config --global core.longpaths true"));
}

// --- Optional: native AOT toolchain ---------------------------------------------------------------------------------
// Only for publishing with PublishAot=true. Building and running the sample doesn't need it.
results.Add(os switch {
  "windows" => _visualStudioCppTools() is { } vs
    ? Result.Pass("Native AOT toolchain (optional)", $"Visual Studio C++ tools at {vs}")
    : Result.Optional("Native AOT toolchain (optional)", "Visual Studio C++ tools not found",
        "Visual Studio 2022+ (or Build Tools) with the 'Desktop development with C++' workload"),
  "macos" => _run("xcrun", "--find", "clang") is { Ok: true } x
    ? Result.Pass("Native AOT toolchain (optional)", x.Output.Trim())
    : Result.Optional("Native AOT toolchain (optional)", "Xcode command line tools not found", "xcode-select --install"),
  _ => _run("clang", "--version") is { Ok: true } c
    ? Result.Pass("Native AOT toolchain (optional)", c.Output.Split('\n')[0].Trim())
    : Result.Optional("Native AOT toolchain (optional)", "clang not found",
        "sudo apt-get install -y clang   (dnf install clang / apk add clang build-base)"),
});

// --- Optional: Azure CLI --------------------------------------------------------------------------------------------
var az = _run("az", "version", "--query", "\"azure-cli\"", "--output", "tsv");
results.Add(az.Ok
  ? Result.Pass("Azure CLI (optional)", az.Output.Trim())
  : Result.Optional("Azure CLI (optional)", "not found; only needed for a real Azure Service Bus instead of the emulator",
      "https://learn.microsoft.com/cli/azure/install-azure-cli"));

// --- Report ---------------------------------------------------------------------------------------------------------
var width = results.Max(r => r.Name.Length);
foreach (var r in results) {
  Console.ForegroundColor = r.Status switch {
    Status.Pass => ConsoleColor.Green,
    Status.Fail => ConsoleColor.Red,
    Status.Warn => ConsoleColor.Yellow,
    _ => ConsoleColor.DarkGray,
  };
  Console.Write(r.Status switch { Status.Pass => "[ OK ] ", Status.Fail => "[MISS] ", Status.Warn => "[WARN] ", _ => "[ -- ] " });
  Console.ResetColor();
  Console.WriteLine($"{r.Name.PadRight(width)}  {r.Detail}");
  if (r.Fix is not null && r.Status != Status.Pass) {
    Console.WriteLine($"{new string(' ', width + 9)}fix: {r.Fix}");
  }
}

var missing = results.Count(r => r.Status == Status.Fail);
Console.WriteLine();
Console.WriteLine(missing == 0
  ? "Everything required is present. Build: dotnet build samples/ECommerce/ECommerce.sln   Run: dotnet run --project samples/ECommerce/ECommerce.AppHost"
  : $"{missing} required item(s) missing. Install them, then run this check again.");
return missing == 0 ? 0 : 1;

// --- Helpers --------------------------------------------------------------------------------------------------------

static (bool Ok, string Output) _run(string file, params string[] arguments) {
  try {
    var start = new ProcessStartInfo(file) {
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      UseShellExecute = false,
    };
    foreach (var argument in arguments) {
      start.ArgumentList.Add(argument);
    }
    using var process = Process.Start(start);
    if (process is null) {
      return (false, "");
    }
    var output = process.StandardOutput.ReadToEndAsync();
    _ = process.StandardError.ReadToEndAsync();
    if (!process.WaitForExit(TimeSpan.FromSeconds(30))) {
      process.Kill(entireProcessTree: true);
      return (false, "timed out");
    }
    return (process.ExitCode == 0, output.Result);
  } catch (System.ComponentModel.Win32Exception) {
    return (false, ""); // the program isn't on PATH
  }
}

static string? _requiredSdk() {
  for (var dir = new DirectoryInfo(Directory.GetCurrentDirectory()); dir is not null; dir = dir.Parent) {
    var path = Path.Combine(dir.FullName, "global.json");
    if (File.Exists(path)) {
      using var doc = JsonDocument.Parse(File.ReadAllText(path));
      return doc.RootElement.TryGetProperty("sdk", out var sdk) && sdk.TryGetProperty("version", out var v) ? v.GetString() : null;
    }
  }
  return null;
}

// global.json uses rollForward latestMajor: any installed SDK at or above the pinned version qualifies. A preview of
// the pinned version (11.0.100-rc.2 for 11.0.100) sorts below it, so it does not.
static bool _sdkSatisfies(string installed, string required) {
  if (!Version.TryParse(installed.Split('-')[0], out var i) || !Version.TryParse(required.Split('-')[0], out var r)) {
    return false;
  }
  return i > r || (i == r && (!installed.Contains('-', StringComparison.Ordinal) || required.Contains('-', StringComparison.Ordinal)));
}

static string? _visualStudioCppTools() {
  var vswhere = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
    "Microsoft Visual Studio", "Installer", "vswhere.exe");
  if (!File.Exists(vswhere)) {
    return null;
  }
  var r = _run(vswhere, "-latest", "-products", "*", "-requires", "Microsoft.VisualStudio.Component.VC.Tools.x86.x64", "-property", "installationPath");
  return r.Ok && !string.IsNullOrWhiteSpace(r.Output) ? r.Output.Trim() : null;
}

enum Status { Pass, Fail, Warn, Optional }

sealed record Result(string Name, Status Status, string Detail, string? Fix) {
  public static Result Pass(string name, string detail) => new(name, Status.Pass, detail, null);
  public static Result Fail(string name, string detail, string fix) => new(name, Status.Fail, detail, fix);
  public static Result Warn(string name, string detail, string fix) => new(name, Status.Warn, detail, fix);
  public static Result Optional(string name, string detail, string fix) => new(name, Status.Optional, detail, fix);
}

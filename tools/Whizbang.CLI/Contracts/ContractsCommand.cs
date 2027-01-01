// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.RegularExpressions;
using Whizbang.Generators.Contracts;

namespace Whizbang.CLI.Contracts;

/// <summary>How a build ended.</summary>
/// <param name="Succeeded">Whether it built.</param>
/// <param name="Lines">Everything it printed.</param>
internal sealed record BuildResult(bool Succeeded, IReadOnlyList<string> Lines);

/// <summary>What the command needs from outside: a build, and someone to ask.</summary>
/// <param name="BuildAsync">Runs <c>dotnet build</c> with these arguments.</param>
/// <param name="AskAsync">Asks a question and returns the answer, or null when there is no terminal to ask at.</param>
/// <param name="Folder">The folder relative paths start from.</param>
/// <param name="CheckReleasedAsync">Checks the released locks around a folder, given the shared branch and an earlier commit, when named.</param>
internal sealed record ContractsEnvironment(
  Func<IReadOnlyList<string>, CancellationToken, Task<BuildResult>> BuildAsync, Func<string, Task<string?>>? AskAsync, string Folder,
  Func<string, string?, string?, CancellationToken, Task<IReadOnlyList<string>>> CheckReleasedAsync);

/// <summary>
/// <c>whizbang contracts</c>: locks a project's messages, and says how its messages and their locks stand. Every lock comes
/// from the project's own build (<c>-p:WhizbangLockContracts</c>), so the command and the build option write the same files.
/// </summary>
/// <docs>tools/cli-contracts</docs>
/// <tests>tests/Whizbang.CLI.Tests/Contracts/ContractsCommandTests.cs</tests>
internal static partial class ContractsCommand {
  /// <summary>Everything is locked, or was locked now.</summary>
  public const int EXIT_DONE = 0;

  /// <summary>Something needs a change first; the output says what.</summary>
  public const int EXIT_REFUSED = 1;

  /// <summary>The arguments can't be used.</summary>
  public const int EXIT_USAGE = 2;

  /// <summary>Runs the command.</summary>
  /// <param name="args">The arguments after <c>contracts</c>.</param>
  /// <param name="output">Where the result goes.</param>
  /// <param name="error">Where failures go.</param>
  /// <param name="environment">The build and the terminal.</param>
  /// <param name="cancellationToken">Stops the build.</param>
  /// <returns>The exit code: 0, 1 or 2.</returns>
  public static async Task<int> RunAsync(
      string[] args, TextWriter output, TextWriter error, ContractsEnvironment environment, CancellationToken cancellationToken) {
    var options = _parse(args, out var usageError);
    if (options is null) {
      await _lineAsync(error, $"whizbang contracts: {usageError}");
      await _lineAsync(error, "Run 'whizbang contracts --help' for usage.");
      return EXIT_USAGE;
    }
    if (options.Help) {
      await output.WriteAsync(HELP.AsMemory(), CancellationToken.None);
      return EXIT_DONE;
    }
    var project = options.Project ?? environment.Folder;
    if (options.Command == "status") {
      return await _statusAsync(project, output, environment, cancellationToken);
    }
    if (options.Command == "remove") {
      return await _removeAsync(Path.GetFullPath(project, environment.Folder), options, output, error);
    }
    if (options.Command == "restore") {
      return await _restoreAsync(Path.GetFullPath(project, environment.Folder), options, environment.Folder, output, error);
    }
    if (options.Command == "verify") {
      return await _verifyAsync(project, options, output, error, environment, cancellationToken);
    }
    if (options.Mode is null && environment.AskAsync is null) {
      await _lineAsync(error, "whizbang contracts: say what to lock. --new locks each changed message as a new version; --update rewrites versions that were never released.");
      return EXIT_USAGE;
    }
    if ((options.Mode ?? await _chooseAsync(project, output, environment, cancellationToken)) is not { } mode) {
      await _lineAsync(error, "Nothing was written.");
      return EXIT_REFUSED;
    }
    string[] arguments = [project, $"-p:WhizbangLockContracts={mode}", .. options.SharedBranch is { } branch ? [$"-p:WhizbangSharedBranch={branch}"] : Array.Empty<string>()];
    var build = await environment.BuildAsync(arguments, cancellationToken);
    if (!build.Succeeded) {
      await _errorsAsync(error, build);
      return EXIT_REFUSED;
    }
    foreach (var said in build.Lines.Select(static line => line.Trim()).Where(static line => line.StartsWith(PREFIX, StringComparison.Ordinal)).Distinct()) {
      await _lineAsync(output, said[PREFIX.Length..]);
    }
    return EXIT_DONE;
  }

  /// <summary>
  /// Records that an event's class is deleted on purpose. Nothing is built first: the class may be gone already, and then the
  /// project doesn't build until this is written.
  /// </summary>
  private static async Task<int> _removeAsync(string project, Options options, TextWriter output, TextWriter error) {
    var message = LockedMessages.Find(project, options.Message!, out var problem);
    if (message is not null) {
      problem = message switch {
        { Latest.Shape.Kind: not "event" } => $"{message.Latest.Message} is a {message.Latest.Shape.Kind}, which isn't stored. Delete its class; nothing has to be recorded.",
        { Removal: { } before } => $"{message.Latest.Message} was removed before: {before.Reason}",
        _ => "",
      };
    }
    if (message is null || problem.Length > 0) {
      await _lineAsync(error, $"whizbang contracts: {problem}");
      return EXIT_REFUSED;
    }
    var latest = message.Latest;
    await File.WriteAllTextAsync(message.RemovalFile, new MessageContractRemoval(latest.Message, latest.Version, options.Reason!).ToJson(), CancellationToken.None);
    await _lineAsync(output, $"{latest.Message} v{latest.Version} is recorded as removed. Delete its class ({latest.Type}) and commit {Path.GetRelativePath(message.ProjectFolder, message.RemovalFile).Replace('\\', '/')} with it.");
    await _lineAsync(output, "Its locks stay: they describe the events that are still stored.");
    return EXIT_DONE;
  }

  /// <summary>
  /// Writes one version's class from its lock, as a new file. The latest one is the event itself again, so the record that it
  /// was removed goes. An earlier one stands beside it, for an upcaster that reads old events.
  /// </summary>
  private static async Task<int> _restoreAsync(string project, Options options, string currentFolder, TextWriter output, TextWriter error) {
    string problem;
    var message = options.From is { } library
      ? LockedMessages.FindIn(Path.GetFullPath(library, currentFolder), options.Message!, out problem)
      : LockedMessages.Find(project, options.Message!, out problem);
    var wanted = message is null ? null : message.Versions.FirstOrDefault(l => l.Version == (options.Version ?? message.Latest.Version));
    if (message is not null && wanted is null) {
      problem = $"version {options.Version} of {message.Latest.Message} was never locked. These were: {string.Join(", ", message.Versions.Select(static l => l.Version))}.";
    }
    if (message is null || wanted is null) {
      await _lineAsync(error, $"whizbang contracts: {problem}");
      return EXIT_REFUSED;
    }
    var isLatest = wanted == message.Latest;
    // A library's locks are its own to change: the class goes into this project, and nothing else does.
    var target = options.From is null ? message.ProjectFolder : _folderOf(project);
    var file = Path.GetFullPath(options.Output ?? $"{MessageContractSource.NameOf(wanted, isLatest)}.cs", target);
    var name = Path.GetRelativePath(target, file).Replace('\\', '/');
    if (File.Exists(file)) {
      await _lineAsync(error, $"whizbang contracts: {name} is there already, and is left as it is. Name another file with --output.");
      return EXIT_REFUSED;
    }
    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
    await File.WriteAllTextAsync(file, MessageContractSource.Write(wanted, isLatest), CancellationToken.None);
    if (isLatest && options.From is null && message.Removal is not null) {
      File.Delete(message.RemovalFile);
    }
    await _lineAsync(output, $"{wanted.Message} v{wanted.Version} is back in {name}.");
    await _lineAsync(output, "A lock holds what its JSON depends on, so methods, comments and the types it used for its lists and ids are not as they were.");
    return EXIT_DONE;
  }

  private static string _folderOf(string project) => Directory.Exists(project) ? project : Path.GetDirectoryName(project)!;

  private const string PREFIX = "Whizbang: ";
  private const string NEW = "new";
  private const string UPDATE = "update";

  /// <summary>
  /// The mode to lock in when none was given: new, unless a message changed under a version that is already locked. Then only
  /// the author knows whether that version is still theirs to change. Null when they don't say.
  /// </summary>
  private static async Task<string?> _chooseAsync(string project, TextWriter output, ContractsEnvironment environment, CancellationToken cancellationToken) {
    var changed = _errorsOf(await environment.BuildAsync([project], cancellationToken)).Where(static e => e.Contains("WHIZ210", StringComparison.Ordinal)).ToList();
    if (changed.Count == 0) {
      return NEW;
    }
    foreach (var change in changed) {
      await _lineAsync(output, change);
    }
    while (true) {
      var answer = (await environment.AskAsync!("[u]pdate the locked version, if it was never released, or lock [n]ew versions? (Enter to stop) "))?.Trim().ToUpperInvariant();
      switch (answer) {
        case null or "":
          return null;
        case "U" or "UPDATE":
          return UPDATE;
        case "N" or "NEW":
          return NEW;
        default:
          break;
      }
    }
  }

  private static async Task<int> _statusAsync(string project, TextWriter output, ContractsEnvironment environment, CancellationToken cancellationToken) {
    var inventory = ContractInventory.Read(Path.GetFullPath(project, environment.Folder));
    var widest = inventory.Latest.Select(static l => l.Message.Length).DefaultIfEmpty(0).Max();
    foreach (var latest in inventory.Latest) {
      await _lineAsync(output, $"{latest.Message.PadRight(widest)}  {latest.Kind,-7}  v{latest.Version}{(latest.Removed is null ? "" : $"  removed: {latest.Removed}")}");
    }
    foreach (var file in inventory.Unreadable) {
      await _lineAsync(output, $"{file} can't be read");
    }
    var build = await environment.BuildAsync([project], cancellationToken);
    await _lineAsync(output, "");
    if (build.Succeeded) {
      await _lineAsync(output, "Every message matches its lock.");
    } else {
      await _errorsAsync(output, build);
    }
    return EXIT_DONE;
  }

  /// <summary>
  /// The CI check. Both halves always run, so one run says everything there is to fix: the build finds a message that differs
  /// from its lock, and the shared branch shows a released lock that was changed along with its message.
  /// </summary>
  private static async Task<int> _verifyAsync(
      string project, Options options, TextWriter output, TextWriter error, ContractsEnvironment environment, CancellationToken cancellationToken) {
    var path = Path.GetFullPath(project, environment.Folder);
    var folder = File.Exists(path) ? Path.GetDirectoryName(path)! : path;
    var build = options.NoBuild ? new BuildResult(true, []) : await environment.BuildAsync([project], cancellationToken);
    var released = await environment.CheckReleasedAsync(folder, options.SharedBranch, options.Since, cancellationToken);
    if (!build.Succeeded) {
      await _errorsAsync(error, build);
    }
    foreach (var finding in released) {
      await _lineAsync(error, finding);
    }
    if (!build.Succeeded || released.Count > 0) {
      return EXIT_REFUSED;
    }
    await _lineAsync(output, options.NoBuild ? "Every released lock is as it was." : "All messages match their locks, and every released lock is as it was.");
    return EXIT_DONE;
  }

  private static async Task _errorsAsync(TextWriter to, BuildResult build) {
    var errors = _errorsOf(build);
    foreach (var line in errors.Count > 0 ? errors : build.Lines) {
      await _lineAsync(to, line);
    }
  }

  /// <summary>Each error once, without the project MSBuild adds to it, or the place of one that has none.</summary>
  private static List<string> _errorsOf(BuildResult build) =>
    [.. build.Lines.Select(static line => _error().Match(line)).Where(static match => match.Success)
      .Select(static match => match.Groups["place"].Value is "CSC" or "MSBUILD" ? match.Groups["what"].Value : $"{match.Groups["place"].Value}: {match.Groups["what"].Value}")
      .Distinct()];

  [GeneratedRegex(@"^\s*(?<place>.*?)\s*: error (?<what>\w+: .*?)( \[[^\]]*\])?$", RegexOptions.CultureInvariant, 1000)]
  private static partial Regex _error();

  private static Task _lineAsync(TextWriter to, string line) => to.WriteLineAsync(line.AsMemory(), CancellationToken.None);

  private sealed record Options(string Command, string? Project, string? Mode, string? SharedBranch, string? Since, bool NoBuild, bool Help, string? Message = null, string? Reason = null, int? Version = null, string? Output = null, string? From = null);

  private static Options? _parse(string[] args, out string? usageError) {
    usageError = null;
    var options = new Options(args.FirstOrDefault() ?? "", null, null, null, null, NoBuild: false, Help: args.Any(static a => a is "--help" or "-h"));
    if (options.Help) {
      return options;
    }
    if (options.Command is not ("lock" or "status" or "verify" or "remove" or "restore")) {
      usageError = options.Command.Length == 0 ? "say what to do: lock, status, verify, remove or restore." : $"'{options.Command}' is not a command. Use lock, status, verify, remove or restore.";
      return null;
    }
    var remaining = new Queue<string>(args.Skip(1));
    while (usageError is null && remaining.TryDequeue(out var arg)) {
      options = _with(options, arg, remaining, out usageError);
    }
    if (usageError is null && options.Command == "remove" && (options.Message is null || string.IsNullOrWhiteSpace(options.Reason))) {
      usageError = "say which event, and why: whizbang contracts remove <event> --reason \"...\"";
    }
    if (usageError is null && options is { Command: "restore", Message: null }) {
      usageError = "say which event: whizbang contracts restore <event>";
    }
    return usageError is null ? options : null;
  }

  private static Options _with(Options options, string arg, Queue<string> remaining, out string? usageError) {
    usageError = null;
    if (options.Command == "lock" && arg is "--new" or "--update") {
      var mode = arg[2..];
      usageError = options.Mode is null || options.Mode == mode ? null : "--new and --update can't be combined.";
      return options with { Mode = mode };
    }
    if (options.Command == "verify" && arg == "--no-build") {
      return options with { NoBuild = true };
    }
    if (options.Command is "remove" or "restore" && options.Message is null && !arg.StartsWith('-')) {
      return options with { Message = arg };
    }
    var isKnown = arg is "--project" or "-p"
      || (arg == "--reason" && options.Command == "remove")
      || (arg is "--version" or "--output" or "--from" && options.Command == "restore")
      || (arg == "--shared-branch" && options.Command is "lock" or "verify")
      || (arg == "--since" && options.Command == "verify");
    if (!isKnown) {
      usageError = $"unknown option '{arg}'.";
      return options;
    }
    if (!remaining.TryDequeue(out var value)) {
      usageError = $"{arg} needs a value.";
      return options;
    }
    if (arg == "--version") {
      var isNumber = int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var version);
      usageError = isNumber ? null : $"'{value}' is not a version.";
      return options with { Version = version };
    }
    return arg switch {
      "--shared-branch" => options with { SharedBranch = value },
      "--since" => options with { Since = value },
      "--reason" => options with { Reason = value },
      "--output" => options with { Output = value },
      "--from" => options with { From = value },
      _ => options with { Project = value },
    };
  }

  private const string HELP = """
    Message contract locking

    Usage: whizbang contracts lock [--new | --update] [options]
           whizbang contracts status [options]
           whizbang contracts verify [options]
           whizbang contracts remove <event> --reason "..." [options]
           whizbang contracts restore <event> [--version <n>] [options]

    lock builds the project and records its messages in .whizbang/contracts, one committed file for each version of each
    message. It writes the same files as dotnet build -p:WhizbangLockContracts=new|update. Nothing is written when the
    project doesn't build, or when any message needs a change first.

    status lists the latest locked version of every message, and what the build check finds.

    verify is for CI. It fails when a message differs from its lock, and when a lock that reached the shared branch was
    changed or removed, even together with its message. It needs the whole history (with actions/checkout, fetch-depth: 0),
    and fails when it can't see enough to tell.

    remove records that an event's class is deleted on purpose, in removed.json beside its locks. Without it, the build asks
    for the class back, because its stored events can't be read without one. The locks stay. Name the event by its key, its
    type, or the last part of either.

    restore writes an event's class back from its lock, in a new file, and takes the record of its removal away. With
    --version it writes an earlier version instead, under a name of its own, for an upcaster that reads old events. With
    --from it reads the locks a library brought, for an event whose class the library deleted.

    Options:
      --new                    Lock each new or changed message as a new version
      --update                 Rewrite the locks of changed messages whose versions were never released
                               Without either, the command asks when a locked message changed
      --project, -p <path>     A project, a solution, or a folder with one (default: the current folder)
      --shared-branch <name>   The branch a version is released by reaching (default: the remote's default branch)
      --since <commit>         verify only: also compare with this commit. On a push to the shared branch, give the commit
                               it was at before (github.event.before), which shows what a forced push removed
      --no-build               verify only: compare with the shared branch and nothing else, after a build that has
                               already checked the messages
      --reason <text>          remove only: why the event is gone
      --version <n>            restore only: the version to write (default: the latest)
      --output <file>          restore only: where to write it, from the project's folder (default: the class's name)
      --from <folder>          restore only: a library's folder, as a project or an unpacked package, or its contracts folder
      --help, -h               Show this help

    Exit codes:
      0  Locked, nothing to lock, or everything verified
      1  Refused or not verified; the output says what to change
      2  Bad arguments, or neither --new nor --update without a terminal to ask at

    Examples:
      whizbang contracts lock --new
      whizbang contracts lock --update --project src/Orders.Contracts
      whizbang contracts status
      whizbang contracts verify --shared-branch develop
      whizbang contracts remove CartAbandoned --reason "Carts no longer expire"
      whizbang contracts restore CartAbandoned

    """;
}

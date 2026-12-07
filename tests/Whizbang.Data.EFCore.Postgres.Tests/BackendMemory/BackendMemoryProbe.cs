// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Npgsql;

namespace Whizbang.Data.EFCore.Postgres.Tests.BackendMemory;

/// <summary>One memory context of a PostgreSQL backend, as <c>pg_backend_memory_contexts</c> reports it.</summary>
/// <param name="Name">The context's name (<c>CacheMemoryContext</c>, <c>PL/pgSQL function</c>, <c>CachedPlan</c>, ...).</param>
/// <param name="Ident">The context's identifier: a function's signature, a cached plan's query text, an index's name.</param>
/// <param name="TotalBytes">The bytes the context itself holds, its children not included.</param>
/// <param name="Path">The ids of the context's ancestors and, last, its own (valid within one reading).</param>
internal sealed record BackendMemoryContext(string Name, string Ident, long TotalBytes, IReadOnlyList<int> Path) {
  /// <summary>The context's id within its reading.</summary>
  public int Id => Path.Count == 0 ? -1 : Path[^1];
}

/// <summary>
/// What one PostgreSQL backend holds at a moment: its memory contexts and, where the server lets the session read it,
/// the operating system's view of the process (<c>/proc/self/status</c>).
/// </summary>
/// <param name="Pid">The backend's process id, so a reading of the wrong backend is caught.</param>
/// <param name="Contexts">Every memory context of the backend.</param>
/// <param name="Process">The <c>Vm*</c> and <c>Rss*</c> lines of <c>/proc/self/status</c>, in kB; empty when unreadable.</param>
internal sealed record BackendMemorySnapshot(int Pid, IReadOnlyList<BackendMemoryContext> Contexts, IReadOnlyDictionary<string, long> Process) {
  /// <summary>The name PostgreSQL gives the context a compiled PL/pgSQL function lives in.</summary>
  public const string PLPGSQL_FUNCTION = "PL/pgSQL function";

  /// <summary>The total of every context, in bytes.</summary>
  public long TotalBytes => Contexts.Sum(c => c.TotalBytes);

  /// <summary>Bytes per context name, largest first.</summary>
  public IReadOnlyList<KeyValuePair<string, long>> ByName() =>
    [.. Contexts.GroupBy(c => c.Name, StringComparer.Ordinal)
      .Select(g => new KeyValuePair<string, long>(g.Key, g.Sum(c => c.TotalBytes)))
      .OrderByDescending(p => p.Value)];

  /// <summary>Bytes held by contexts of <paramref name="name"/>.</summary>
  public long BytesOf(string name) => Contexts.Where(c => c.Name == name).Sum(c => c.TotalBytes);

  /// <summary>How many contexts of <paramref name="name"/> the backend holds.</summary>
  public int CountOf(string name) => Contexts.Count(c => c.Name == name);

  /// <summary>Bytes of every cached plan and plan source (the per-statement plans PL/pgSQL keeps).</summary>
  public long PlanBytes => Contexts.Where(c => c.Name.StartsWith("CachedPlan", StringComparison.Ordinal)).Sum(c => c.TotalBytes);

  /// <summary>The compiled PL/pgSQL functions the backend holds, by the function's name, with their bytes.</summary>
  public IReadOnlyDictionary<string, long> CompiledFunctions() =>
    Contexts.Where(c => c.Name == PLPGSQL_FUNCTION)
      .GroupBy(c => FunctionName(c.Ident), StringComparer.Ordinal)
      .ToDictionary(g => g.Key, g => g.Sum(c => c.TotalBytes), StringComparer.Ordinal);

  /// <summary>The function name of a <c>PL/pgSQL function</c> context's identifier (<c>name(args)</c>).</summary>
  public static string FunctionName(string ident) {
    var paren = ident.IndexOf('(', StringComparison.Ordinal);
    var name = paren < 0 ? ident : ident[..paren];
    var dot = name.LastIndexOf('.');
    return (dot < 0 ? name : name[(dot + 1)..]).Trim('"');
  }

  /// <summary>How many statements the backend holds a cached plan source for.</summary>
  public int CachedStatements => CountOf("CachedPlanSource");

  /// <summary>
  /// Cached-plan bytes (the plan source, its query trees and its plans) attributed to the function whose source holds
  /// the statement's text; statements whose text is in no function's source (the driver's own) are under
  /// <c>(client)</c>. A context with no text of its own takes its nearest ancestor's.
  /// </summary>
  /// <param name="sources">Each function's name and source text.</param>
  public IReadOnlyDictionary<string, long> PlanBytesByFunction(IReadOnlyList<KeyValuePair<string, string>> sources) =>
    _planOwners(sources).GroupBy(p => p.Owner, StringComparer.Ordinal)
      .ToDictionary(g => g.Key, g => g.Sum(p => p.Bytes), StringComparer.Ordinal);

  /// <summary>How many cached statements each function holds.</summary>
  /// <param name="sources">Each function's name and source text.</param>
  public IReadOnlyDictionary<string, int> StatementsByFunction(IReadOnlyList<KeyValuePair<string, string>> sources) =>
    _planOwners(sources).Where(p => p.IsSource).GroupBy(p => p.Owner, StringComparer.Ordinal)
      .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

  /// <summary>Each cached statement's bytes (its source, query trees and plans), with its owner and text, largest first.</summary>
  /// <param name="sources">Each function's name and source text.</param>
  public IReadOnlyList<(string Owner, string Text, long Bytes)> Statements(IReadOnlyList<KeyValuePair<string, string>> sources) {
    var byId = Contexts.Where(c => c.Id >= 0).ToDictionary(c => c.Id);
    var result = new List<(string Owner, string Text, long Bytes)>();
    var owners = PlanOwnerLookup(sources);
    foreach (var source in Contexts.Where(c => c.Name == "CachedPlanSource")) {
      var bytes = Contexts.Where(c => c.Path.Contains(source.Id)).Sum(c => c.TotalBytes);
      // The plans of the statement hang off CacheMemoryContext, not the source: matched by identical text.
      bytes += Contexts.Where(c => c.Name == "CachedPlan" && c.Ident == source.Ident).Sum(c => c.TotalBytes);
      result.Add((owners(source.Ident), source.Ident, bytes));
    }
    _ = byId;
    return [.. result.OrderByDescending(r => r.Bytes)];
  }

  private static Func<string, string> PlanOwnerLookup(IReadOnlyList<KeyValuePair<string, string>> sources) {
    var cache = new Dictionary<string, string>(StringComparer.Ordinal);
    return text => {
      var probe = text.Trim();
      if (probe.Length > 120) {
        probe = probe[..120];
      }
      if (!cache.TryGetValue(probe, out var owner)) {
        owner = probe.Length == 0
          ? "(no text)"
          : sources.FirstOrDefault(s => s.Value.Contains(probe, StringComparison.Ordinal)).Key ?? "(client)";
        cache[probe] = owner;
      }
      return owner;
    };
  }

  private IEnumerable<(string Owner, long Bytes, bool IsSource)> _planOwners(IReadOnlyList<KeyValuePair<string, string>> sources) {
    var byId = Contexts.Where(c => c.Id >= 0).GroupBy(c => c.Id).ToDictionary(g => g.Key, g => g.First());
    var owners = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var c in Contexts.Where(c => c.Name.StartsWith("CachedPlan", StringComparison.Ordinal) || c.Name == "SPI Plan")) {
      var text = c.Ident;
      for (var i = c.Path.Count - 2; text.Length == 0 && i >= 0; i--) {
        text = byId.TryGetValue(c.Path[i], out var parent) ? parent.Ident : "";
      }
      var probe = text.Trim();
      if (probe.Length > 120) {
        probe = probe[..120];
      }
      if (!owners.TryGetValue(probe, out var owner)) {
        owner = probe.Length == 0
          ? "(no text)"
          : sources.FirstOrDefault(s => s.Value.Contains(probe, StringComparison.Ordinal)).Key ?? "(client)";
        owners[probe] = owner;
      }
      yield return (owner, c.TotalBytes, c.Name == "CachedPlanSource");
    }
  }

  /// <summary>Reads the backend the connection is on.</summary>
  public static async Task<BackendMemorySnapshot> ReadAsync(NpgsqlConnection connection, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(connection);
    int pid;
    await using (var cmd = new NpgsqlCommand("SELECT pg_backend_pid()", connection)) {
      pid = (int)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }
    var contexts = new List<BackendMemoryContext>();
    await using (var cmd = new NpgsqlCommand(
        "SELECT name, coalesce(ident, ''), total_bytes, level FROM pg_backend_memory_contexts", connection)) {
      await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
      // The view lists a parent before its children (PostgreSQL 17 has no path column), so the open ancestors are a
      // stack by level, and each row's path is the stack's ids followed by its own (its position in the reading).
      var ancestors = new List<int>();
      while (await reader.ReadAsync(cancellationToken)) {
        var level = reader.GetInt32(3);
        if (ancestors.Count > level) {
          ancestors.RemoveRange(level, ancestors.Count - level);
        }
        var id = contexts.Count;
        contexts.Add(new BackendMemoryContext(reader.GetString(0), reader.GetString(1), reader.GetInt64(2), [.. ancestors, id]));
        ancestors.Add(id);
      }
    }
    return new BackendMemorySnapshot(pid, contexts, await _readProcessAsync(connection, cancellationToken));
  }

  private static async Task<IReadOnlyDictionary<string, long>> _readProcessAsync(NpgsqlConnection connection, CancellationToken cancellationToken) {
    var result = new Dictionary<string, long>(StringComparer.Ordinal);
    try {
      await using var cmd = new NpgsqlCommand("SELECT pg_read_file('/proc/self/status')", connection);
      var text = (string)(await cmd.ExecuteScalarAsync(cancellationToken))!;
      foreach (var line in text.Split('\n')) {
        var colon = line.IndexOf(':', StringComparison.Ordinal);
        if (colon <= 0 || !(line.StartsWith("Vm", StringComparison.Ordinal) || line.StartsWith("Rss", StringComparison.Ordinal))) {
          continue;
        }
        var value = line[(colon + 1)..].Trim().Split(' ')[0];
        if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var kb)) {
          result[line[..colon]] = kb;
        }
      }
    } catch (PostgresException) {
      // The server does not let this session read the file (not a superuser, or no /proc): the contexts still stand.
    }
    return result;
  }
}

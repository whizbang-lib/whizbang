// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.ComponentModel;

namespace Whizbang.Core.DataProtection;

/// <summary>
/// The key lease a serialization or deserialization runs under. System.Text.Json converters cannot await, so the pipeline
/// resolves a message's keys first and enters the lease here; the generated converters of its protected members read it.
/// </summary>
/// <remarks>
/// The scope flows with the execution context and is restored on dispose, so a nested scope ends where it began. Entering
/// is the pipeline's job (<see cref="ProtectedPayloadLeases"/>), never a caller's.
/// </remarks>
/// <docs>fundamentals/security/subject-data-protection#how-it-works</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/ProtectedFieldConverterTests.cs</tests>
public static class SubjectKeyLeaseScope {
  private static readonly AsyncLocal<Frame?> _current = new();

  /// <summary>Enters <paramref name="lease"/> for the serialization that follows.</summary>
  /// <param name="lease">The lease holding the keys.</param>
  /// <param name="cipher">The cipher values are sealed and opened with.</param>
  /// <returns>Disposing it restores the scope that was current before.</returns>
  public static IDisposable Enter(IKeyLease lease, IFieldCipher cipher) {
    ArgumentNullException.ThrowIfNull(lease);
    ArgumentNullException.ThrowIfNull(cipher);
    var frame = new Frame(lease, cipher, _current.Value);
    _current.Value = frame;
    return frame;
  }

  /// <summary>Whether a lease is entered.</summary>
  public static bool IsEntered => _current.Value is not null;

  /// <summary>The entered frame, or <see langword="null"/>.</summary>
  internal static Frame? Current => _current.Value;

  /// <summary>Called by generated code before a protected object is serialized: makes its subject ids current.</summary>
  /// <param name="value">The object about to be serialized.</param>
  [EditorBrowsable(EditorBrowsableState.Never)]
  public static void EnterObject(object value) =>
    _current.Value?.Objects.Push((value, ProtectedTypes.SubjectSlotsOf(value)));

  /// <summary>Called by generated code after a protected object is serialized.</summary>
  /// <param name="value">The object just serialized.</param>
  [EditorBrowsable(EditorBrowsableState.Never)]
  public static void ExitObject(object value) {
    // Serialization is depth-first, so the object ending is the innermost one entered (a struct arrives boxed anew, so
    // it is not compared by reference).
    _ = value;
    _current.Value?.Objects.TryPop(out _);
  }

  /// <summary>One entered lease: its keys, its cipher, and the protected objects being serialized, innermost on top.</summary>
  internal sealed class Frame(IKeyLease lease, IFieldCipher cipher, Frame? previous) : IDisposable {
    public IKeyLease Lease { get; } = lease;
    public IFieldCipher Cipher { get; } = cipher;
    public Stack<(object Value, Guid?[]? Subjects)> Objects { get; } = new();

    public void Dispose() => _current.Value = previous;
  }
}

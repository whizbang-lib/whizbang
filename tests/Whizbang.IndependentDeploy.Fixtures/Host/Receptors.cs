// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core;
using Whizbang.IndependentDeploy.Contracts;

namespace Whizbang.IndependentDeploy.Host;

/// <summary>What this process's receptors were handed.</summary>
public static class Handled {
  /// <summary>The last message a receptor was handed, or null.</summary>
  public static object? Last { get; private set; }

  /// <summary>Forgets the last message.</summary>
  public static void Clear() => Last = null;

  internal static ValueTask Record(object message) {
    Last = message;
    return ValueTask.CompletedTask;
  }
}

#pragma warning disable CS1591 // one receptor per message; the message says what it shows
public sealed class UnchangedReceptor : IReceptor<Unchanged> {
  public ValueTask HandleAsync(Unchanged message, CancellationToken cancellationToken = default) => Handled.Record(message);
}
public sealed class OptionalFieldAddedReceptor : IReceptor<OptionalFieldAdded> {
  public ValueTask HandleAsync(OptionalFieldAdded message, CancellationToken cancellationToken = default) => Handled.Record(message);
}
public sealed class RequiredFieldAddedReceptor : IReceptor<RequiredFieldAdded> {
  public ValueTask HandleAsync(RequiredFieldAdded message, CancellationToken cancellationToken = default) => Handled.Record(message);
}
public sealed class RequiredFieldRemovedReceptor : IReceptor<RequiredFieldRemoved> {
  public ValueTask HandleAsync(RequiredFieldRemoved message, CancellationToken cancellationToken = default) => Handled.Record(message);
}
public sealed class FieldRenamedReceptor : IReceptor<FieldRenamed> {
  public ValueTask HandleAsync(FieldRenamed message, CancellationToken cancellationToken = default) => Handled.Record(message);
}
public sealed class FieldTypeChangedReceptor : IReceptor<FieldTypeChanged> {
  public ValueTask HandleAsync(FieldTypeChanged message, CancellationToken cancellationToken = default) => Handled.Record(message);
}
public sealed class FieldWidenedReceptor : IReceptor<FieldWidened> {
  public ValueTask HandleAsync(FieldWidened message, CancellationToken cancellationToken = default) => Handled.Record(message);
}
public sealed class EnumMemberAddedReceptor : IReceptor<EnumMemberAdded> {
  public ValueTask HandleAsync(EnumMemberAdded message, CancellationToken cancellationToken = default) => Handled.Record(message);
}
public sealed class NestedFieldRenamedReceptor : IReceptor<NestedFieldRenamed> {
  public ValueTask HandleAsync(NestedFieldRenamed message, CancellationToken cancellationToken = default) => Handled.Record(message);
}
public sealed class DerivedTypeAddedReceptor : IReceptor<DerivedTypeAdded> {
  public ValueTask HandleAsync(DerivedTypeAdded message, CancellationToken cancellationToken = default) => Handled.Record(message);
}
public sealed class CommandOptionalFieldAddedReceptor : IReceptor<CommandOptionalFieldAdded> {
  public ValueTask HandleAsync(CommandOptionalFieldAdded message, CancellationToken cancellationToken = default) => Handled.Record(message);
}
#if LATER
public sealed class MessageAddedReceptor : IReceptor<MessageAdded> {
  public ValueTask HandleAsync(MessageAdded message, CancellationToken cancellationToken = default) => Handled.Record(message);
}
public sealed class MessageAfterRenameReceptor : IReceptor<MessageAfterRename> {
  public ValueTask HandleAsync(MessageAfterRename message, CancellationToken cancellationToken = default) => Handled.Record(message);
}
#else
public sealed class MessageBeforeRenameReceptor : IReceptor<MessageBeforeRename> {
  public ValueTask HandleAsync(MessageBeforeRename message, CancellationToken cancellationToken = default) => Handled.Record(message);
}
#endif
#pragma warning restore CS1591

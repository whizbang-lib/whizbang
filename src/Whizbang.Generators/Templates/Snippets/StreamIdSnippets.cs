// Template snippets for StreamId code generation.
// These are valid C# methods containing #region blocks that get extracted
// and used as templates during code generation.

using System;
using Whizbang.Generators.Templates.Placeholders;

namespace Whizbang.Generators.Templates.Snippets;

/// <summary>
/// Contains template snippets for stream ID extractor code generation.
/// Each #region contains a code snippet that gets extracted and has placeholders replaced.
/// </summary>
public class StreamIdSnippets {

  /// <summary>
  /// Example method showing snippet structure for dispatch routing.
  /// The actual snippets are extracted from #region blocks.
  /// </summary>
  public string DispatchExample() {
    #region DISPATCH_CASE
    if (@event is __EVENT_TYPE__ e__INDEX__) {
      return (true, Extract(e__INDEX__));
    }
    #endregion

    return string.Empty;
  }

  /// <summary>
  /// Example method showing snippet structure for extractor method with nullable check.
  /// </summary>
  public string ExtractorWithNullCheckExample() {
    #region EXTRACTOR_NULLABLE
    /// <summary>
    /// Extract stream ID from __EVENT_NAME__.
    /// </summary>
    public static string Extract(__EVENT_TYPE__ @event) {
      var key = @event.__PROPERTY_NAME__;
      if (key is null) {
        throw new global::System.InvalidOperationException("Stream ID '__PROPERTY_NAME__' on __EVENT_NAME__ cannot be null.");
      }
      if (key is string str && string.IsNullOrWhiteSpace(str)) {
        throw new global::System.InvalidOperationException("Stream ID '__PROPERTY_NAME__' on __EVENT_NAME__ cannot be empty.");
      }
      return key.ToString()!;
    }
    #endregion

    return string.Empty;
  }

  /// <summary>
  /// Example method showing snippet structure for extractor method without null check (for non-nullable types).
  /// </summary>
  public string ExtractorWithoutNullCheckExample() {
    #region EXTRACTOR_NON_NULLABLE
    /// <summary>
    /// Extract stream ID from __EVENT_NAME__.
    /// </summary>
    public static string Extract(__EVENT_TYPE__ @event) {
      var key = @event.__PROPERTY_NAME__;
      return key.ToString()!;
    }
    #endregion

    return string.Empty;
  }

  /// <summary>
  /// Example method showing snippet structure for TryResolveAsGuid dispatch routing.
  /// </summary>
  public Guid? TryDispatchExample() {
    #region TRY_DISPATCH_CASE
    if (@event is __EVENT_TYPE__ e__INDEX__) {
      return (true, TryExtractAsGuid(e__INDEX__));
    }
    #endregion

    return null;
  }

  /// <summary>
  /// Example method showing snippet structure for the object-typed (other-types) dispatch routing.
  /// Used for composites — IMessage-not-IEvent types that carry [StreamId].
  /// </summary>
  public Guid? OtherTryDispatchExample(object message) {
    #region OTHER_TRY_DISPATCH_CASE
    if (message is __EVENT_TYPE__ o__INDEX__) {
      return (true, TryExtractAsGuid(o__INDEX__));
    }
    #endregion

    return null;
  }

  /// <summary>
  /// Example method showing snippet structure for TryExtractAsGuid method for Guid properties.
  /// </summary>
  public Guid? TryExtractorGuidExample() {
    #region TRY_EXTRACTOR_GUID
    /// <summary>
    /// Tries to extract stream ID from __EVENT_NAME__ as a Guid.
    /// Returns null if the key is null or not a valid Guid.
    /// </summary>
    private static global::System.Guid? TryExtractAsGuid(__EVENT_TYPE__ @event) {
      return @event.__PROPERTY_NAME__;
    }
    #endregion

    return null;
  }

  /// <summary>
  /// Example method showing snippet structure for TryExtractAsGuid method for nullable Guid properties.
  /// </summary>
  public Guid? TryExtractorNullableGuidExample() {
    #region TRY_EXTRACTOR_NULLABLE_GUID
    /// <summary>
    /// Tries to extract stream ID from __EVENT_NAME__ as a Guid.
    /// Returns null if the key is null or not a valid Guid.
    /// </summary>
    private static global::System.Guid? TryExtractAsGuid(__EVENT_TYPE__ @event) {
      return @event.__PROPERTY_NAME__;
    }
    #endregion

    return null;
  }

  /// <summary>
  /// Example method showing snippet structure for TryExtractAsGuid method for string properties.
  /// </summary>
  public Guid? TryExtractorStringExample() {
    #region TRY_EXTRACTOR_STRING
    /// <summary>
    /// Tries to extract stream ID from __EVENT_NAME__ as a Guid.
    /// Returns null if the key is null, empty, or not a valid Guid.
    /// </summary>
    private static global::System.Guid? TryExtractAsGuid(__EVENT_TYPE__ @event) {
      var key = @event.__PROPERTY_NAME__;
      if (key is null || string.IsNullOrWhiteSpace(key)) {
        return null;
      }
      return global::System.Guid.TryParse(key, out var guid) ? guid : null;
    }
    #endregion

    return null;
  }

  /// <summary>
  /// Example method showing snippet structure for TryExtractAsGuid method for nullable reference types.
  /// Uses ToString() to get string representation and parse as Guid.
  /// </summary>
  public Guid? TryExtractorOtherExample() {
    #region TRY_EXTRACTOR_OTHER
    /// <summary>
    /// Tries to extract stream ID from __EVENT_NAME__ as a Guid.
    /// Returns null if the key is null or not a valid Guid.
    /// </summary>
    private static global::System.Guid? TryExtractAsGuid(__EVENT_TYPE__ @event) {
      var key = @event.__PROPERTY_NAME__;
      if (key is null) {
        return null;
      }
      var keyString = key.ToString();
      if (string.IsNullOrWhiteSpace(keyString)) {
        return null;
      }
      return global::System.Guid.TryParse(keyString, out var guid) ? guid : null;
    }
    #endregion

    return null;
  }

  /// <summary>
  /// Example method showing snippet structure for TryExtractAsGuid method for non-nullable value types.
  /// Uses ToString() to get string representation and parse as Guid.
  /// </summary>
  public Guid? TryExtractorValueTypeExample() {
    #region TRY_EXTRACTOR_VALUE_TYPE
    /// <summary>
    /// Tries to extract stream ID from __EVENT_NAME__ as a Guid.
    /// Returns null if the key is not a valid Guid.
    /// </summary>
    private static global::System.Guid? TryExtractAsGuid(__EVENT_TYPE__ @event) {
      var keyString = @event.__PROPERTY_NAME__.ToString();
      if (string.IsNullOrWhiteSpace(keyString)) {
        return null;
      }
      return global::System.Guid.TryParse(keyString, out var guid) ? guid : null;
    }
    #endregion

    return null;
  }

  /// <summary>
  /// Example method showing snippet structure for generation policy dispatch routing.
  /// </summary>
  public (bool, bool) GenerationPolicyExample() {
    #region GENERATION_POLICY_CASE
    if (message is __EVENT_TYPE__) {
      return (true, (__SHOULD_GENERATE__, __ONLY_IF_EMPTY__));
    }
    #endregion

    return (false, false);
  }

  /// <summary>
  /// Example method showing snippet structure for SetStreamId dispatch routing for events.
  /// </summary>
  public bool SetStreamIdEventExample() {
    #region SET_STREAM_ID_EVENT_CASE
    if (message is __EVENT_TYPE__ setE__INDEX__) {
      setE__INDEX__.__PROPERTY_NAME__ = streamId;
      return true;
    }
    #endregion

    return false;
  }

  /// <summary>
  /// Example method showing snippet structure for SetStreamId dispatch routing for commands.
  /// </summary>
  public bool SetStreamIdCommandExample() {
    #region SET_STREAM_ID_COMMAND_CASE
    if (message is __COMMAND_TYPE__ setC__INDEX__) {
      setC__INDEX__.__PROPERTY_NAME__ = streamId;
      return true;
    }
    #endregion

    return false;
  }

  /// <summary>
  /// Example method showing snippet structure for SetStreamId on a strong-id stream id (#2072): the source's stream-id
  /// type is checked, and the value goes through the id's From, whose refusal leaves the message as it was.
  /// </summary>
  public bool SetStreamIdStrongIdExample() {
    #region SET_STREAM_ID_STRONG_ID_CASE
    if (message is __MESSAGE_TYPE__ setS__INDEX__) {
      if (!(sourceStreamIdType is null || sourceStreamIdType == typeof(global::System.Guid)
          || sourceStreamIdType == typeof(__STRONG_ID_TYPE__)__ACCEPTED_SOURCES__)) {
        return false;
      }
      try {
        setS__INDEX__.__PROPERTY_NAME__ = __STRONG_ID_TYPE__.From(streamId);
      } catch (global::System.ArgumentException) {
        // From refused the value (an id that takes only UUIDv7, say); the caller reports the refusal
        return false;
      }
      return true;
    }
    #endregion

    return false;
  }

  /// <summary>
  /// Example method showing snippet structure for the stream-id type dispatch (#2072).
  /// </summary>
  public Type? StreamIdTypeExample() {
    #region STREAM_ID_TYPE_CASE
    if (typeof(__MESSAGE_TYPE__).IsAssignableFrom(messageType)) {
      return __STREAM_ID_TYPE__;
    }
    #endregion

    return null;
  }

  /// <summary>
  /// Example showing one entry of the per-type stream-id table (#1905, #1908): the exact type, its effective stream id's
  /// reader, its stream-id type, the generation policy that applies to it, and its writer or null.
  /// </summary>
  public object[] TypeEntryExample() {
    return [
    #region TYPE_ENTRY
      new global::Whizbang.Core.Registry.StreamIdTypeEntry(typeof(__MESSAGE_TYPE__),
        static message => __EXTRACT__((__MESSAGE_TYPE__)message),
        typeof(__STREAM_ID_TYPE__),
        shouldGenerate: __SHOULD_GENERATE__,
        onlyIfEmpty: __ONLY_IF_EMPTY__,
        set: __SET__),
    #endregion
    ];
  }

  /// <summary>
  /// Example showing the writer of one table entry: the type's setter case, alone in a method of its own, so the entry
  /// writes exactly its type's effective stream id with no dispatch on type order.
  /// </summary>
  public bool TypeEntrySetterExample() {
    #region TYPE_ENTRY_SETTER
    private static bool SetStreamIdOf__INDEX__(object message, global::System.Guid streamId, global::System.Type? sourceStreamIdType) {
      __SETTER_CASE__
      return false;
    }
    #endregion

    return false;
  }

  // ========================================
  // COMMAND SNIPPETS
  // ========================================

  /// <summary>
  /// Example method showing snippet structure for command dispatch routing.
  /// </summary>
  public string CommandDispatchExample() {
    #region COMMAND_DISPATCH_CASE
    if (command is __COMMAND_TYPE__ c__INDEX__) {
      return (true, ExtractFromCommand(c__INDEX__));
    }
    #endregion

    return string.Empty;
  }

  /// <summary>
  /// Example method showing snippet structure for TryResolveAsGuid command dispatch routing.
  /// </summary>
  public Guid? CommandTryDispatchExample() {
    #region COMMAND_TRY_DISPATCH_CASE
    if (command is __COMMAND_TYPE__ c__INDEX__) {
      return (true, TryExtractAsGuidFromCommand(c__INDEX__));
    }
    #endregion

    return null;
  }

  /// <summary>
  /// Example method showing command extractor with null check.
  /// </summary>
  public string CommandExtractorWithNullCheckExample() {
    #region COMMAND_EXTRACTOR_NULLABLE
    /// <summary>
    /// Extract stream ID from __COMMAND_NAME__.
    /// </summary>
    public static string ExtractFromCommand(__COMMAND_TYPE__ command) {
      var key = command.__PROPERTY_NAME__;
      if (key is null) {
        throw new global::System.InvalidOperationException("Stream ID '__PROPERTY_NAME__' on __COMMAND_NAME__ cannot be null.");
      }
      if (key is string str && string.IsNullOrWhiteSpace(str)) {
        throw new global::System.InvalidOperationException("Stream ID '__PROPERTY_NAME__' on __COMMAND_NAME__ cannot be empty.");
      }
      return key.ToString()!;
    }
    #endregion

    return string.Empty;
  }

  /// <summary>
  /// Example method showing command extractor without null check.
  /// </summary>
  public string CommandExtractorWithoutNullCheckExample() {
    #region COMMAND_EXTRACTOR_NON_NULLABLE
    /// <summary>
    /// Extract stream ID from __COMMAND_NAME__.
    /// </summary>
    public static string ExtractFromCommand(__COMMAND_TYPE__ command) {
      var key = command.__PROPERTY_NAME__;
      return key.ToString()!;
    }
    #endregion

    return string.Empty;
  }

  /// <summary>
  /// TryExtractAsGuid for command with Guid property.
  /// </summary>
  public Guid? CommandTryExtractorGuidExample() {
    #region COMMAND_TRY_EXTRACTOR_GUID
    /// <summary>
    /// Tries to extract stream ID from __COMMAND_NAME__ as a Guid.
    /// </summary>
    private static global::System.Guid? TryExtractAsGuidFromCommand(__COMMAND_TYPE__ command) {
      return command.__PROPERTY_NAME__;
    }
    #endregion

    return null;
  }

  /// <summary>
  /// TryExtractAsGuid for command with nullable Guid property.
  /// </summary>
  public Guid? CommandTryExtractorNullableGuidExample() {
    #region COMMAND_TRY_EXTRACTOR_NULLABLE_GUID
    /// <summary>
    /// Tries to extract stream ID from __COMMAND_NAME__ as a Guid.
    /// </summary>
    private static global::System.Guid? TryExtractAsGuidFromCommand(__COMMAND_TYPE__ command) {
      return command.__PROPERTY_NAME__;
    }
    #endregion

    return null;
  }

  /// <summary>
  /// TryExtractAsGuid for command with string property.
  /// </summary>
  public Guid? CommandTryExtractorStringExample() {
    #region COMMAND_TRY_EXTRACTOR_STRING
    /// <summary>
    /// Tries to extract stream ID from __COMMAND_NAME__ as a Guid.
    /// </summary>
    private static global::System.Guid? TryExtractAsGuidFromCommand(__COMMAND_TYPE__ command) {
      var key = command.__PROPERTY_NAME__;
      if (key is null || string.IsNullOrWhiteSpace(key)) {
        return null;
      }
      return global::System.Guid.TryParse(key, out var guid) ? guid : null;
    }
    #endregion

    return null;
  }

  /// <summary>
  /// TryExtractAsGuid for command with other reference type property.
  /// </summary>
  public Guid? CommandTryExtractorOtherExample() {
    #region COMMAND_TRY_EXTRACTOR_OTHER
    /// <summary>
    /// Tries to extract stream ID from __COMMAND_NAME__ as a Guid.
    /// </summary>
    private static global::System.Guid? TryExtractAsGuidFromCommand(__COMMAND_TYPE__ command) {
      var key = command.__PROPERTY_NAME__;
      if (key is null) {
        return null;
      }
      var keyString = key.ToString();
      if (string.IsNullOrWhiteSpace(keyString)) {
        return null;
      }
      return global::System.Guid.TryParse(keyString, out var guid) ? guid : null;
    }
    #endregion

    return null;
  }

  /// <summary>
  /// TryExtractAsGuid for command with non-nullable value type property.
  /// </summary>
  public Guid? CommandTryExtractorValueTypeExample() {
    #region COMMAND_TRY_EXTRACTOR_VALUE_TYPE
    /// <summary>
    /// Tries to extract stream ID from __COMMAND_NAME__ as a Guid.
    /// </summary>
    private static global::System.Guid? TryExtractAsGuidFromCommand(__COMMAND_TYPE__ command) {
      var keyString = command.__PROPERTY_NAME__.ToString();
      if (string.IsNullOrWhiteSpace(keyString)) {
        return null;
      }
      return global::System.Guid.TryParse(keyString, out var guid) ? guid : null;
    }
    #endregion

    return null;
  }

  // ========================================
  // EXTRACTOR CLASSES (#2859)
  // ========================================

  /// <summary>
  /// Example showing one nested extractor class of events or commands: dispatch methods over its own types, each
  /// answering whether the class knows the type, its slice of the per-type table, and its types' extractors. A .NET type
  /// holds at most 65,535 methods, so the per-type members are spread across classes of bounded size (#2859).
  /// </summary>
  public void MessageExtractorClassExample() {
    #region MESSAGE_EXTRACTOR_CLASS
    /// <summary>The stream id extractors of a slice of this assembly's message types, most derived first.</summary>
    private static class __CLASS_NAME__ {
      internal static (bool Matched, string StreamId) Resolve(global::Whizbang.Core.__MESSAGE_INTERFACE__ __PARAMETER__) {
        __RESOLVE_CASES__
        return (false, "");
      }

      internal static (bool Matched, global::System.Guid? StreamId) TryResolveAsGuid(global::Whizbang.Core.__MESSAGE_INTERFACE__ __PARAMETER__) {
        __TRY_RESOLVE_CASES__
        return (false, null);
      }

      internal static (bool Matched, (bool ShouldGenerate, bool OnlyIfEmpty) Policy) GetGenerationPolicy(object message) {
        __POLICY_CASES__
        return (false, (false, false));
      }

      internal static bool? SetStreamId(object message, global::System.Guid streamId, global::System.Type? sourceStreamIdType) {
        __SET_CASES__
        return null;
      }

      internal static global::System.Type? GetStreamIdType(global::System.Type messageType) {
        __STREAM_ID_TYPE_CASES__
        return null;
      }

      internal static global::Whizbang.Core.Registry.StreamIdTypeEntry[] TypeEntries() => [
        __TYPE_ENTRIES__
      ];

      __MEMBERS__
    }
    #endregion
  }

  /// <summary>
  /// Example showing one nested extractor class of composites: resolved as Guids through the object-typed dispatch,
  /// typed, and given table entries, but never resolved as text or written.
  /// </summary>
  public void CompositeExtractorClassExample() {
    #region COMPOSITE_EXTRACTOR_CLASS
    /// <summary>The stream id extractors of a slice of this assembly's composites, most derived first.</summary>
    private static class __CLASS_NAME__ {
      internal static (bool Matched, global::System.Guid? StreamId) TryResolveAsGuid(object message) {
        __TRY_RESOLVE_CASES__
        return (false, null);
      }

      internal static global::System.Type? GetStreamIdType(global::System.Type messageType) {
        __STREAM_ID_TYPE_CASES__
        return null;
      }

      internal static global::Whizbang.Core.Registry.StreamIdTypeEntry[] TypeEntries() => [
        __TYPE_ENTRIES__
      ];

      __MEMBERS__
    }
    #endregion
  }
}

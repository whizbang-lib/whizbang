// Template snippets for MessageTypeCatalogGenerator. Embedded, not compiled: each #region is extracted and its
// placeholders replaced. One generated catalog entry is CATALOG_ENTRY, its initializer made of the INIT_* parts the type
// declares, joined with ", ".

namespace Whizbang.Generators.Templates.Snippets;

/// <summary>Snippets for one entry of the generated message type catalog.</summary>
public class MessageTypeCatalogSnippets {

  /// <summary>One element of the catalog array: the type, its CLR name, its kind, its pinned id and its initializer.</summary>
  public void CatalogEntryExample() {
    #region CATALOG_ENTRY
    new(typeof(__TYPE__), "__CLR_TYPE_NAME__", "__KIND__", __PINNED_ID__) { __INITIALIZER__ },
    #endregion
  }

  /// <summary>The initializer parts, each set only when the type declares it.</summary>
  public void InitializerPartsExample() {
    #region INIT_FORMER_NAMES
    FormerNames = new string[] { __VALUE__ }
    #endregion

    #region INIT_EPHEMERAL
    Ephemeral = new global::Whizbang.Core.Attributes.EphemeralInfo(global::Whizbang.Core.Attributes.Destruction.__DESTRUCTION__, global::Whizbang.Core.Attributes.TransientStorage.__STORAGE__, __REWIND_GRACE_SECONDS__, __TTL_SECONDS__)
    #endregion

    #region INIT_FLAG
    __NAME__ = true
    #endregion

    #region INIT_MAX_PAYLOAD_BYTES
    MaxPayloadBytes = __VALUE__L
    #endregion

    #region INIT_SEQUENCE_INTEGRITY
    SequenceIntegrity = __VALUE__
    #endregion

    #region INIT_SEQUENCE_HOLD_MILLISECONDS
    SequenceHoldMilliseconds = __VALUE__
    #endregion

    #region INIT_SEQUENCE_GAP_WAIT_MILLISECONDS
    SequenceGapWaitMilliseconds = __VALUE__
    #endregion

    #region INIT_DEFAULT_ROUTING
    DefaultRouting = __VALUE__
    #endregion

    #region INIT_SETTINGS_HASH
    SettingsHash = "__VALUE__"
    #endregion

    #region INIT_SCHEMA_HASH
    SchemaHash = "__VALUE__"
    #endregion
  }
}

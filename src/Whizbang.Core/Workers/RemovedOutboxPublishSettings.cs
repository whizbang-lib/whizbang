// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

// The settings of the channel-based outbox publisher, removed with it (#3397). A host that still sets one is told so
// at startup, by name, instead of being told only that the key is not read.
//
// The batch size and the dead-letter threshold have a counterpart on the per-stream drain, the only outbox publish
// path. The switch has none on purpose: the removed publisher was off by default and published nothing when on, so
// naming the drain's switch would invite carrying "false" over to the path that publishes. The retry delay has none
// because the drain holds a pass until the transport reports ready.
//
// <docs>operations/configuration/configuration-reference#removed-keys</docs>
// <tests>tests/Whizbang.Core.Tests/Configuration/UnknownConfigurationKeyCheckTests.cs:Removed_ChannelOutboxPublisherTuning_NamesTheDrainSettingAsync</tests>
// <tests>tests/Whizbang.Core.Tests/Configuration/UnknownConfigurationKeyCheckTests.cs:Removed_ChannelOutboxPublisherSwitchAndRetryDelay_HaveNoReplacementAsync</tests>
[assembly: Whizbang.Core.Configuration.RemovedConfigurationKey("Whizbang:Workers:OutboxPublish:Enabled")]
[assembly: Whizbang.Core.Configuration.RemovedConfigurationKey(
  "Whizbang:Workers:OutboxPublish:MaxBulkPublishBatchSize", "Whizbang:Workers:OutboxDrain:MaxPublishBatchSize")]
[assembly: Whizbang.Core.Configuration.RemovedConfigurationKey(
  "Whizbang:Workers:OutboxPublish:MaxOutboxAttempts", "Whizbang:Workers:OutboxDrain:MaxOutboxAttempts")]
[assembly: Whizbang.Core.Configuration.RemovedConfigurationKey("Whizbang:Workers:OutboxPublish:TransportNotReadyRetryDelayMilliseconds")]

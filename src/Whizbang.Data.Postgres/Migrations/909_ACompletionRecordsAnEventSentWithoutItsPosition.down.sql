-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 909_ACompletionRecordsAnEventSentWithoutItsPosition.sql (#2825): the completion that records the events
-- sent without their position goes. complete_outbox_published and wh_complete_outbox_published_fenced were left as they
-- were; published_with_sequence is left as the completions wrote it.

SELECT __SCHEMA__.drop_all_overloads('wh_complete_outbox_published_as_sent');

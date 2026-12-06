-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- The reverse of 963_AKeyCountedTwiceIsRecognized.sql: the function goes. Keys it recorded carried stay recorded.
SELECT __SCHEMA__.drop_all_overloads('wh_resolve_double_counted_slot');

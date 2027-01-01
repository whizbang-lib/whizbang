// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

// #3136: Dapper.AOT generates every Dapper call site in this assembly at build time, replacing Dapper's runtime
// mapper, which emits IL and cannot run under native AOT.
[module: Dapper.DapperAot]

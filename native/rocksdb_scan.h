// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

#pragma once

#include "rocksdb/c.h"

#ifdef __cplusplus
extern "C" {
#endif

// Creates an iterator prepared for a multi-range scan over the [start, limit) ranges, which must
// be in ascending order and must not overlap. Prepare reads the data blocks of all the ranges
// together, with async IO when use_async_io is set and the file system supports it. Seek each
// range start in the given order (SeekToFirst seeks the first one) and step with Next until the
// iterator is not valid; the seek sets the upper bound of its range and the bounds in options are
// ignored. max_prefetch_size caps the data blocks Prepare reads from each table file, in
// compressed bytes, and 0 means no cap; past it the iterator stops with the status
// PrefetchLimitReached. The keys are copied. Destroy with rocksdb_iter_destroy.
extern ROCKSDB_LIBRARY_API rocksdb_iterator_t* rocksdb_net_create_multi_scan_iterator(
    rocksdb_t* db, const rocksdb_readoptions_t* options,
    rocksdb_column_family_handle_t* family, size_t count,
    const rocksdb_slice_t* starts, const rocksdb_slice_t* limits,
    unsigned char use_async_io, uint64_t max_prefetch_size, char** errptr);

// Returns 1 when the iterator stopped because a multi-range scan reached its max_prefetch_size,
// and 0 otherwise, also when it ended for another reason or failed.
extern ROCKSDB_LIBRARY_API unsigned char rocksdb_net_iter_prefetch_limit_reached(
    const rocksdb_iterator_t* iterator);

#ifdef __cplusplus
}
#endif

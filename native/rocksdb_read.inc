// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

#include <cstdlib>
#include <cstring>

#include "rocksdb_read.h"

#if defined(ROCKSDB_IOURING_PRESENT)
// The POSIX file system reads with io_uring (MultiGet, and async reads and multi-range scans with
// async IO) only when the process defines this weak symbol, and a .NET process defines none. It is
// opt-in with ROCKSDB_IO_URING=1, read once, because RocksDB checks it when it creates the file
// system and on each async read. RocksDB still falls back to synchronous reads on a thread where
// io_uring cannot be set up.
extern "C" bool RocksDbIOUringEnable() {
  static const bool enabled = [] {
    const char* value = std::getenv("ROCKSDB_IO_URING");
    return value != nullptr && std::strcmp(value, "1") == 0;
  }();
  return enabled;
}
#endif

extern "C" {

unsigned char rocksdb_net_get_into_buffer_status(
    rocksdb_t* db, const rocksdb_readoptions_t* options,
    rocksdb_column_family_handle_t* family, const char* key, size_t keylen,
    char* buffer, size_t buffer_size, size_t* vallen) {
  *vallen = 0;
  try {
    ColumnFamilyHandle* column_family = family == nullptr
        ? db->rep->DefaultColumnFamily() : family->rep;
    PinnableSlice value;
    Status status = db->rep->Get(options->rep, column_family, Slice(key, keylen), &value);
    if (status.ok()) {
      *vallen = value.size();
      if (value.size() <= buffer_size && value.size() != 0) {
        memcpy(buffer, value.data(), value.size());
      }
      return ROCKSDB_NET_GET_FOUND;
    }
    if (status.IsNotFound()) {
      return ROCKSDB_NET_GET_NOT_FOUND;
    }
    if (status.IsIncomplete()) {
      return ROCKSDB_NET_GET_INCOMPLETE;
    }
    return ROCKSDB_NET_GET_FAILED;
  } catch (...) {
    return ROCKSDB_NET_GET_FAILED;
  }
}

}

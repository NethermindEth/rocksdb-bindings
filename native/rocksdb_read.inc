// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

#include <cstring>
#include <memory>
#include <string>

#include "rocksdb/env.h"
#include "rocksdb/file_system.h"
#include "rocksdb_read.h"

#if defined(ROCKSDB_IOURING_PRESENT)
namespace {

// The POSIX file system reads with io_uring only when the process defines this weak symbol and
// it returns true. RocksDB asks it when it opens a table file (the file then keeps io_uring for
// MultiGet and async reads) and when it reports async IO support. It is true only inside the
// calls of IoUringFileSystem, so a database reads with io_uring only when its options chose it.
thread_local bool io_uring_scope = false;

class IoUringScope {
 public:
  IoUringScope() : previous_(io_uring_scope) { io_uring_scope = true; }
  ~IoUringScope() { io_uring_scope = previous_; }

 private:
  bool previous_;
};

class IoUringFileSystem : public ROCKSDB_NAMESPACE::FileSystemWrapper {
 public:
  using FileSystemWrapper::FileSystemWrapper;

  const char* Name() const override { return "NetIoUringFileSystem"; }

  ROCKSDB_NAMESPACE::IOStatus NewRandomAccessFile(
      const std::string& fname, const ROCKSDB_NAMESPACE::FileOptions& options,
      std::unique_ptr<ROCKSDB_NAMESPACE::FSRandomAccessFile>* result,
      ROCKSDB_NAMESPACE::IODebugContext* dbg) override {
    IoUringScope scope;
    return target()->NewRandomAccessFile(fname, options, result, dbg);
  }

  void SupportedOps(int64_t& supported_ops) override {
    IoUringScope scope;
    target()->SupportedOps(supported_ops);
  }
};

ROCKSDB_NAMESPACE::Env* IoUringEnv() {
  // Never destroyed: a database keeps a bare pointer to its environment.
  static ROCKSDB_NAMESPACE::Env* env =
      ROCKSDB_NAMESPACE::NewCompositeEnv(
          std::make_shared<IoUringFileSystem>(
              ROCKSDB_NAMESPACE::FileSystem::Default()))
          .release();
  return env;
}

}  // namespace

extern "C" bool RocksDbIOUringEnable() { return io_uring_scope; }
#endif

extern "C" void rocksdb_net_options_set_io_uring(rocksdb_options_t* options,
                                                 unsigned char enabled) {
#if defined(ROCKSDB_IOURING_PRESENT)
  if (enabled) {
    options->rep.env = IoUringEnv();
  } else if (options->rep.env == IoUringEnv()) {
    options->rep.env = ROCKSDB_NAMESPACE::Env::Default();
  }
#else
  (void)options;
  (void)enabled;
#endif
}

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

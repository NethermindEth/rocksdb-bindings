// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

#include <memory>
#include <string>
#include <vector>

#include "rocksdb_scan.h"

namespace {

// Owns the range keys and the upper bound that the prepared iterator points into, and moves the
// upper bound to the limit of the range that each seek starts.
class NetMultiScanIterator : public Iterator {
 public:
  NetMultiScanIterator(const rocksdb_readoptions_t* options, size_t count,
                       const rocksdb_slice_t* starts,
                       const rocksdb_slice_t* limits)
      : options_(options->rep) {
    keys_.reserve(count * 2);
    for (size_t i = 0; i < count; ++i) {
      keys_.emplace_back(starts[i].data, starts[i].size);
      keys_.emplace_back(limits[i].data, limits[i].size);
    }
    upper_bound_ = Slice(keys_[1]);
    options_.iterate_upper_bound = &upper_bound_;
    options_.iterate_lower_bound = nullptr;
  }

  Status Open(DB* db, ColumnFamilyHandle* family, bool use_async_io,
              uint64_t max_prefetch_size) {
    ROCKSDB_NAMESPACE::MultiScanArgs args(family->GetComparator());
    args.reserve(keys_.size() / 2);
    for (size_t i = 0; i < keys_.size(); i += 2) {
      args.insert(Slice(keys_[i]), Slice(keys_[i + 1]));
    }
    args.use_async_io = use_async_io;
    args.max_prefetch_size = max_prefetch_size;
    inner_.reset(db->NewIterator(options_, family));
    inner_->Prepare(args);
    return inner_->status();
  }

  bool Valid() const override { return inner_->Valid(); }
  void SeekToFirst() override { Seek(Slice(keys_[0])); }
  void SeekToLast() override { inner_->SeekToLast(); }

  void Seek(const Slice& target) override {
    if (next_ * 2 < keys_.size() && target == Slice(keys_[next_ * 2])) {
      upper_bound_ = Slice(keys_[next_ * 2 + 1]);
      ++next_;
    }
    inner_->Seek(target);
  }

  void SeekForPrev(const Slice& target) override { inner_->SeekForPrev(target); }
  void Next() override { inner_->Next(); }
  void Prev() override { inner_->Prev(); }
  bool PrepareValue() override { return inner_->PrepareValue(); }
  Slice key() const override { return inner_->key(); }
  Slice value() const override { return inner_->value(); }
  Status status() const override { return inner_->status(); }

  Status GetProperty(std::string prop_name, std::string* prop) override {
    return inner_->GetProperty(std::move(prop_name), prop);
  }

 private:
  std::vector<std::string> keys_;
  Slice upper_bound_;
  ReadOptions options_;
  size_t next_ = 0;
  // Declared last so that it is destroyed before the keys and options it points into.
  std::unique_ptr<Iterator> inner_;
};

}  // namespace

extern "C" {

rocksdb_iterator_t* rocksdb_net_create_multi_scan_iterator(
    rocksdb_t* db, const rocksdb_readoptions_t* options,
    rocksdb_column_family_handle_t* family, size_t count,
    const rocksdb_slice_t* starts, const rocksdb_slice_t* limits,
    unsigned char use_async_io, uint64_t max_prefetch_size, char** errptr) {
  try {
    if (count == 0) {
      SaveError(errptr, Status::InvalidArgument("No scan ranges"));
      return nullptr;
    }
    ColumnFamilyHandle* column_family = family == nullptr
        ? db->rep->DefaultColumnFamily() : family->rep;
    auto iterator =
        std::make_unique<NetMultiScanIterator>(options, count, starts, limits);
    Status status = iterator->Open(db->rep, column_family, use_async_io != 0,
                                    max_prefetch_size);
    if (!status.ok()) {
      SaveError(errptr, status);
      return nullptr;
    }
    auto result = std::make_unique<rocksdb_iterator_t>();
    result->rep = iterator.release();
    return result.release();
  } catch (const std::exception& error) {
    try {
      SaveError(errptr, Status::Aborted(error.what()));
    } catch (...) {
    }
    return nullptr;
  } catch (...) {
    return nullptr;
  }
}

unsigned char rocksdb_net_iter_prefetch_limit_reached(
    const rocksdb_iterator_t* iterator) {
  return iterator->rep->status().IsPrefetchLimitReached() ? 1 : 0;
}

}

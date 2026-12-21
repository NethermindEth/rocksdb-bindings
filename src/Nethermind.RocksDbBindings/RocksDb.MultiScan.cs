// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Nethermind.RocksDbBindings;

/// <summary>A key range from <see cref="Start"/> (inclusive) to <see cref="Limit"/> (exclusive).</summary>
public readonly record struct ScanRange(ReadOnlyMemory<byte> Start, ReadOnlyMemory<byte> Limit);

public unsafe sealed partial class RocksDb
{
    /// <summary>
    /// Creates an iterator that scans several key ranges, with the data blocks of all of them read together up front.
    /// </summary>
    /// <remarks>
    /// Seek each range start in order and call <see cref="Iterator.Next"/> until the iterator becomes invalid.
    /// Each seek sets the upper bound to that range's limit. <see cref="Iterator.SeekToFirst"/> starts the first range.
    /// Call <see cref="Iterator.ThrowIfError"/> after each range to detect out-of-order seeks and read failures.
    /// The keys are copied, so the caller may reuse them after the call.
    /// </remarks>
    /// <param name="ranges">The ranges, in ascending order and not overlapping; each start is below its limit.</param>
    /// <param name="cf">The column family; the default one when null.</param>
    /// <param name="readOptions">The read options; their iterate bounds are ignored.</param>
    /// <param name="useAsyncIo">Reads the blocks with async IO where the file system supports it.</param>
    /// <param name="maxPrefetchSize">
    /// Caps the data blocks read up front from each table file, in compressed bytes; 0 means no cap. Past the cap the
    /// iterator stops, <see cref="Iterator.IsPrefetchLimitReached"/> is true and <see cref="Iterator.ThrowIfError"/> throws,
    /// so read the remaining ranges another way.
    /// </param>
    /// <exception cref="ArgumentException"><paramref name="ranges"/> is empty.</exception>
    /// <exception cref="ObjectDisposedException">The database, column family or read options have been disposed.</exception>
    /// <exception cref="OverflowException">The combined key length or number of bounds exceeds <see cref="int.MaxValue"/>.</exception>
    /// <exception cref="RocksDbNativeException">The ranges are not in order, overlap, or the read fails.</exception>
    [SkipLocalsInit]
    public Iterator NewMultiScanIterator(ReadOnlySpan<ScanRange> ranges, IColumnFamilyHandle? cf = null,
        ReadOptions? readOptions = null, bool useAsyncIo = false, ulong maxPrefetchSize = 0)
    {
        if (ranges.IsEmpty) throw new ArgumentException("At least one range is required.", nameof(ranges));

        nint family = cf?.Handle ?? 0;
        if (cf is not null) ObjectDisposedException.ThrowIf(family == 0, cf);

        using HandleLease lease = Lease();
        ReadOptions options = readOptions ?? DefaultReadOptions;
        using HandleLease optionsLease = options.Lease(out nint optionsHandle);

        int sliceCount = checked(ranges.Length * 2);
        int keyBytes = 0;
        foreach (ScanRange range in ranges)
            keyBytes = checked(keyBytes + range.Start.Length + range.Limit.Length);

        byte[]? rentedKeys = null;
        rocksdb_slice_t[]? rentedSlices = null;
        const int MaxStackKeyBytes = 512;
        // Even an empty bound needs a non-null address for the native string constructor.
        Span<byte> keys = keyBytes <= MaxStackKeyBytes
            ? stackalloc byte[Math.Max(1, keyBytes)]
            : (rentedKeys = ArrayPool<byte>.Shared.Rent(keyBytes)).AsSpan(0, keyBytes);
        Span<rocksdb_slice_t> slices = ranges.Length <= StackReadCapacity
            ? stackalloc rocksdb_slice_t[sliceCount]
            : (rentedSlices = ArrayPool<rocksdb_slice_t>.Shared.Rent(sliceCount)).AsSpan(0, sliceCount);
        Span<rocksdb_slice_t> starts = slices[..ranges.Length];
        Span<rocksdb_slice_t> limits = slices[ranges.Length..];

        nint iteratorHandle;
        sbyte* error = null;
        // Keep the key bytes pinned until the native iterator has copied every slice.
        fixed (byte* keysPtr = keys)
        fixed (rocksdb_slice_t* startsPtr = starts)
        fixed (rocksdb_slice_t* limitsPtr = limits)
        {
            Span<byte> remaining = new(keysPtr, keyBytes);
            for (int i = 0; i < ranges.Length; i++)
            {
                starts[i] = Copy(ranges[i].Start.Span, ref remaining);
                limits[i] = Copy(ranges[i].Limit.Span, ref remaining);
            }

            iteratorHandle = NativeCreateMultiScanIterator(RocksDbInterop.Db(NativeHandle),
                RocksDbInterop.ReadOptions(optionsHandle), RocksDbInterop.ColumnFamily(family),
                (nuint)ranges.Length, startsPtr, limitsPtr, RocksDbInterop.Bool(useAsyncIo), maxPrefetchSize, &error);
        }

        if (rentedSlices is not null) ArrayPool<rocksdb_slice_t>.Shared.Return(rentedSlices);
        if (rentedKeys is not null) ArrayPool<byte>.Shared.Return(rentedKeys);
        RocksDbInterop.ThrowIfError(error);
        if (iteratorHandle == 0) throw new InvalidOperationException("Native multi-range scan failed without an error.");

        return new Iterator(iteratorHandle, options, AcquireChildLease());

        static rocksdb_slice_t Copy(ReadOnlySpan<byte> key, ref Span<byte> remaining)
        {
            key.CopyTo(remaining);
            sbyte* data = (sbyte*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(remaining));
            remaining = remaining[key.Length..];
            return new rocksdb_slice_t { data = data, size = (nuint)key.Length };
        }
    }

    [DllImport("rocksdb", EntryPoint = "rocksdb_net_create_multi_scan_iterator", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern nint NativeCreateMultiScanIterator(rocksdb_t* db, rocksdb_readoptions_t* options,
        rocksdb_column_family_handle_t* family, nuint count, rocksdb_slice_t* starts, rocksdb_slice_t* limits,
        byte useAsyncIo, ulong maxPrefetchSize, sbyte** error);
}

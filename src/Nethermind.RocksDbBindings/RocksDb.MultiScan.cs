// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System.Buffers;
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
    /// Seek the start of each range, in the given order, and call <see cref="Iterator.Next"/> until the iterator is not
    /// valid: each seek sets the upper bound to the limit of its range. <see cref="Iterator.SeekToFirst"/> seeks the first
    /// range. A seek to any other key makes the iterator behave like a plain one from then on. The keys are copied, so
    /// the caller may reuse them after the call.
    /// </remarks>
    /// <param name="ranges">The ranges, in ascending order and not overlapping; each start is below its limit.</param>
    /// <param name="cf">The column family; the default one when null.</param>
    /// <param name="readOptions">The read options; their iterate bounds are ignored.</param>
    /// <param name="useAsyncIo">Reads the blocks with async IO where the file system supports it.</param>
    /// <exception cref="ArgumentException"><paramref name="ranges"/> is empty.</exception>
    /// <exception cref="RocksDbNativeException">The ranges are not in order, overlap, or the read fails.</exception>
    public Iterator NewMultiScanIterator(ReadOnlySpan<ScanRange> ranges, IColumnFamilyHandle? cf = null,
        ReadOptions? readOptions = null, bool useAsyncIo = false)
    {
        if (ranges.IsEmpty) throw new ArgumentException("At least one range is required.", nameof(ranges));

        using HandleLease lease = Lease();
        ReadOptions options = readOptions ?? DefaultReadOptions;
        using HandleLease optionsLease = options.Lease(out nint optionsHandle);

        int keyBytes = 0;
        foreach (ScanRange range in ranges) keyBytes += range.Start.Length + range.Limit.Length;

        byte[] keys = ArrayPool<byte>.Shared.Rent(keyBytes);
        rocksdb_slice_t[] slices = ArrayPool<rocksdb_slice_t>.Shared.Rent(ranges.Length * 2);
        try
        {
            nint iteratorHandle;
            fixed (byte* keysPtr = keys)
            fixed (rocksdb_slice_t* slicesPtr = slices)
            {
                int offset = 0;
                for (int i = 0; i < ranges.Length; i++)
                {
                    slicesPtr[i] = Copy(ranges[i].Start.Span, keysPtr, ref offset);
                    slicesPtr[ranges.Length + i] = Copy(ranges[i].Limit.Span, keysPtr, ref offset);
                }

                sbyte* error = null;
                iteratorHandle = NativeCreateMultiScanIterator(RocksDbInterop.Db(NativeHandle),
                    RocksDbInterop.ReadOptions(optionsHandle), cf is null ? null : RocksDbInterop.ColumnFamily(cf.Handle),
                    (nuint)ranges.Length, slicesPtr, slicesPtr + ranges.Length, RocksDbInterop.Bool(useAsyncIo), &error);
                RocksDbInterop.ThrowIfError(error);
            }

            return new Iterator(iteratorHandle, options, AcquireChildLease());
        }
        finally
        {
            ArrayPool<rocksdb_slice_t>.Shared.Return(slices);
            ArrayPool<byte>.Shared.Return(keys);
        }

        static rocksdb_slice_t Copy(ReadOnlySpan<byte> key, byte* keys, ref int offset)
        {
            key.CopyTo(new Span<byte>(keys + offset, key.Length));
            rocksdb_slice_t slice = new() { data = (sbyte*)(keys + offset), size = (nuint)key.Length };
            offset += key.Length;
            return slice;
        }
    }

    [DllImport("rocksdb", EntryPoint = "rocksdb_net_create_multi_scan_iterator", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern nint NativeCreateMultiScanIterator(rocksdb_t* db, rocksdb_readoptions_t* options,
        rocksdb_column_family_handle_t* family, nuint count, rocksdb_slice_t* starts, rocksdb_slice_t* limits,
        byte useAsyncIo, sbyte** error);
}

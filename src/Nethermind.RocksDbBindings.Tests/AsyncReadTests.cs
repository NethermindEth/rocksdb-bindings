// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

using Nethermind.RocksDbBindings.Native;

namespace Nethermind.RocksDbBindings.Tests;

public class AsyncReadTests
{
    [Test]
    public async Task NativeCallback_CompletesOnTheReadExecutorWhenEnabled()
    {
        using TestDatabase database = TestDatabase.Create();
        using ReadOptions options = new();
        using HandleLease dbLease = database.Db.LeaseHandle(out nint db);
        using HandleLease optionsLease = options.Lease(out nint readOptions);
        TaskCompletionSource<int> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        GCHandle context = GCHandle.Alloc(completion);
        nint request = 0;
        int submittingThread = Environment.CurrentManagedThreadId;
        try
        {
            request = SubmitNativeRead(db, readOptions, GCHandle.ToIntPtr(context));
            int completingThread = await completion.Task;
            if (Environment.GetEnvironmentVariable("ROCKSDB_EXPECT_NATIVE_ASYNC") == "1")
                await Assert.That(completingThread).IsNotEqualTo(submittingThread);
        }
        finally
        {
            DestroyNativeRead(request);
            context.Free();
        }
    }

    private static unsafe nint SubmitNativeRead(nint db, nint options, nint context)
    {
        sbyte* key = null;
        nuint length = 0;
        sbyte* error = null;
        rocksdb_net_read_t* request = RocksDbNative.rocksdb_net_read_create(RocksDbInterop.Db(db),
            RocksDbInterop.ReadOptions(options), 1, null, &key, &length, &error);
        RocksDbInterop.ThrowIfError(error);
        RocksDbNative.rocksdb_net_get_async(request, (void*)context, &NativeCompleted);
        return (nint)request;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void NativeCompleted(void* context)
        => ((TaskCompletionSource<int>)GCHandle.FromIntPtr((nint)context).Target!)
            .SetResult(Environment.CurrentManagedThreadId);

    private static unsafe void DestroyNativeRead(nint request)
        => RocksDbNative.rocksdb_net_read_destroy((rocksdb_net_read_t*)request);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GetAsync_DistinguishesMissingEmptyAndBinaryValues(bool flush)
    {
        using TestDatabase database = TestDatabase.Create();
        byte[] key = [0, 255, 1];
        byte[] value = [255, 0, 254];
        database.Db.Put(key, value);
        database.Db.Put([], []);
        if (flush)
        {
            using FlushOptions options = new FlushOptions().SetWaitForFlush(true);
            database.Db.Flush(options);
        }

        await Assert.That(await database.Db.GetAsync(key)).IsEquivalentTo(value, CollectionOrdering.Matching);
        await Assert.That(await database.Db.GetAsync([])).IsNotNull().And.IsEmpty();
        await Assert.That(await database.Db.GetAsync("missing"u8)).IsNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GetAsync_DeserializesValuesAndReturnsDefaultForMissingKeys(bool typed)
    {
        using TestDatabase database = TestDatabase.Create();
        database.Db.Put("key"u8, new byte[] { 42, 0, 0, 0 });
        database.Db.Put("empty"u8, []);
        using FlushOptions options = new FlushOptions().SetWaitForFlush(true);
        database.Db.Flush(options);
        for (int i = 0; i < 32; i++)
        {
            int value = typed
                ? await database.Db.GetAsync<int, Int32Deserializer>("key"u8, default)
                : await database.Db.GetAsync("key"u8, new Int32Deserializer());
            int missing = typed
                ? await database.Db.GetAsync<int, Int32Deserializer>("missing"u8, default)
                : await database.Db.GetAsync("missing"u8, new Int32Deserializer());
            await Assert.That(value).IsEqualTo(42);
            await Assert.That(missing).IsEqualTo(0);
        }
        LengthDeserializer deserializer = new();
        await Assert.That(await database.Db.GetAsync("empty"u8, deserializer)).IsEqualTo("0");
        await Assert.That(await database.Db.GetAsync("missing"u8, deserializer)).IsNull();
        await Assert.That(deserializer.Calls).IsEqualTo(1);
        await Assert.That(async () => await database.Db.GetAsync<int>([], null!))
            .ThrowsExactly<ArgumentNullException>();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GetAsync_KeepsNativeMemoryAliveDuringDeserializationAndReleasesOnCompletion(bool fail)
    {
        using TestDatabase database = TestDatabase.Create();
        database.Db.Put("key"u8, new byte[] { 42, 0, 0, 0 });
        using Snapshot snapshot = database.Db.CreateSnapshot();
        using ReadOptions options = new ReadOptions().SetSnapshot(snapshot);
        ActionDeserializer deserializer = new(() =>
        {
            options.Dispose();
            snapshot.Dispose();
            database.Db.Dispose();
            if (fail)
                throw new FormatException("Invalid value");
        });
        ValueTask<int> read = database.Db.GetAsync("key"u8, deserializer, readOptions: options);
        if (fail)
            await Assert.That(async () => await read).ThrowsExactly<FormatException>();
        else
            await Assert.That(await read).IsEqualTo(42);

        using DbOptions reopenOptions = new();
        using RocksDb reopened = RocksDb.Open(reopenOptions, database.Path);
        await Assert.That(await reopened.GetAsync("key"u8, new ActionDeserializer(() => { }))).IsEqualTo(42);
    }

    [Test]
    public async Task GetAsync_ConcurrentDeserializersKeepTheirOwnState()
    {
        using TestDatabase database = TestDatabase.Create();
        database.Db.Put("key"u8, new byte[] { 42, 0, 0, 0 });
        for (int round = 0; round < 4; round++)
        {
            Task<int>[] reads = new Task<int>[128];
            for (int i = 0; i < reads.Length; i++)
                reads[i] = database.Db.GetAsync<int, Int32Deserializer>("key"u8, new(i)).AsTask();
            int[] results = await Task.WhenAll(reads);
            for (int i = 0; i < results.Length; i++)
                await Assert.That(results[i]).IsEqualTo(42 + i);
        }
    }

    [Test]
    public async Task GetAsync_ReleasesNativeResourcesBeforeResultIsConsumed()
    {
        using TestDatabase database = TestDatabase.Create();
        database.Db.Put("key"u8, new byte[] { 42, 0, 0, 0 });
        ValueTask<int> read = database.Db.GetAsync<int, Int32Deserializer>("key"u8, default);
        while (!read.IsCompleted)
            await Task.Yield();
        database.Db.Dispose();
        using DbOptions options = new();
        using RocksDb reopened = RocksDb.Open(options, database.Path);
        await Assert.That(await read).IsEqualTo(42);
    }

    private readonly struct Int32Deserializer(int offset) : ISpanDeserializer<int>
    {
        public int Deserialize(ReadOnlySpan<byte> buffer) => BinaryPrimitives.ReadInt32LittleEndian(buffer) + offset;
    }

    private sealed class LengthDeserializer : ISpanDeserializer<string>
    {
        internal int Calls { get; private set; }

        public string Deserialize(ReadOnlySpan<byte> buffer)
        {
            Calls++;
            return buffer.Length.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private sealed class ActionDeserializer(Action action) : ISpanDeserializer<int>
    {
        public int Deserialize(ReadOnlySpan<byte> buffer)
        {
            action();
            return BinaryPrimitives.ReadInt32LittleEndian(buffer);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MultiGetAsync_PreservesOrderDuplicatesAndColumnFamilies(bool flush)
    {
        using DbOptions options = new DbOptions().SetCreateIfMissing().SetCreateMissingColumnFamilies();
        using ColumnFamilyOptions familyOptions = new();
        using TestDatabase database = TestDatabase.Create(options, new ColumnFamilies { { "blocks", familyOptions } });
        IColumnFamilyHandle blocks = database.Db.GetColumnFamily("blocks");
        IColumnFamilyHandle defaultFamily = database.Db.GetDefaultColumnFamily();
        byte[] key = [0, 255];
        database.Db.Put(key, "default"u8);
        database.Db.Put(key, "block"u8, blocks);
        database.Db.Put([], []);
        if (flush)
        {
            using FlushOptions flushOptions = new FlushOptions().SetWaitForFlush(true);
            database.Db.Flush(flushOptions);
            database.Db.Flush(flushOptions, blocks);
        }

        KeyValuePair<byte[], byte[]?>[] values = await database.Db.MultiGetAsync([key, [], key, "missing"u8.ToArray(), key],
            [blocks, defaultFamily, defaultFamily, blocks, blocks]);

        await Assert.That(values.Length).IsEqualTo(5);
        await Assert.That(values[0].Value).IsEquivalentTo("block"u8.ToArray(), CollectionOrdering.Matching);
        await Assert.That(values[1].Value).IsNotNull().And.IsEmpty();
        await Assert.That(values[2].Value).IsEquivalentTo("default"u8.ToArray(), CollectionOrdering.Matching);
        await Assert.That(values[3].Value).IsNull();
        await Assert.That(values[4].Value).IsEquivalentTo("block"u8.ToArray(), CollectionOrdering.Matching);
        await Assert.That(values[0].Key).IsEquivalentTo(key, CollectionOrdering.Matching);
        await Assert.That(await database.Db.GetAsync(key, blocks)).IsEquivalentTo("block"u8.ToArray(), CollectionOrdering.Matching);
    }

    /// <remarks>
    /// Distinct keys of different lengths, a short one after a longer one with the same prefix: each slice into the
    /// request's single key buffer has to start where its own key starts.
    /// </remarks>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MultiGetAsync_DistinctKeysOfDifferentLengths_ReturnsEachKeysOwnValue(bool flush)
    {
        using TestDatabase database = TestDatabase.Create();
        byte[][] keys = ["ab"u8.ToArray(), "a"u8.ToArray(), "abc"u8.ToArray(), [], "b"u8.ToArray()];
        for (int i = 0; i < keys.Length; i++)
            database.Db.Put(keys[i], [(byte)(i + 1)]);
        if (flush)
        {
            using FlushOptions flushOptions = new FlushOptions().SetWaitForFlush(true);
            database.Db.Flush(flushOptions);
        }

        KeyValuePair<byte[], byte[]?>[] values = await database.Db.MultiGetAsync(keys);

        using (Assert.Multiple())
        {
            for (int i = 0; i < keys.Length; i++)
                await Assert.That(values[i].Value).IsEquivalentTo(new[] { (byte)(i + 1) }, CollectionOrdering.Matching);
        }
    }

    /// <remarks>
    /// Scenario:
    /// 1. Write 256 keys, enough for several data blocks, to one column family, flush and close.
    /// 2. Reopen with an empty block cache, so a cache-tier probe of the last key needs the file.
    /// 3. Prefetch every key plus one absent key through that column family.
    /// 4. The first and the last key are now served from the cache, and the absent key is no error.
    /// </remarks>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PrefetchAsync_KeysOnlyInTheFile_BringsTheFirstAndLastKeyIntoTheCache(bool namedFamily)
    {
        using TempDirectory directory = new();
        string path = directory.Reserve("db");
        byte[] keys = FixedKeys(256);
        using (RocksDb writer = OpenFamilies(path, cache: null))
        {
            IColumnFamilyHandle family = namedFamily ? writer.GetColumnFamily("blocks") : writer.GetDefaultColumnFamily();
            for (int i = 0; i < 256; i++)
                writer.Put(keys.AsSpan(i * PrefetchKeyLength, PrefetchKeyLength), new byte[100], family);
            using FlushOptions flushOptions = new FlushOptions().SetWaitForFlush(true);
            writer.Flush(flushOptions, family);
        }
        using Cache cache = Cache.CreateLru(8UL << 20);
        using RocksDb db = OpenFamilies(path, cache);
        IColumnFamilyHandle? readFamily = namedFamily ? db.GetColumnFamily("blocks") : null;
        using ReadOptions cacheOnly = new ReadOptions().SetReadTier(1);
        byte[] first = keys[..PrefetchKeyLength];
        byte[] last = keys[(255 * PrefetchKeyLength)..];
        byte[] prefetched = [.. keys, .. FixedKeys(257).AsSpan(256 * PrefetchKeyLength)];
        // Precondition: before the prefetch the last key is only in the file.
        await Assert.That(db.TryGet(last, [], out _, readFamily, cacheOnly)).IsEqualTo(GetResult.Incomplete);

        await db.PrefetchAsync(prefetched, PrefetchKeyLength, readFamily);

        using (Assert.Multiple())
        {
            await Assert.That(db.TryGet(first, [], out _, readFamily, cacheOnly)).IsEqualTo(GetResult.Found);
            await Assert.That(db.TryGet(last, [], out _, readFamily, cacheOnly)).IsEqualTo(GetResult.Found);
        }
    }

    /// <remarks>
    /// MultiGetAsync does not honour the cache read tier (a flushed value is read from the file even at tier 1), so
    /// the read error comes from a corrupt data block instead: the file's first block fails its checksum. The file is
    /// changed while the database is closed.
    /// </remarks>
    [Test]
    public async Task PrefetchAsync_CorruptDataBlock_FaultsWithTheReadError()
    {
        using TempDirectory directory = new();
        string path = directory.Reserve("db");
        byte[] keys = FixedKeys(2);
        using (RocksDb writer = OpenFamilies(path, cache: null))
        {
            writer.Put(keys.AsSpan(0, PrefetchKeyLength), new byte[256]);
            using FlushOptions flushOptions = new FlushOptions().SetWaitForFlush(true);
            writer.Flush(flushOptions);
        }
        using (FileStream stream = new(Directory.GetFiles(path, "*.sst").Single(), FileMode.Open, FileAccess.Write))
        {
            stream.Position = 8;
            stream.Write([0xDE, 0xAD, 0xBE, 0xEF, 0xDE, 0xAD, 0xBE, 0xEF]);
        }
        using RocksDb db = OpenFamilies(path, cache: null);

        await Assert.That(async () => await db.PrefetchAsync(keys, PrefetchKeyLength)).Throws<RocksDbException>();
    }

    [Test]
    public async Task PrefetchAsync_ValidatesInputsAndAcceptsEmptyBatches()
    {
        using TestDatabase database = TestDatabase.Create();
        await Assert.That(database.Db.PrefetchAsync([], PrefetchKeyLength).IsCompletedSuccessfully).IsTrue();
        await Assert.That(() => database.Db.PrefetchAsync(new byte[4], 0)).ThrowsExactly<ArgumentOutOfRangeException>();
        await Assert.That(() => database.Db.PrefetchAsync(new byte[5], 2)).ThrowsExactly<ArgumentException>();
        await Assert.That(() => database.Db.PrefetchAsync(new byte[PrefetchKeyLength], PrefetchKeyLength, new ColumnFamilyHandleInternal(0)))
            .ThrowsExactly<ObjectDisposedException>();
        using ReadOptions options = new();
        options.Dispose();
        await Assert.That(() => database.Db.PrefetchAsync([], PrefetchKeyLength, readOptions: options)).ThrowsExactly<ObjectDisposedException>();
        database.Db.Dispose();
        await Assert.That(() => database.Db.PrefetchAsync([], PrefetchKeyLength)).ThrowsExactly<ObjectDisposedException>();
    }

    [Test]
    public async Task PrefetchAsync_SurvivesDisposalOfDatabaseAndOptions()
    {
        using TestDatabase database = TestDatabase.Create();
        byte[] keys = FixedKeys(8);
        database.Db.Put(keys.AsSpan(0, PrefetchKeyLength), "value"u8);
        ReadOptions options = new();

        Task prefetch = database.Db.PrefetchAsync(keys, PrefetchKeyLength, readOptions: options);
        options.Dispose();
        database.Db.Dispose();

        await Assert.That(async () => await prefetch).ThrowsNothing();
    }

    /// <remarks>
    /// An idle read executor thread sleeps in <c>io_uring_enter</c>. Linux counts that sleep as iowait and IO
    /// pressure, about one core per thread although no read is in flight, unless the call carries
    /// <c>IORING_ENTER_NO_IOWAIT</c>. Those counters are machine-wide and noisy, so this reads the flags of the
    /// sleeping call instead.
    /// Scenario:
    /// 1. Skip unless this kernel has io_uring with <c>IORING_FEAT_NO_IOWAIT</c> (Linux 6.15).
    /// 2. Run one prefetch, which needs the executor thread.
    /// 3. The thread is then seen sleeping in <c>io_uring_enter</c>, and every such call has the flag.
    /// </remarks>
    [Test]
    public async Task IdleReadExecutorThread_SleepsWithoutIoWait()
    {
        Skip.Unless(KernelHasIoUringNoIoWait(), "Needs io_uring with IORING_FEAT_NO_IOWAIT (Linux 6.15)");
        using TestDatabase database = TestDatabase.Create();
        byte[] keys = FixedKeys(8);
        database.Db.Put(keys.AsSpan(0, PrefetchKeyLength), "value"u8);

        await database.Db.PrefetchAsync(keys, PrefetchKeyLength);

        List<uint> enterFlags = [];
        bool usingLibevent = false;
        for (int attempt = 0; attempt < 100 && enterFlags.Count == 0 && !usingLibevent; attempt++)
        {
            await Task.Delay(50);
            enterFlags = ReadExecutorIoUringEnterFlags(out usingLibevent);
        }
        // Folly can fall back even if the small feature probe succeeded, e.g. under a locked-memory limit.
        Skip.When(usingLibevent && enterFlags.Count == 0, "Read executor fell back to libevent");
        const uint noIoWait = 1 << 7;
        using (Assert.Multiple())
        {
            await Assert.That(enterFlags).IsNotEmpty();
            foreach (uint flags in enterFlags)
                await Assert.That(flags & noIoWait).IsEqualTo(noIoWait);
        }
    }

    /// <summary>The flags argument of every read executor thread currently inside <c>io_uring_enter</c>.</summary>
    private static List<uint> ReadExecutorIoUringEnterFlags(out bool usingLibevent)
    {
        usingLibevent = false;
        List<uint> result = [];
        foreach (string thread in Directory.GetDirectories("/proc/self/task"))
        {
            try
            {
                // The kernel keeps 15 characters of "RocksDBAsyncRead<n>".
                if (!File.ReadAllText($"{thread}/comm").StartsWith("RocksDBAsyncRea", StringComparison.Ordinal))
                    continue;
                // "<number> <six arguments> <stack pointer> <program counter>" while inside a system call.
                string[] call = File.ReadAllText($"{thread}/syscall").Split(' ');
                if (call[0] == IoUringEnter)
                    result.Add(Convert.ToUInt32(call[4], 16));
                // glibc implements epoll_wait with epoll_pwait on arm64.
                else if (call[0] == (RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "22" : "232"))
                    usingLibevent = true;
            }
            catch (IOException)
            {
                // The thread exited between the listing and the read.
            }
        }
        return result;
    }

    private static unsafe bool KernelHasIoUringNoIoWait()
    {
        if (!OperatingSystem.IsLinux())
            return false;
        // struct io_uring_params: 120 bytes, features is its sixth 32-bit field.
        uint* parameters = stackalloc uint[30];
        new Span<uint>(parameters, 30).Clear();
        using SafeFileHandle ring = new(syscall(IoUringSetup, 1, parameters), ownsHandle: true);
        const uint featNoIoWait = 1 << 17;
        return !ring.IsInvalid && (parameters[5] & featNoIoWait) != 0;
    }

    // The io_uring system calls have the same numbers on every Linux architecture .NET supports.
    private const int IoUringSetup = 425;
    private const string IoUringEnter = "426";

    [DllImport("libc")]
    private static extern unsafe nint syscall(nint number, nint entries, uint* parameters);

    [Test]
    public async Task Reads_SurviveDisposalOfDatabaseOptionsAndSnapshot()
    {
        using TestDatabase database = TestDatabase.Create();
        byte[] key = [1];
        database.Db.Put(key, "old"u8);
        using Snapshot snapshot = database.Db.CreateSnapshot();
        using ReadOptions options = new ReadOptions().SetSnapshot(snapshot);
        database.Db.Put(key, "new"u8);

        Task<byte[]?>[] reads = Enumerable.Range(0, 128)
            .Select(_ => database.Db.GetAsync(key, readOptions: options).AsTask()).ToArray();
        ValueTask<KeyValuePair<byte[], byte[]?>[]> batch = database.Db.MultiGetAsync([key, key], readOptions: options);
        options.Dispose();
        snapshot.Dispose();
        database.Db.Dispose();

        foreach (byte[]? value in await Task.WhenAll(reads))
            await Assert.That(value).IsEquivalentTo("old"u8.ToArray(), CollectionOrdering.Matching);
        foreach (KeyValuePair<byte[], byte[]?> pair in await batch)
            await Assert.That(pair.Value).IsEquivalentTo("old"u8.ToArray(), CollectionOrdering.Matching);

        // All operation leases must have been released before completion.
        using DbOptions reopenOptions = new();
        using RocksDb reopened = RocksDb.Open(reopenOptions, database.Path);
        await Assert.That(reopened.Get(key)).IsEquivalentTo("new"u8.ToArray(), CollectionOrdering.Matching);
    }

    [Test]
    public async Task MultiGetAsync_CopiesSubmittedKeys()
    {
        using TestDatabase database = TestDatabase.Create();
        byte[] key = [1];
        database.Db.Put(key, [2]);
        byte[][] keys = [key];
        ValueTask<KeyValuePair<byte[], byte[]?>[]> read = database.Db.MultiGetAsync(keys);
        key[0] = 3;
        keys[0] = [4];

        KeyValuePair<byte[], byte[]?>[] result = await read;
        await Assert.That(result[0].Key).IsEquivalentTo(new byte[] { 1 }, CollectionOrdering.Matching);
        await Assert.That(result[0].Value).IsEquivalentTo(new byte[] { 2 }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task ReadError_FaultsSingleAndBatchReads()
    {
        using TestDatabase database = TestDatabase.Create();
        database.Db.Put("key"u8, "value"u8);
        using ReadOptions options = new();
        using PinnedGCHandle<byte[]> timestamp = new(new byte[1]);
        SetTimestamp(options, timestamp);

        await Assert.That(async () => await database.Db.GetAsync("key"u8, readOptions: options))
            .Throws<RocksDbException>();
        await Assert.That(async () => await database.Db.GetAsync<int, Int32Deserializer>("key"u8, default, readOptions: options))
            .Throws<RocksDbException>();
        await Assert.That(async () => await database.Db.MultiGetAsync(["key"u8.ToArray()], readOptions: options))
            .Throws<RocksDbException>();
    }

    private static unsafe void SetTimestamp(ReadOptions options, PinnedGCHandle<byte[]> timestamp)
    {
        using HandleLease lease = options.Lease(out nint handle);
        // The default comparator does not accept a read timestamp.
        RocksDbNative.rocksdb_readoptions_set_timestamp(RocksDbInterop.ReadOptions(handle),
            (sbyte*)timestamp.GetAddressOfArrayData(), 1);
    }

    [Test]
    public async Task MultiGetAsync_ValidatesInputsAndAcceptsEmptyBatches()
    {
        using TestDatabase database = TestDatabase.Create();
        await Assert.That(await database.Db.MultiGetAsync([])).IsEmpty();
        await Assert.That(async () => await database.Db.MultiGetAsync(null!)).ThrowsExactly<ArgumentNullException>();
        await Assert.That(async () => await database.Db.MultiGetAsync([null!])).ThrowsExactly<ArgumentException>();
        await Assert.That(async () => await database.Db.MultiGetAsync([[]], [])).ThrowsExactly<ArgumentException>();
        using ReadOptions options = new();
        options.Dispose();
        await Assert.That(async () => await database.Db.GetAsync([], readOptions: options)).ThrowsExactly<ObjectDisposedException>();
        database.Db.Dispose();
        await Assert.That(async () => await database.Db.GetAsync([])).ThrowsExactly<ObjectDisposedException>();
        await Assert.That(async () => await database.Db.MultiGetAsync([])).ThrowsExactly<ObjectDisposedException>();
    }

    private const int PrefetchKeyLength = 32;

    /// <summary>Opens the default and a "blocks" column family, both reading through <paramref name="cache"/> or none.</summary>
    private static RocksDb OpenFamilies(string path, Cache? cache)
    {
        BlockBasedTableOptions table = cache is null
            ? new BlockBasedTableOptions().SetNoBlockCache(true)
            : new BlockBasedTableOptions().SetBlockCache(cache);
        using ColumnFamilyOptions defaultOptions = new ColumnFamilyOptions().SetBlockBasedTableFactory(table);
        using ColumnFamilyOptions blocksOptions = new ColumnFamilyOptions().SetBlockBasedTableFactory(table);
        using DbOptions options = new DbOptions().SetCreateIfMissing().SetCreateMissingColumnFamilies();
        return RocksDb.Open(options, path, new ColumnFamilies(defaultOptions) { { "blocks", blocksOptions } });
    }

    private static byte[] FixedKeys(int count)
    {
        byte[] keys = new byte[count * PrefetchKeyLength];
        for (int i = 0; i < count; i++)
            BinaryPrimitives.WriteInt32BigEndian(keys.AsSpan(i * PrefetchKeyLength), i + 1);
        return keys;
    }
}

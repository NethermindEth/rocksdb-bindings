// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System.Text;

namespace Nethermind.RocksDbBindings.Tests;

public class MultiScanTests
{
    private static ScanRange Range(string start, string limit) =>
        new(Encoding.UTF8.GetBytes(start), Encoding.UTF8.GetBytes(limit));

    /// <summary>A database holding the keys <c>a</c> to <c>j</c>, optionally flushed to a table file.</summary>
    private static TestDatabase Alphabet(bool flush, bool ioUring = false)
    {
        TestDatabase database = TestDatabase.Create(new DbOptions().SetCreateIfMissing().SetIoUring(ioUring));
        foreach (char key in "abcdefghij")
            database.Db.Put(key.ToString(), char.ToUpperInvariant(key).ToString());

        if (flush)
        {
            using FlushOptions options = new FlushOptions().SetWaitForFlush(true);
            database.Db.Flush(options);
        }

        return database;
    }

    [Test]
    [Arguments(false, false, false)]
    [Arguments(false, true, false)]
    [Arguments(true, false, false)]
    [Arguments(true, true, false)]
    [Arguments(true, false, true)]
    [Arguments(true, true, true)]
    public async Task EachSeek_YieldsOnlyItsRange(bool flush, bool useAsyncIo, bool ioUring)
    {
        using TestDatabase database = Alphabet(flush, ioUring);
        ScanRange[] ranges = [Range("", "a"), Range("b", "d"), Range("d", "e"), Range("g", "z")];
        using Iterator iterator = database.Db.NewMultiScanIterator(ranges, useAsyncIo: useAsyncIo);

        List<string> scans = [];
        foreach (ScanRange range in ranges)
        {
            StringBuilder scan = new();
            for (iterator.Seek(range.Start.Span); iterator.Valid(); iterator.Next())
                scan.Append(iterator.StringKey()).Append(iterator.StringValue());
            iterator.ThrowIfError();
            scans.Add(scan.ToString());
        }

        await Assert.That(scans).IsEquivalentTo(new[] { "", "bBcC", "dD", "gGhHiIjJ" }, CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MultiGet_ReadsTableFilesWithOrWithoutIoUring(bool ioUring)
    {
        using TestDatabase database = Alphabet(flush: true, ioUring);

        KeyValuePair<byte[], byte[]?>[] results = database.Db.MultiGet(["b"u8.ToArray(), "x"u8.ToArray(), "j"u8.ToArray()]);

        using (Assert.Multiple())
        {
            await Assert.That(results[0].Value).IsEquivalentTo("B"u8.ToArray(), CollectionOrdering.Matching);
            await Assert.That(results[1].Value).IsNull();
            await Assert.That(results[2].Value).IsEquivalentTo("J"u8.ToArray(), CollectionOrdering.Matching);
        }
    }

    [Test]
    [Arguments(0UL, false)]
    [Arguments(4096UL, true)]
    public async Task MaxPrefetchSize_StopsTheScanPastTheCap(ulong maxPrefetchSize, bool stops)
    {
        using TestDatabase database = TestDatabase.Create();
        byte[] value = new byte[256];
        for (int i = 0; i < 2000; i++)
            database.Db.Put(Encoding.UTF8.GetBytes($"k{i:D5}"), value);
        using (FlushOptions flush = new FlushOptions().SetWaitForFlush(true))
            database.Db.Flush(flush);

        using Iterator iterator = database.Db.NewMultiScanIterator([Range("k", "l")], maxPrefetchSize: maxPrefetchSize);
        int keys = 0;
        for (iterator.SeekToFirst(); iterator.Valid(); iterator.Next())
            keys++;

        await Assert.That(iterator.IsPrefetchLimitReached).IsEqualTo(stops);
        if (stops)
        {
            await Assert.That(keys).IsLessThan(2000);
            await Assert.That(iterator.ThrowIfError).ThrowsExactly<RocksDbNativeException>();
        }
        else
        {
            await Assert.That(keys).IsEqualTo(2000);
        }
    }

    [Test]
    public async Task SeekToFirst_SeeksTheFirstRange()
    {
        using TestDatabase database = Alphabet(flush: true);
        using ReadOptions options = new ReadOptions().SetIterateBounds("f"u8, "h"u8);
        byte[] bounds = "ce"u8.ToArray();
        ScanRange range = new(bounds.AsMemory(0, 1), bounds.AsMemory(1));
        using Iterator iterator = database.Db.NewMultiScanIterator([range], readOptions: options, useAsyncIo: true);
        Array.Fill(bounds, (byte)'z');

        List<string> keys = [];
        for (iterator.SeekToFirst(); iterator.Valid(); iterator.Next())
            keys.Add(iterator.StringKey());
        iterator.ThrowIfError();

        await Assert.That(keys).IsEquivalentTo(new[] { "c", "d" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task ManyRanges_KeepStartsAndLimitsPaired()
    {
        using TestDatabase database = TestDatabase.Create();
        string[] expected = new string[257];
        ScanRange[] ranges = new ScanRange[expected.Length];
        for (int i = 0; i < ranges.Length; i++)
        {
            string key = $"{i:D3}";
            expected[i] = key;
            ranges[i] = Range(key, key + "!");
            database.Db.Put(key, key);
        }

        using Iterator iterator = database.Db.NewMultiScanIterator(ranges);
        List<string> keys = [];
        foreach (ScanRange range in ranges)
        {
            for (iterator.Seek(range.Start.Span); iterator.Valid(); iterator.Next())
                keys.Add(iterator.StringKey());
            iterator.ThrowIfError();
        }

        await Assert.That(keys).IsEquivalentTo(expected, CollectionOrdering.Matching);
    }

    [Test]
    public async Task OutOfOrderSeek_ReportsAnError()
    {
        using TestDatabase database = Alphabet(flush: false);
        using Iterator iterator = database.Db.NewMultiScanIterator([Range("a", "c"), Range("d", "f")]);

        iterator.Seek("d"u8);

        await Assert.That(iterator.ThrowIfError).ThrowsExactly<RocksDbNativeException>();
    }

    [Test]
    public async Task DisposedColumnFamily_Throws()
    {
        using TestDatabase database = Alphabet(flush: false);
        using ColumnFamilyHandleInternal family = new(0);

        await Assert.That(() =>
        {
            using Iterator iterator = database.Db.NewMultiScanIterator([Range("a", "c")], family);
        }).ThrowsExactly<ObjectDisposedException>();
    }

    [Test]
    public async Task CombinedKeyLengthExceedsInt32_ThrowsBeforeCopying()
    {
        using TestDatabase database = TestDatabase.Create();
        byte[] key = new byte[1 << 20];
        ScanRange[] ranges = new ScanRange[1024];
        Array.Fill(ranges, new ScanRange(key, key));

        await Assert.That(() => database.Db.NewMultiScanIterator(ranges)).ThrowsExactly<OverflowException>();
    }

    [Test]
    [Arguments("", "", "c", "f")]
    [Arguments("a", "d", "c", "f")]
    [Arguments("c", "f", "a", "b")]
    public async Task InvalidRanges_Throw(string start, string limit, string nextStart, string nextLimit)
    {
        using TestDatabase database = Alphabet(flush: false);

        await Assert.That(() => database.Db.NewMultiScanIterator([Range(start, limit), Range(nextStart, nextLimit)]))
            .ThrowsExactly<RocksDbNativeException>();
    }

    [Test]
    public async Task NoRanges_Throw()
    {
        using TestDatabase database = Alphabet(flush: false);

        await Assert.That(() => database.Db.NewMultiScanIterator([]))
            .ThrowsExactly<ArgumentException>();
    }
}

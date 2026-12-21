// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System.Text;

namespace Nethermind.RocksDbBindings.Tests;

public class MultiScanTests
{
    private static ScanRange Range(string start, string limit) =>
        new(Encoding.UTF8.GetBytes(start), Encoding.UTF8.GetBytes(limit));

    /// <summary>A database holding the keys <c>a</c> to <c>j</c>, optionally flushed to a table file.</summary>
    private static TestDatabase Alphabet(bool flush)
    {
        TestDatabase database = TestDatabase.Create();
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
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task EachSeek_YieldsOnlyItsRange(bool flush, bool useAsyncIo)
    {
        using TestDatabase database = Alphabet(flush);
        ScanRange[] ranges = [Range("b", "d"), Range("d", "e"), Range("g", "z")];
        using Iterator iterator = database.Db.NewMultiScanIterator(ranges, useAsyncIo: useAsyncIo);

        List<string> scans = [];
        foreach (ScanRange range in ranges)
        {
            StringBuilder scan = new();
            for (iterator.Seek(range.Start.Span); iterator.Valid(); iterator.Next())
                scan.Append(iterator.StringKey()).Append(iterator.StringValue());
            scans.Add(scan.ToString());
        }

        await Assert.That(scans).IsEquivalentTo(new[] { "bBcC", "dD", "gGhHiIjJ" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task SeekToFirst_SeeksTheFirstRange()
    {
        using TestDatabase database = Alphabet(flush: true);
        using Iterator iterator = database.Db.NewMultiScanIterator([Range("c", "e")], useAsyncIo: true);

        List<string> keys = [];
        for (iterator.SeekToFirst(); iterator.Valid(); iterator.Next())
            keys.Add(iterator.StringKey());

        await Assert.That(keys).IsEquivalentTo(new[] { "c", "d" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task OverlappingRanges_Throw()
    {
        using TestDatabase database = Alphabet(flush: false);

        await Assert.That(() => database.Db.NewMultiScanIterator([Range("a", "d"), Range("c", "f")]))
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

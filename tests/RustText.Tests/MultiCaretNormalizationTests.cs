using System.Reflection;
using RustText.Demo.Editor;
using Xunit;

namespace RustText.Tests;

public sealed class MultiCaretNormalizationTests
{
    private static readonly Func<IReadOnlyList<CaretRange>, int, (CaretRange[] Ranges, int PrimaryIndex)> Normalize =
        typeof(MultiCaretEditing).GetMethod("Normalize", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<IReadOnlyList<CaretRange>, int, (CaretRange[], int)>>();

    [Fact]
    public void AdjacentSelectionsStaySeparateAndABoundaryCaretJoinsTheEarlierSelection()
    {
        AssertResult([new(0, 2), new(4, 2)], 1, [new(0, 2), new(4, 2)], 1);
        AssertResult([new(0, 2), new(2, 2), new(4, 2)], 2, [new(0, 2), new(4, 2)], 1);
        AssertResult([new(3, 3), new(3, 3)], 1, [new(3, 3)], 0);
    }

    [Fact]
    public void EqualSortKeysPreserveDirectionOnBothNormalizationPaths()
    {
        CaretRange backward = new(6, 2), forward = new(2, 6), separate = new(9, 9);
        // The first of two tied ranges supplies the direction unless the other is primary.
        AssertResult([backward, forward, separate], 2, [backward, separate], 1);
        AssertResult([separate, backward, forward], 0, [backward, separate], 1);
        AssertResult([backward, forward, separate], 1, [forward, separate], 0);
        AssertResult([separate, backward, forward], 2, [forward, separate], 0);
    }

    [Fact]
    public void OverlapKeepsThePrimaryDirectionAndPrimaryPositionAfterSorting()
    {
        AssertResult([new(0, 5), new(7, 3), new(7, 7), new(9, 10)], 1,
            [new(7, 0), new(9, 10)], 0);
        AssertResult([new(9, 10), new(0, 5), new(2, 0)], 2,
            [new(5, 0), new(9, 10)], 0);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(100)]
    [InlineData(1000)]
    [InlineData(10000)]
    public void OrderedDisjointRangesKeepEveryDirectionAndOwnTheirStorage(int count)
    {
        var input = Enumerable.Range(0, count).Select(index => index % 2 == 0
            ? new CaretRange(index * 4, index * 4 + 2)
            : new CaretRange(index * 4 + 2, index * 4)).ToArray();
        var original = input.ToArray();
        var result = Normalize(Array.AsReadOnly(input), count / 2);
        Assert.Equal(original, result.Ranges);
        Assert.Equal(count / 2, result.PrimaryIndex);
        input[0] = new(999999, 999999);
        Assert.Equal(original, result.Ranges);
    }

    [Fact]
    public void AdjacentSelectionsAndIsolatedCaretsDoNotBorrowTheInputArray()
    {
        CaretRange[] input = [new(0, 0), new(1, 3), new(6, 3), new(8, 8)];
        var result = Normalize(input, 2);
        input[2] = new(0, 0);

        Assert.Equal(new CaretRange[] { new(0, 0), new(1, 3), new(6, 3), new(8, 8) }, result.Ranges);
        Assert.Equal(2, result.PrimaryIndex);
    }

    [Fact]
    public void DuplicateCaretsDoNotHideALaterInversion()
    {
        AssertResult([new(1, 1), new(4, 4), new(4, 4), new(8, 9), new(7, 4)], 4,
            [new(1, 1), new(7, 4), new(8, 9)], 1);
    }

    [Fact]
    public void RandomAndOrderedInputsMatchThePreviousStableNormalization()
    {
        var random = new Random(157);
        for (var trial = 0; trial < 2000; trial++)
        {
            var input = Enumerable.Range(0, random.Next(1, 130))
                .Select(_ => new CaretRange(random.Next(160), random.Next(160))).ToArray();
            if (trial % 3 == 0) input = input.OrderBy(range => range.Start).ThenBy(range => range.End).ToArray();
            else if (trial % 3 == 1) Array.Reverse(input);
            var primary = random.Next(input.Length);
            var expected = PreviousNormalize(input, primary);
            var original = input.ToArray();
            AssertResult(input, primary, expected.Ranges, expected.PrimaryIndex);
            Assert.Equal(original, input);
        }
    }

    private static void AssertResult(CaretRange[] input, int primary, CaretRange[] expected, int expectedPrimary)
    {
        var actual = Normalize(input, primary);
        Assert.Equal(expected, actual.Ranges);
        Assert.Equal(expectedPrimary, actual.PrimaryIndex);
    }

    // Frozen reference from 99cf1dd: differential coverage includes equal sort keys and reverse selections.
    private static (CaretRange[] Ranges, int PrimaryIndex) PreviousNormalize(IReadOnlyList<CaretRange> ranges, int primaryIndex)
    {
        var primary = ranges[primaryIndex];
        var normalized = new List<CaretRange>(ranges.Count);
        foreach (var range in ranges.OrderBy(range => range.Start).ThenBy(range => range.End))
        {
            if (normalized.Count == 0)
            {
                normalized.Add(range);
                continue;
            }
            var previous = normalized[^1];
            if (range.Start > previous.End || range.Start == previous.End && previous.Length > 0 && range.Length > 0)
            {
                normalized.Add(range);
                continue;
            }
            var end = Math.Max(previous.End, range.End);
            var direction = range == primary ? range : previous;
            normalized[^1] = direction.Caret < direction.Anchor ? new(end, previous.Start) : new(previous.Start, end);
        }
        var ordered = normalized.ToArray();
        return (ordered, Array.FindIndex(ordered, range => range.Start <= primary.Start && range.End >= primary.End));
    }
}

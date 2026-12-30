using System.Numerics;
using Xunit;

namespace RustText.Tests;

public sealed partial class EditorTransitions
{
    [Theory]
    [InlineData(277)]
    [InlineData(273)]
    [InlineData(266)]
    [InlineData(268)]
    public async Task HistorySequence(int seed)
    {
        var random = new Random(seed);
        Change[] steps = [Change.ReopenAndClose, Change.Checkpoint, Change.Append,
            random.Next(2) == 0 ? Change.Rewrite : Change.Rotate];
        random.Shuffle(steps);
        try { await ReplayHistoryAsync(steps); }
        catch (HistoryFailure failure)
        {
            // Every subsequence is legal. With four commands, at most 15 fresh profiles
            // suffice to prove minimal length. Never accept a timeout or a different fault.
            var shortest = steps;
            foreach (var mask in Enumerable.Range(0, (1 << steps.Length) - 1).OrderBy(m => BitOperations.PopCount((uint)m)))
            {
                var candidate = steps.Where((_, i) => (mask & (1 << i)) != 0).ToArray();
                try { await ReplayHistoryAsync(candidate); }
                catch (HistoryFailure other)
                {
                    if (other.Kind != failure.Kind) continue;
                    shortest = candidate;
                    break;
                }
            }
            Assert.Fail($"{failure.Message}; seed={seed}; trace={string.Join(",", steps)}; minimal={string.Join(",", shortest)}");
        }
    }
}

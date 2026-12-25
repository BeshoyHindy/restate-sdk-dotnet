namespace Restate.Sdk.Tests;

public class DurableRandomTests
{
    /// <summary>
    ///     The values the TypeScript SDK gives for the same seed: uuidv4(), random(), uuidv4().
    ///     A replay must draw the values of the first attempt, so the sequence of a seed may not change.
    /// </summary>
    [Theory]
    [InlineData(0UL, "df230b49-615d-4753-87d5-80c33d6fda61", 0.496041261783716, "1a5ebe3b-8cbf-4e02-aa5e-4aafeb04ca7e")]
    [InlineData(5UL, "1efc47f3-ca02-424a-a6c5-a1f61e4b879c", 0.6287495897191845, "9e0d06d0-cc24-410f-bf1f-2f82842bed86")]
    [InlineData(4294967291UL, "f0cee46a-0162-49da-9a82-a3f4c364bc9f", 0.8728967643416553, "1a61d062-ed2d-4a6f-8ad9-1b5090b55f41")]
    [InlineData(ulong.MaxValue, "b2278e94-cef8-4c56-905b-5a2e438885e6", 0.3034231683253251, "73ae3255-4919-4f46-a163-92ea4020d6a7")]
    public void KnownSeed_GivesTheKnownSequence(ulong seed, string firstGuid, double number, string secondGuid)
    {
        var random = new DurableRandom(seed);

        Assert.Equal(firstGuid, random.NextGuid().ToString());
        Assert.Equal(number, random.NextDouble());
        Assert.Equal(secondGuid, random.NextGuid().ToString());
    }

    [Fact]
    public void KnownSeed_GivesTheKnownIntegers()
    {
        var all = new DurableRandom(5);
        var ranged = new DurableRandom(5);

        Assert.Equal([627114340, 1313056142, 210374491, 125866597, 1131845057],
            Enumerable.Range(0, 5).Select(_ => all.Next()));
        Assert.Equal([-5, 2, -9, -9, 0], Enumerable.Range(0, 5).Select(_ => ranged.Next(-10, 10)));
    }

    [Fact]
    public void Next_AcceptsEveryRange()
    {
        var random = new DurableRandom(7);

        Assert.InRange(random.Next(int.MinValue, int.MaxValue), int.MinValue, int.MaxValue - 1);
        Assert.Equal(0, random.Next(0));
        Assert.Equal(3, random.Next(3, 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => random.Next(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => random.Next(2, 1));
    }

    [Fact]
    public void SameSeed_SameSequence()
    {
        var a = new DurableRandom(42);
        var b = new DurableRandom(42);

        for (var i = 0; i < 100; i++)
            Assert.Equal(a.Next(), b.Next());
    }

    [Fact]
    public void NextGuid_IsVersion4()
    {
        var rng = new DurableRandom(123);
        for (var i = 0; i < 100; i++)
        {
            var guid = rng.NextGuid();
            var str = guid.ToString();
            Assert.Equal('4', str[14]);
            Assert.Contains(str[19], "89ab");
        }
    }

    [Fact]
    public void Next_InRange()
    {
        var rng = new DurableRandom(99);
        for (var i = 0; i < 1000; i++)
        {
            Assert.InRange(rng.Next(10), 0, 9);
            Assert.InRange(rng.Next(10, 20), 10, 19);
            Assert.True(rng.NextDouble() is >= 0.0 and < 1.0);
        }

        // Edge cases
        Assert.Equal(0, new DurableRandom(42).Next(1));
        Assert.True(new DurableRandom(0).Next() >= 0);
        Assert.True(new DurableRandom(ulong.MaxValue).Next() >= 0);
    }

    [Fact]
    public void DifferentSeeds_DifferentSequences()
    {
        var a = new DurableRandom(1);
        var b = new DurableRandom(2);

        var anyDifferent = false;
        for (var i = 0; i < 10; i++)
            if (a.Next() != b.Next())
            {
                anyDifferent = true;
                break;
            }

        Assert.True(anyDifferent);
    }
}

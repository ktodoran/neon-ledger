using System.Globalization;
using Xunit.Sdk;
using Xunit.v3;

[assembly: TestMethodOrderer(typeof(NeonLedger.Tests.Infrastructure.ShuffledOrder))]

namespace NeonLedger.Tests.Infrastructure;

/// <summary>
/// Runs the tests in each class in a different order every run.
///
/// Tests in a class share a database, so a test can come to lean on what another left
/// behind, or on running before it, without anyone meaning it to. In a fixed order that
/// stays hidden until the order changes, which it does between machines. Shuffling makes
/// such a test fail soon and here.
///
/// The seed is printed with the output of a failed run. Set NEON_LEDGER_TEST_ORDER to it
/// to get the same order back.
/// </summary>
public sealed class ShuffledOrder : ITestMethodOrderer
{
    public const string SeedVariable = "NEON_LEDGER_TEST_ORDER";

    private static readonly int Seed = ReadSeed();

    public IReadOnlyCollection<TTestMethod?> OrderTestMethods<TTestMethod>(IReadOnlyCollection<TTestMethod?> testMethods)
        where TTestMethod : notnull, ITestMethod
    {
        // Sorted first, so the order depends on the seed and the names and nothing else.
        var sorted = testMethods.OrderBy(method => method?.MethodName, StringComparer.Ordinal).ToList();
        var className = sorted.FirstOrDefault()?.TestClass.TestClassName ?? string.Empty;
        var random = new Random(Seed + className.Sum(character => character));
        random.Shuffle(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(sorted));
        return sorted;
    }

    private static int ReadSeed()
    {
        var seed = int.TryParse(Environment.GetEnvironmentVariable(SeedVariable), NumberStyles.None, CultureInfo.InvariantCulture, out var given)
            ? given
            : Random.Shared.Next(1, 1_000_000);
        Console.WriteLine($"Test order seed: {seed}. Set {SeedVariable}={seed} to run the tests in this order again.");
        return seed;
    }
}

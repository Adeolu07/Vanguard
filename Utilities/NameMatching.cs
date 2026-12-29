namespace Tripfinity.Utilities;

public static class NameMatching
{
    /// <summary>
    /// True when every word of the registered name is a whole word of the bank's
    /// account name, in any order. Substrings do not count ("Ann" is not "Hannah").
    /// </summary>
    public static bool Matches(string? accountName, string? firstName, string? lastName)
    {
        var expected = Words($"{firstName} {lastName}");
        var actual = Words(accountName).ToHashSet();
        return expected.Length > 0 && expected.All(actual.Contains);
    }

    private static string[] Words(string? value) =>
        new string((value ?? "").ToUpperInvariant().Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray())
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
}

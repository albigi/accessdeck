namespace AccessDeck;

internal static class Identity
{
    /// <summary>Matches a configured UPN against signed-in identities, including the B2B guest form (user_domain#EXT#@tenant).</summary>
    public static bool Matches(string expected, IEnumerable<string?> actual)
    {
        var guestPrefix = expected.Replace('@', '_') + "#EXT#@";
        return actual.OfType<string>().Any(a =>
            a.Equals(expected, StringComparison.OrdinalIgnoreCase)
            || a.EndsWith("#" + expected, StringComparison.OrdinalIgnoreCase)
            || a.StartsWith(guestPrefix, StringComparison.OrdinalIgnoreCase));
    }
}

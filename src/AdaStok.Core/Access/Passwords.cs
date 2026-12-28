namespace AdaStok.Core.Access;

/// <summary>Refuses the passwords that are tried first. Length does the rest, so there are no rules about signs and capitals.</summary>
public static class Passwords
{
    private static readonly HashSet<string> Common = new(StringComparer.Ordinal)
    {
        "password", "passwordpassword", "passw0rd", "katasandi", "sandi", "rahasia", "administrator", "admin", "welcome", "letmein", "iloveyou", "sayang", "akusayangkamu", "sayangkamu", "bismillah", "alhamdulillah",
        "indonesia", "jakarta", "bandung", "surabaya", "qwerty", "qwertyuiop", "qwertyasdf", "qwertyqwerty", "asdfghjkl", "asdfghjkll", "zxcvbnm", "abcdefghij", "abcdefghijk", "abcdefghijkl", "persija", "persib",
        "football", "sunshine", "princess", "dragon", "monkey", "superman", "adastok", "adastokadastok", "tokosaya", "warung", "gudang", "kucing", "anjing", "cinta", "terimakasih", "semangat", "merdeka", "garuda", "doraemon",
    };

    public static bool IsGuessable(string password, string email, string name)
    {
        var plain = password.ToLowerInvariant();
        // Birthdays and phone numbers, and one key held down.
        if (plain.All(c => char.IsDigit(c) || char.IsWhiteSpace(c) || char.IsPunctuation(c)) || plain.Distinct().Count() < 4) return true;
        // "Indonesia2026!" is still the word Indonesia.
        var word = new string([.. plain.Where(char.IsLetter)]);
        return Common.Contains(word) || word == Letters(email.Split('@')[0]) || word == Letters(name) || plain == email.ToLowerInvariant();
    }

    private static string Letters(string text) => new([.. text.ToLowerInvariant().Where(char.IsLetter)]);
}

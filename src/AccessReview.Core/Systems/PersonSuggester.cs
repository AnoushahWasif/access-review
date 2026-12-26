using System.Text;

namespace AccessReview.Core.Systems;

public sealed record PersonCandidate(Guid Id, string EmployeeId, string Email, string Name, string Status);

/// <summary>
/// Guesses whose account a login is, for an Admin to confirm (#82). It never links anything: people choose
/// their own GitHub logins, so a login that looks like a colleague's name proves nothing.
/// </summary>
public sealed class PersonSuggester
{
    // Shorter keys, like "al" or "jli", fit too many people to be worth showing.
    private const int MinFull = 3;
    private const int MinInitial = 4;

    private readonly Dictionary<string, List<PersonCandidate>> _full = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<PersonCandidate>> _initial = new(StringComparer.Ordinal);

    public PersonSuggester(IEnumerable<PersonCandidate> people)
    {
        ArgumentNullException.ThrowIfNull(people);
        foreach (var person in people)
        {
            var names = person.Name.Split([' ', '-', '.', ','], StringSplitOptions.RemoveEmptyEntries).Select(Key)
                .Where(n => n.Length > 0).ToList();
            var full = new HashSet<string>(StringComparer.Ordinal) { MailboxKey(person.Email) };
            if (names.Count > 1)
            {
                var (first, last) = (names[0], names[^1]);
                full.UnionWith([string.Concat(names), first + last, last + first]);
                foreach (var key in new HashSet<string>(StringComparer.Ordinal) { first[..1] + last, first + last[..1] })
                {
                    Add(_initial, key, MinInitial, person);
                }
            }
            foreach (var key in full)
            {
                Add(_full, key, MinFull, person);
            }
        }
    }

    /// <summary>The one person this login fits, or null when nobody does or several do.</summary>
    public PersonCandidate? For(string login)
    {
        ArgumentNullException.ThrowIfNull(login);
        var key = MailboxKey(login);
        // "samlee92": the digits are only there because the plain login was taken.
        var bare = key.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9');
        foreach (var (keys, wanted) in new[] { (_full, key), (_full, bare), (_initial, key), (_initial, bare) })
        {
            if (keys.TryGetValue(wanted, out var fits))
            {
                return fits.Count == 1 ? fits[0] : null;
            }
        }
        return null;
    }

    private static void Add(Dictionary<string, List<PersonCandidate>> keys, string key, int min, PersonCandidate person)
    {
        if (key.Length < min)
        {
            return;
        }
        if (!keys.TryGetValue(key, out var fits))
        {
            keys[key] = fits = [];
        }
        fits.Add(person);
    }

    /// <summary>"Sam.Lee+aws@acme.test" and "sam-lee" both become "samlee".</summary>
    private static string MailboxKey(string value) => Key(value.Split('@')[0].Split('+')[0]);

    private static string Key(string value)
    {
        var key = new StringBuilder(value.Length);
        foreach (var c in value.Where(char.IsLetterOrDigit))
        {
            key.Append(char.ToLowerInvariant(c));
        }
        return key.ToString();
    }
}

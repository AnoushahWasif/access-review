using System.Collections.Frozen;
using Microsoft.AspNetCore.Identity;

namespace AccessReview.Core.Accounts;

/// <summary>
/// SR2, following NIST SP 800-63B: length and a block list instead of "one digit, one symbol"
/// rules, which push people towards predictable passwords. Length and distinct characters are
/// set in <see cref="Apply"/>; this validator adds what Identity doesn't have.
/// </summary>
public sealed class PasswordRules : IPasswordValidator<AppUser>
{
    public const int MinLength = 12;
    // Long enough for passphrases; short enough that hashing a huge "password" can't be used to
    // tie up the server.
    public const int MaxLength = 128;

    private static readonly Lazy<FrozenSet<string>> CommonPasswords = new(LoadCommonPasswords);

    public static void Apply(PasswordOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.RequiredLength = MinLength;
        options.RequiredUniqueChars = 4;
        options.RequireDigit = false;
        options.RequireLowercase = false;
        options.RequireUppercase = false;
        options.RequireNonAlphanumeric = false;
    }

    public Task<IdentityResult> ValidateAsync(UserManager<AppUser> manager, AppUser user, string? password)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (password is null)
        {
            return Task.FromResult(IdentityResult.Failed(new IdentityError
            {
                Code = "PasswordRequired",
                Description = "Enter a password.",
            }));
        }

        var errors = new List<IdentityError>();
        if (password.Length > MaxLength)
        {
            errors.Add(new IdentityError
            {
                Code = "PasswordTooLong",
                Description = $"Use at most {MaxLength} characters.",
            });
        }
        if (IsCommon(password))
        {
            errors.Add(new IdentityError
            {
                Code = "PasswordTooCommon",
                Description = "This password is on a list of commonly used passwords. Choose another.",
            });
        }
        if (ContainsEmailName(password, user.Email))
        {
            errors.Add(new IdentityError
            {
                Code = "PasswordContainsEmail",
                Description = "Don't use your email address in your password.",
            });
        }
        return Task.FromResult(errors.Count == 0 ? IdentityResult.Success : IdentityResult.Failed([.. errors]));
    }

    public static bool IsCommon(string password) => CommonPasswords.Value.Contains(password);

    private static bool ContainsEmailName(string password, string? email)
    {
        var name = email?.Split('@')[0] ?? "";
        // Very short names ("jo") would block too many good passwords to be worth it.
        return name.Length >= 4 && password.Contains(name, StringComparison.OrdinalIgnoreCase);
    }

    private static FrozenSet<string> LoadCommonPasswords()
    {
        using var stream = typeof(PasswordRules).Assembly.GetManifestResourceStream("common-passwords.txt")
            ?? throw new InvalidOperationException("The common-password list isn't embedded in the build.");
        using var reader = new StreamReader(stream);
        var passwords = new List<string>();
        while (reader.ReadLine() is { } line)
        {
            if (line.Length > 0)
            {
                passwords.Add(line);
            }
        }
        return passwords.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    }
}

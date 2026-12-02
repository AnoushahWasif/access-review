using System.Security.Cryptography;
using AccessReview.Core.Accounts;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace AccessReview.Web.Auth;

/// <summary>
/// SR1: sign-in paths that never check a password (unknown email, locked or disabled account)
/// still spend the time of one hash check, so response times don't reveal which case it was.
/// </summary>
internal sealed class DummyPasswordHash
{
    // Its own hasher with the same options Identity uses, so the work matches a real check.
    // (Identity's IPasswordHasher is registered per request; this lives for the app's lifetime.)
    private readonly PasswordHasher<AppUser> _hasher;
    private readonly AppUser _nobody = new();
    private readonly string _hash;

    public DummyPasswordHash(IOptions<PasswordHasherOptions> options)
    {
        _hasher = new PasswordHasher<AppUser>(options);
        _hash = _hasher.HashPassword(_nobody, Convert.ToHexString(RandomNumberGenerator.GetBytes(16)));
    }

    public void SpendTheSameTime(string password) => _hasher.VerifyHashedPassword(_nobody, _hash, password);
}

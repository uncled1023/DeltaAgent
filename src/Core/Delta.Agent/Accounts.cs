using System.Globalization;
using System.Security.Cryptography;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>
/// The admin account for Delta's website. The first visit creates it (like Home Assistant's onboarding),
/// after that the website asks to sign in. Only signed-in website sessions can pair devices, see and remove
/// them, and manage the service. Passwords are kept as PBKDF2-SHA256 hashes in delta.db; a forgotten one is
/// reset from the person's own phone (<see cref="PasswordReset"/>).
/// </summary>
public sealed class Accounts
{
    public const int MinPasswordLength = 8;
    private const int Iterations = 600_000;

    private readonly DeltaOptions _options;
    private readonly Lock _gate = new();

    public Accounts(DeltaOptions options) => _options = options;

    private DeltaDb Db() => DeltaDb.Open(_options);

    /// <summary>No account yet: the website shows the first-run setup.</summary>
    public bool NeedsSetup
    {
        get
        {
            using var db = Db();
            return !db.Accounts.Any();
        }
    }

    /// <summary>Creates the first account; null on success, else why not (one exists already, too short...).</summary>
    public string? CreateFirst(string username, string password)
    {
        if (Problem(username, password) is { } problem)
        {
            return problem;
        }
        lock (_gate)
        {
            if (!NeedsSetup)
            {
                return "Delta already has an account. Sign in instead.";
            }
            using var db = Db();
            db.Accounts.Add(new Account { Username = username.Trim(), PasswordHash = HashPassword(password), Created = DateTimeOffset.UtcNow });
            db.SaveChanges();
            return null;
        }
    }

    /// <summary>Whether that's the username of an account here.</summary>
    public bool Has(string username)
    {
        var name = username.Trim();
        using var db = Db();
        return db.Accounts.Any(a => a.Username == name);
    }

    /// <summary>The account's username as stored, if the password is right.</summary>
    public string? Verify(string username, string password)
    {
        var name = username.Trim();
        using var db = Db();
        if (db.Accounts.AsNoTracking().FirstOrDefault(a => a.Username == name) is not { } account)
        {
            HashMatches(password, DummyHash);  // the same work either way, so timing doesn't tell names apart
            return null;
        }
        return HashMatches(password, account.PasswordHash) ? account.Username : null;
    }

    /// <summary>Sets a new password (from the website with the current one, or by <see cref="PasswordReset"/>).</summary>
    public string? SetPassword(string username, string password)
    {
        if (Problem(username, password) is { } problem)
        {
            return problem;
        }
        var name = username.Trim();
        var hash = HashPassword(password);
        using var db = Db();
        return db.Accounts.Where(a => a.Username == name).ExecuteUpdate(s => s.SetProperty(a => a.PasswordHash, hash)) == 1
            ? null : $"There's no account called {username}.";
    }

    public IReadOnlyList<string> Usernames()
    {
        using var db = Db();
        return [.. db.Accounts.OrderBy(a => a.Id).Select(a => a.Username)];
    }

    // ---- helpers --------------------------------------------------------------------------

    private static string? Problem(string username, string password) =>
        string.IsNullOrWhiteSpace(username) || username.Trim().Length > 40 ? "Choose a username (up to 40 characters)."
        : password.Length < MinPasswordLength ? $"Use a password of at least {MinPasswordLength} characters."
        : password.Length > 200 ? "That password is too long."
        : null;

    private static readonly string DummyHash = HashPassword(Guid.NewGuid().ToString());

    /// <summary>"pbkdf2-sha256$iterations$salt$hash", base64.</summary>
    public static string HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2-sha256${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool HashMatches(string password, string stored)
    {
        var parts = stored.Split('$');
        if (parts is not ["pbkdf2-sha256", var iterations, var salt, var hash]
            || !int.TryParse(iterations, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
        {
            return false;
        }
        var expected = Convert.FromBase64String(hash);
        var actual = Rfc2898DeriveBytes.Pbkdf2(password, Convert.FromBase64String(salt), n, HashAlgorithmName.SHA256, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }
}

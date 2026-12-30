using System.Net;
using System.Security.Cryptography;
using System.Text;
using Delta.Agent;

namespace Delta.Door;

/// <summary>
/// A Delta's side of the front door. Behind it every call comes from this machine, so the door says where each really came
/// from, and shows its key. That address is put back before anything else runs: lockouts and "is it from the house?" work
/// as they do without a door.
/// </summary>
public static class FromDoor
{
    public const string KeyHeader = "X-Delta-Door";
    public const string PeerHeader = "X-Delta-Peer";

    /// <summary>What only the door asks a Delta. The door never passes a call to these on.</summary>
    public const string OwnPaths = "/door";

    private const string Verified = "delta.door";

    /// <param name="key">The door's key (null: there's no door).</param>
    public static void UseDoor(this WebApplication app, string? key)
    {
        app.Use(async (http, next) =>
        {
            var shown = http.Request.Headers[KeyHeader].ToString();
            var peer = http.Request.Headers[PeerHeader].ToString();
            http.Request.Headers.Remove(KeyHeader);
            http.Request.Headers.Remove(PeerHeader);
            if (shown.Length > 0)
            {
                // A wrong key is refused, never ignored: ignored, a stranger's call would look like one from this machine.
                if (key is not { Length: > 0 } || http.Connection.RemoteIpAddress is not { } from || !IPAddress.IsLoopback(from)
                    || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(shown))
                    || !IPAddress.TryParse(peer, out var address))
                {
                    http.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
                http.Connection.RemoteIpAddress = address;
                http.Items[Verified] = true;
            }
            if (http.Request.Path.StartsWithSegments(OwnPaths) && !http.Items.ContainsKey(Verified))
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            await next();
        });
    }

    public static void MapDoor(this WebApplication app)
    {
        app.MapPost(OwnPaths + "/username", (UsernameAsked asked, Accounts accounts) => Results.Ok(new IsHere(accounts.Has(asked.Username ?? ""))));
        app.MapPost(OwnPaths + "/passkey", (PasskeyAsked asked, Passkeys passkeys) => Results.Ok(new IsHere(passkeys.Has(asked.Id))));
        // For the People page of whoever runs the install (its Delta has the key too): a total, and nothing about what for.
        app.MapPost(OwnPaths + "/today", (Accounts accounts, DeltaOptions options) => Results.Ok(new PersonToday(!accounts.NeedsSetup, DailyLimit.UsedToday(options))));
    }
}

/// <summary>The door asking whose username this is: signing in starts with only that.</summary>
public sealed record UsernameAsked(string? Username);

/// <summary>The door asking whose passkey this is, by its id: signing in with one says no username.</summary>
public sealed record PasskeyAsked(string? Id);

public sealed record IsHere(bool Here);

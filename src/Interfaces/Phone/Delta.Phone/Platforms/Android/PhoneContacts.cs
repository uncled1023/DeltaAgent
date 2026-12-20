using Android.Database;
using Android.Provider;
using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>
/// Reads the phone's contacts (which Google syncs) for Delta: names, nicknames, birthdays,
/// related people, emails, phones, notes, organization and city, plus the owner's own profile
/// card (its "related people" say who is the user's spouse, nephew...). Needs READ_CONTACTS.
/// Uses the raw ContactsContract column names so it doesn't depend on binding names.
/// </summary>
public static class PhoneContacts
{
    private const string MimeName = "vnd.android.cursor.item/name";
    private const string MimeNickname = "vnd.android.cursor.item/nickname";
    private const string MimeEvent = "vnd.android.cursor.item/contact_event";
    private const string MimeRelation = "vnd.android.cursor.item/relation";
    private const string MimeEmail = "vnd.android.cursor.item/email_v2";
    private const string MimePhone = "vnd.android.cursor.item/phone_v2";
    private const string MimeNote = "vnd.android.cursor.item/note";
    private const string MimeOrganization = "vnd.android.cursor.item/organization";
    private const string MimePostal = "vnd.android.cursor.item/postal-address_v2";

    private static readonly string[] Projection = ["contact_id", "display_name", "mimetype", "data1", "data2", "data3", "data7"];

    // ContactsContract.CommonDataKinds.Relation.TYPE_* (0 = custom label in data3).
    private static readonly Dictionary<int, string> RelationTypes = new()
    {
        [1] = "assistant", [2] = "brother", [3] = "child", [4] = "domestic partner", [5] = "father", [6] = "friend",
        [7] = "manager", [8] = "mother", [9] = "parent", [10] = "partner", [11] = "referred by", [12] = "relative",
        [13] = "sister", [14] = "spouse",
    };

    public static List<UploadContact> ReadAll()
    {
        var resolver = Android.App.Application.Context.ContentResolver!;
        var contacts = Read(resolver, ContactsContract.Data.ContentUri!, isMe: false);
        try
        {
            // The owner's own card ("Me"). May be empty, or unavailable on some devices.
            var profileData = Android.Net.Uri.WithAppendedPath(ContactsContract.Profile.ContentUri, "data")!;
            contacts.AddRange(Read(resolver, profileData, isMe: true));
        }
        catch (Exception)
        {
        }
        return contacts;
    }

    private static List<UploadContact> Read(Android.Content.ContentResolver resolver, Android.Net.Uri uri, bool isMe)
    {
        var byId = new Dictionary<string, Builder>();
        using ICursor? cursor = resolver.Query(uri, Projection, null, null, null);
        if (cursor is null)
        {
            return [];
        }
        int id = cursor.GetColumnIndex("contact_id"), name = cursor.GetColumnIndex("display_name"), mime = cursor.GetColumnIndex("mimetype"),
            d1 = cursor.GetColumnIndex("data1"), d2 = cursor.GetColumnIndex("data2"), d3 = cursor.GetColumnIndex("data3"), d7 = cursor.GetColumnIndex("data7");
        while (cursor.MoveToNext())
        {
            var key = (isMe ? "me:" : "phone:") + cursor.GetString(id);
            if (!byId.TryGetValue(key, out var b))
            {
                b = byId[key] = new Builder { Id = key, Name = cursor.GetString(name) ?? "" };
            }
            var data1 = cursor.GetString(d1);
            if (string.IsNullOrWhiteSpace(data1))
            {
                continue;
            }
            switch (cursor.GetString(mime))
            {
                case MimeName when b.Name.Length == 0:
                    b.Name = data1;
                    break;
                case MimeNickname:
                    b.Nicknames.Add(data1);
                    break;
                case MimeEvent when cursor.GetString(d2) == "3":  // TYPE_BIRTHDAY
                    b.Birthday = data1;
                    break;
                case MimeRelation:
                    var type = int.TryParse(cursor.GetString(d2), out var t) && RelationTypes.TryGetValue(t, out var label)
                        ? label
                        : cursor.GetString(d3) ?? "related";
                    b.Relations.Add(new UploadRelation(data1, type));
                    break;
                case MimeEmail:
                    b.Emails.Add(data1);
                    break;
                case MimePhone:
                    b.Phones.Add(data1);
                    break;
                case MimeNote:
                    b.Notes = data1;
                    break;
                case MimeOrganization:
                    b.Organization = data1;
                    break;
                case MimePostal:
                    b.City ??= cursor.GetString(d7);
                    break;
            }
        }
        return byId.Values.Where(b => b.Name.Length > 0 || isMe).Select(b => b.Build(isMe)).ToList();
    }

    private sealed class Builder
    {
        public string Id = "";
        public string Name = "";
        public string? Birthday;
        public string? Notes;
        public string? Organization;
        public string? City;
        public readonly List<string> Nicknames = [];
        public readonly List<UploadRelation> Relations = [];
        public readonly List<string> Emails = [];
        public readonly List<string> Phones = [];

        public UploadContact Build(bool isMe) => new(Id, Name, Nicknames.Distinct().ToList(), Birthday, Relations, Emails.Distinct().ToList(),
            Phones.Distinct().ToList(), City, Organization, Notes, isMe);
    }
}

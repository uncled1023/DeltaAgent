using Android.Graphics;
using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>
/// Gets things to show Delta: a photo from the camera, photos from the gallery, or a file (PDF,
/// text, picture). Pictures are scaled to at most 1568 px on the long side (what Claude reads at
/// full detail), turned upright, and sent as JPEG; PDFs as they are; text files as text (up to
/// 200 KB).
/// </summary>
public static class Attachments
{
    private const int MaxImageSide = 1568;
    private const long MaxPdfBytes = 20_000_000;
    private const int MaxTextChars = 200_000;

    public static async Task<AskAttachment?> TakePhotoAsync()
    {
        if (!MediaPicker.Default.IsCaptureSupported || await Permissions.RequestAsync<Permissions.Camera>() != PermissionStatus.Granted)
        {
            return null;
        }
        var photo = await MediaPicker.Default.CapturePhotoAsync();
        return photo is null ? null : await FromImageAsync(photo, "photo");
    }

    public static async Task<List<AskAttachment>> PickPhotosAsync()
    {
        var picked = await MediaPicker.Default.PickPhotosAsync(new MediaPickerOptions { SelectionLimit = 4 });
        var result = new List<AskAttachment>();
        foreach (var file in picked ?? [])
        {
            if (await FromImageAsync(file, "photo") is { } a)
            {
                result.Add(a);
            }
        }
        return result;
    }

    public static async Task<AskAttachment?> PickFileAsync()
    {
        var types = new FilePickerFileType(new Dictionary<DevicePlatform, IEnumerable<string>>
        {
            [DevicePlatform.Android] = ["application/pdf", "text/*", "image/*", "application/json"],
        });
        var file = await FilePicker.Default.PickAsync(new PickOptions { PickerTitle = "Show Delta a file", FileTypes = types });
        if (file is null)
        {
            return null;
        }
        var type = file.ContentType ?? "";
        if (type.StartsWith("image/", StringComparison.Ordinal))
        {
            return await FromImageAsync(file, file.FileName);
        }
        await using var stream = await file.OpenReadAsync();
        if (type == "application/pdf" || file.FileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms);
            if (ms.Length > MaxPdfBytes)
            {
                throw new InvalidOperationException("That PDF is too big to send (20 MB at most).");
            }
            return new AskAttachment("pdf", "application/pdf", Convert.ToBase64String(ms.ToArray()), null, file.FileName);
        }
        using var reader = new StreamReader(stream);
        var buffer = new char[MaxTextChars];
        var read = await reader.ReadBlockAsync(buffer, 0, buffer.Length);
        return new AskAttachment("text", "text/plain", null, new string(buffer, 0, read), file.FileName);
    }

    /// <summary>A picture file → an upright JPEG no bigger than Claude needs.</summary>
    public static async Task<AskAttachment?> FromImageAsync(FileResult file, string name)
    {
        await using var stream = await file.OpenReadAsync();
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms);
        var bytes = ms.ToArray();
        return FromImageBytes(bytes, name, Orientation(bytes));
    }

    /// <summary>A screenshot (or any bitmap) → JPEG attachment.</summary>
    public static AskAttachment FromBitmap(Bitmap bitmap, string name)
    {
        var scaled = Scale(bitmap);
        using var ms = new MemoryStream();
        scaled.Compress(Bitmap.CompressFormat.Jpeg!, 85, ms);
        if (!ReferenceEquals(scaled, bitmap))
        {
            scaled.Recycle();
        }
        return new AskAttachment("image", "image/jpeg", Convert.ToBase64String(ms.ToArray()), null, name);
    }

    private static AskAttachment? FromImageBytes(byte[] bytes, string name, int rotation)
    {
        // Decode at a power-of-two reduction first (big camera photos), then scale exactly.
        var bounds = new BitmapFactory.Options { InJustDecodeBounds = true };
        BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length, bounds);
        var sample = 1;
        while (Math.Max(bounds.OutWidth, bounds.OutHeight) / (sample * 2) >= MaxImageSide)
        {
            sample *= 2;
        }
        var bitmap = BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length, new BitmapFactory.Options { InSampleSize = sample });
        if (bitmap is null)
        {
            return null;
        }
        if (rotation != 0)
        {
            using var matrix = new Matrix();
            matrix.PostRotate(rotation);
            var rotated = Bitmap.CreateBitmap(bitmap, 0, 0, bitmap.Width, bitmap.Height, matrix, true)!;
            bitmap.Recycle();
            bitmap = rotated;
        }
        var result = FromBitmap(bitmap, name);
        bitmap.Recycle();
        return result;
    }

    private static Bitmap Scale(Bitmap bitmap)
    {
        var longest = Math.Max(bitmap.Width, bitmap.Height);
        if (longest <= MaxImageSide)
        {
            return bitmap;
        }
        var k = MaxImageSide / (double)longest;
        return Bitmap.CreateScaledBitmap(bitmap, (int)(bitmap.Width * k), (int)(bitmap.Height * k), true)!;
    }

    /// <summary>The EXIF rotation of a camera photo, in degrees.</summary>
    private static int Orientation(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes);
            var exif = new Android.Media.ExifInterface(stream);
            return exif.GetAttributeInt(Android.Media.ExifInterface.TagOrientation, 1) switch
            {
                6 => 90,
                3 => 180,
                8 => 270,
                _ => 0,
            };
        }
        catch (Exception)
        {
            return 0;
        }
    }
}

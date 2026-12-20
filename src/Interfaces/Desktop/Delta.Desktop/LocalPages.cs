using Microsoft.Web.WebView2.Core;

namespace Delta.Desktop;

/// <summary>
/// The app's own pages (Delta itself, pairing, settings), served to its windows from inside the app at an address that
/// exists nowhere else. They can reach nothing: no network, no other page.
/// </summary>
internal static class LocalPages
{
    public const string Address = "https://desktop.delta.invalid";

    private const string Policy = "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

    public static void Serve(CoreWebView2 web)
    {
        web.AddWebResourceRequestedFilter(Address + "/*", CoreWebView2WebResourceContext.All);
        web.WebResourceRequested += (_, e) =>
        {
            if (!DeltaAddress.SamePlace(e.Request.Uri, Address))
            {
                return;
            }
            var name = new Uri(e.Request.Uri).AbsolutePath.TrimStart('/');
            var file = typeof(LocalPages).Assembly.GetManifestResourceStream("web/" + name);
            e.Response = file is null
                ? web.Environment.CreateWebResourceResponse(null, 404, "Not found", "")
                : web.Environment.CreateWebResourceResponse(file, 200, "OK",
                    $"Content-Type: {Kind(name)}\r\nContent-Security-Policy: {Policy}\r\nX-Content-Type-Options: nosniff");
        };
    }

    private static string Kind(string name) => Path.GetExtension(name) switch
    {
        ".html" => "text/html; charset=utf-8",
        ".js" => "text/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        _ => "application/octet-stream",
    };
}

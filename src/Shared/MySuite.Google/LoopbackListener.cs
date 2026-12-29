using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace MySuite.Google;

/// <summary>Waits on 127.0.0.1 for the one redirect that ends a browser sign-in.</summary>
internal sealed class LoopbackListener : IDisposable
{
    private readonly HttpListener _listener;

    public LoopbackListener()
    {
        for (var attempt = 1; ; attempt++)
        {
            var redirect = new Uri($"http://127.0.0.1:{FreePort()}/");
            var listener = new HttpListener();
            listener.Prefixes.Add(redirect.AbsoluteUri);
            try
            {
                listener.Start();
                (_listener, RedirectUri) = (listener, redirect);
                return;
            }
            catch (HttpListenerException) when (attempt < 5)
            {
                // Another program took the port between finding it and using it.
                listener.Close();
            }
        }
    }

    public Uri RedirectUri { get; }

    public async Task<string> WaitForCodeAsync(string state, string appName, CancellationToken ct)
    {
        while (true)
        {
            var context = await _listener.GetContextAsync().WaitAsync(ct);
            var query = context.Request.QueryString;
            var (code, error) = (query["code"], query["error"]);
            if (context.Request.Url?.AbsolutePath != "/" || (code is null && error is null))
            {
                // Browsers also ask for things like /favicon.ico.
                context.Response.StatusCode = 404;
                context.Response.Close();
                continue;
            }

            var stateMatches = CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(query["state"] ?? ""), Encoding.UTF8.GetBytes(state));
            var message = stateMatches && code is not null
                ? $"You're signed in. You can close this tab and return to {appName}."
                : $"Sign-in didn't finish. Close this tab and try again from {appName}.";
            await RespondAsync(context.Response, message, ct);

            if (!stateMatches) throw new GoogleSignInException("state_mismatch", "The answer didn't belong to this sign-in.");
            return code ?? throw new GoogleSignInException(error!, "Google didn't complete the sign-in.");
        }
    }

    public void Dispose() => _listener.Close();

    private static async Task RespondAsync(HttpListenerResponse response, string message, CancellationToken ct)
    {
        var html = $"<!doctype html><meta charset=\"utf-8\"><title>Sign-in</title>" +
            $"<body style=\"font:16px 'Segoe UI',sans-serif;margin:4rem\">{WebUtility.HtmlEncode(message)}";
        try
        {
            response.ContentType = "text/html; charset=utf-8";
            response.Headers["Cache-Control"] = "no-store";
            await response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(html), ct);
            response.Close();
        }
        catch (HttpListenerException)
        {
            // The tab was closed before the page arrived; the sign-in itself is unaffected.
        }
    }

    private static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }
}

using System.Runtime.InteropServices;
using System.Text;

namespace MiniNinjas.Overlay;

/// <summary>
/// One small web request, through Windows' own WinHTTP.
/// </summary>
/// <remarks>
/// ⚠ NOT HttpClient: this dll lives inside the game, and .NET's web stack would about double its size for two requests
/// that answer a few hundred bytes. WinHTTP checks the certificate and uses the PC's proxy by itself.
/// <para>⚠ IT WAITS, so never on the game's own threads.</para>
/// </remarks>
internal static class Web
{
    const int MaxAnswer = 256 * 1024;
    const uint Secure = 0x00800000, StatusAsNumber = 19 | 0x20000000;

    [DllImport("winhttp.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr WinHttpOpen(string agent, uint access, IntPtr proxy, IntPtr bypass, uint flags);
    [DllImport("winhttp.dll", SetLastError = true)]
    static extern bool WinHttpSetTimeouts(IntPtr h, int resolve, int connect, int send, int receive);
    [DllImport("winhttp.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr WinHttpConnect(IntPtr session, string host, ushort port, uint reserved);
    [DllImport("winhttp.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr WinHttpOpenRequest(IntPtr connect, string verb, string path, IntPtr version, IntPtr referrer, IntPtr types, uint flags);
    [DllImport("winhttp.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool WinHttpSendRequest(IntPtr request, string headers, int headersLength, byte[]? body, int bodyLength, int total, IntPtr context);
    [DllImport("winhttp.dll", SetLastError = true)]
    static extern bool WinHttpReceiveResponse(IntPtr request, IntPtr reserved);
    [DllImport("winhttp.dll", SetLastError = true)]
    static extern bool WinHttpQueryHeaders(IntPtr request, uint level, IntPtr name, out uint value, ref int size, IntPtr index);
    [DllImport("winhttp.dll", SetLastError = true)]
    static extern bool WinHttpReadData(IntPtr request, byte[] buffer, int size, out int read);
    [DllImport("winhttp.dll")]
    static extern bool WinHttpCloseHandle(IntPtr h);

    /// <summary>Ask. Status 0: no answer (offline, or it took too long).</summary>
    /// <param name="pass">Goes into the Authorization header, and nowhere else: never into a log.</param>
    public static (int Status, string Body) Ask(string method, string url, string pass, string? json = null)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return (0, "");
        IntPtr session = IntPtr.Zero, connect = IntPtr.Zero, request = IntPtr.Zero;
        try
        {
            session = WinHttpOpen("MiniNinjasGame/1", 4 /* this PC's proxy settings */, IntPtr.Zero, IntPtr.Zero, 0);
            if (session == IntPtr.Zero) return (0, "");
            WinHttpSetTimeouts(session, 4000, 4000, 5000, 6000);
            connect = WinHttpConnect(session, u.Host, (ushort)u.Port, 0);
            if (connect == IntPtr.Zero) return (0, "");
            request = WinHttpOpenRequest(connect, method, u.PathAndQuery, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                                         u.Scheme == Uri.UriSchemeHttps ? Secure : 0);
            if (request == IntPtr.Zero) return (0, "");
            var body = json is null ? null : Encoding.UTF8.GetBytes(json);
            var headers = "Authorization: Bearer " + pass + (body is null ? "" : "\r\nContent-Type: application/json");
            if (!WinHttpSendRequest(request, headers, -1, body, body?.Length ?? 0, body?.Length ?? 0, IntPtr.Zero)
                || !WinHttpReceiveResponse(request, IntPtr.Zero))
            {
                Win32.Log($"web: no answer from {u.Host} (error {Marshal.GetLastWin32Error()})");
                return (0, "");
            }
            int four = 4;
            if (!WinHttpQueryHeaders(request, StatusAsNumber, IntPtr.Zero, out var status, ref four, IntPtr.Zero)) return (0, "");
            using var all = new MemoryStream();
            var buf = new byte[8192];
            while (all.Length < MaxAnswer && WinHttpReadData(request, buf, buf.Length, out var n) && n > 0) all.Write(buf, 0, n);
            return ((int)status, Encoding.UTF8.GetString(all.ToArray()));
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { Win32.Log("web: " + e.Message); return (0, ""); }
        finally
        {
            if (request != IntPtr.Zero) WinHttpCloseHandle(request);
            if (connect != IntPtr.Zero) WinHttpCloseHandle(connect);
            if (session != IntPtr.Zero) WinHttpCloseHandle(session);
        }
    }
}

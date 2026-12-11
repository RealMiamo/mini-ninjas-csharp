namespace MiniNinjas.Overlay.Mp;

/// <summary>
/// What the overlay files hooktest compiles ask of the session client, without the session: Win32.Log
/// stamps each line with the copy's player id (none here).
/// </summary>
static class MpClient
{
    public static int Pid => 0;
}

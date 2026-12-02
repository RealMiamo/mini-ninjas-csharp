// Two ways in, one server: double-click it and you get the window; give it arguments and it runs
// in the console, which is what test_server.py drives and what a headless box would use.
//
//   MiniNinjasServer.exe                                   -> the window
//   MiniNinjasServer.exe --name "room" --port 27971 --levels "a,b" [--max 4] [--mod x]
//   MiniNinjasServer.exe --headless                        -> console, defaults
//
// ⚠ The exe is built as a WINDOWS application (no console attached), so the headless mode has to
// borrow the parent console itself -- without AttachConsole the output of `--name ...` goes nowhere
// and the server looks dead. A process started with a redirected stdout (the test) gets its pipe
// either way; this is for a human running it from a prompt.

using System.Runtime.InteropServices;

namespace MiniNinjas.Mp;

public static class Program
{
    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int processId);

    private const int AttachParent = -1;

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length == 0) return Gui();

        AttachConsole(AttachParent);
        return Headless(args);
    }

    private static int Gui()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
        return 0;
    }

    private static int Headless(string[] args)
    {
        var name = "Mini Ninjas";
        var mod = "";
        var levels = new List<string>();
        var max = 4;
        var port = 0;
        var tick = Protocol.TickHz;

        for (var i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : "";
            switch (args[i])
            {
                case "--name": name = Next(); break;
                case "--mod": mod = Next(); break;
                case "--max": int.TryParse(Next(), out max); break;
                case "--port": int.TryParse(Next(), out port); break;
                case "--tick": int.TryParse(Next(), out tick); break;
                case "--levels":
                    levels.AddRange(Next().Split(',', StringSplitOptions.RemoveEmptyEntries));
                    break;
                case "--headless": break;
                case "--help":
                case "-h":
                    Console.WriteLine("MiniNinjasServer [--name N] [--max 4] [--port 0] " +
                                      "[--levels a,b] [--mod M] [--tick 20]" +
                                      "   (no arguments = the window)");
                    return 0;
                default:
                    Console.WriteLine("unknown argument: " + args[i]);
                    return 2;
            }
        }

        var server = new SessionServer(new Session(name, max, mod, levels)
        {
            TickHz = Math.Clamp(tick, Protocol.MinTickHz, Protocol.MaxTickHz),
        });
        server.Log += line => Console.WriteLine("[mp] " + line);
        try
        {
            server.Start(port);
        }
        catch (Exception e)
        {
            Console.WriteLine("[mp] could not start: " + e.Message);
            return 1;
        }

        // Ctrl+C and a terminate both have to take the registry entry with them, or the in-game
        // browser lists a server that is not there for the next twelve seconds.
        var done = new ManualResetEventSlim(false);
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; done.Set(); };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => server.Stop();
        done.Wait();
        server.Stop();
        return 0;
    }
}

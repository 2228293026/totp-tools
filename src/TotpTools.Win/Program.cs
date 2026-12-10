namespace TotpTools.Win;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // Developer switches, both of which run headless-ish and exit.
        if (args.Any(a => a.Equals("--selftest", StringComparison.OrdinalIgnoreCase)))
            return SelfTest.Run();

        if (args.Any(a => a.Equals("--logintest", StringComparison.OrdinalIgnoreCase)))
            return LoginTest.RunAsync(args).GetAwaiter().GetResult();

        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
        return 0;
    }
}

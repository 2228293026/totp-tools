using System.Text;
using TotpTools.OpenAi;

namespace TotpTools.Win;

/// <summary>
/// Developer switch: run one real sign-in and print what happened.
///
/// The browser half of this feature cannot be covered by the ordinary self test,
/// because it needs a human to type a mailed code. This entry point exists so the
/// part that <em>can</em> run unattended — launching the browser, attaching over
/// the DevTools protocol, filling the email and password, and noticing when the
/// session endpoint starts returning a token — is exercised against the real site
/// instead of being taken on trust.
///
/// Usage: TotpTools.exe --logintest &lt;email&gt; &lt;password&gt; [totpSecret] [timeoutSeconds]
/// </summary>
internal static class LoginTest
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool AttachConsole(uint processId);

    private const uint AttachParentProcess = 0xFFFFFFFF;

    public static async Task<int> RunAsync(string[] args)
    {
        AttachConsole(AttachParentProcess);

        var logPath = Path.Combine(AppContext.BaseDirectory, "logintest.log");
        using var file = new StreamWriter(logPath, append: false, Encoding.UTF8) { AutoFlush = true };

        void Log(string line)
        {
            Console.WriteLine(line);
            file.WriteLine(line);
        }

        var positional = args.Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToList();
        if (positional.Count < 2)
        {
            Log("usage: TotpTools.exe --logintest <email> <password> [totpSecret] [timeoutSeconds]");
            return 2;
        }

        var email = positional[0];
        var password = positional[1];
        var secret = positional.Count > 2 ? positional[2] : null;
        var timeout = positional.Count > 3 && int.TryParse(positional[3], out var t) ? t : 120;

        var account = new CredentialLine
        {
            Email = email,
            Password = password,
            TotpSecret = secret,
            Raw = "",
        };

        Log($"account: {email}  password {password.Length} chars  secret {(secret is null ? "none" : secret.Length + " chars")}");
        Log($"timeout: {timeout}s");

        var profile = Path.Combine(AppContext.BaseDirectory, "browser-profile");
        var login = new ChatGptLogin(profile, Log);
        var started = DateTime.UtcNow;
        var result = await login.SignInAsync(account, TimeSpan.FromSeconds(timeout));
        var elapsed = (DateTime.UtcNow - started).TotalSeconds;

        Log("");
        Log($"elapsed: {elapsed:F1}s");
        Log($"ok: {result.Ok}");
        if (result.Ok && result.Token is not null)
        {
            Log($"email: {result.Token.Email}");
            Log($"plan: {result.Token.PlanType}");
            Log($"expires: {result.Token.ExpiryText}");
            Log($"token length: {result.Token.AccessToken.Length}");
            Log($"token preview: {result.Token.Preview}");
        }
        else
        {
            Log($"error: {result.Error}");
        }

        Log($"log: {logPath}");
        return result.Ok ? 0 : 1;
    }
}

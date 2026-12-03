using System.Text;
using System.Windows.Forms;

namespace Chronicle.Plugin.FanEdit.Browser;

/// <summary>
/// Usage: dotnet Chronicle.Plugin.FanEdit.Browser.dll &lt;profile-folder&gt;
/// Speaks JSON, one object per line, on standard input and output. See docs/2026-11-25-browser-signin-design.md.
/// A person passes any human check and submits the login; this program never does either.
/// </summary>
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length != 1) return 64;
        var input  = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        ApplicationConfiguration.Initialize();
        Application.Run(new BrowserForm(args[0], input, output));
        return 0;
    }
}

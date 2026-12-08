using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using OpenPdfStudio.Services;
using OpenPdfStudio.Services.Pdf.Text;

namespace OpenPdfStudio;

sealed class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Any(a => string.Equals(a, "--smoke-text-edit", StringComparison.OrdinalIgnoreCase)
                          || string.Equals(a, "--smoke-wipe-diag", StringComparison.OrdinalIgnoreCase)))
        {
            // Font assets need Avalonia's IAssetLoader without showing a window.
            BuildAvaloniaApp().SetupWithoutStarting();
            // Run off the STA thread so PdfiumWorker.InvokeAsync cannot deadlock on GetResult.
            Environment.ExitCode = Task.Run(() => TextEditSmoke.RunAsync(args)).GetAwaiter().GetResult();
            return;
        }

        if (!SingleInstance.TryClaim(out var instance))
        {
            SingleInstance.Forward(args);
            return;
        }

        App.SingleInstance = instance;
        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            instance?.Dispose();
            App.SingleInstance = null;
        }
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
#if DEBUG
            .WithDeveloperTools()
#endif
            .WithInterFont()
            .LogToTrace();
}

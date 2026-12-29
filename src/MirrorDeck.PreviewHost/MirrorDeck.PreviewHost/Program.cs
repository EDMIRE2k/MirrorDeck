using System;
using System.Windows.Forms;

namespace MirrorDeck.PreviewHost;

internal static class Program
{
	[STAThread]
	private static void Main(string[] args)
	{
        if (args is ["--export"] or ["--inspect"])
        {
            ApplicationConfiguration.Initialize();
            Environment.ExitCode = MovieExport.Worker(args[0] == "--inspect");
            return;
        }
		PreviewHostOptions options = PreviewHostOptions.Parse(args);
		using PreviewHostLogger previewHostLogger = PreviewHostLogger.Create();
		ReShadeBootstrapper.Initialize(previewHostLogger.Info);
		ApplicationConfiguration.Initialize();
		Application.Run(new PreviewForm(options, previewHostLogger));
	}
}

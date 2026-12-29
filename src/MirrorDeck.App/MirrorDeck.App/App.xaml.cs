using System;
using System.Windows;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Security.Principal;
using MirrorDeck.Core.Models;
using System.Windows.Media;
using Microsoft.Win32;
using MirrorDeck.App.Interop;

namespace MirrorDeck.App;

public partial class App : Application
{
	public static bool UseLightTheme { get; private set; }
    internal static string[] InitialMedia { get; private set; } = [];
    internal static bool MediaRequested { get; private set; }

    private static bool RequiresElevation()
    {
        string folder = AppContext.BaseDirectory;
        if (!File.Exists(Path.Combine(folder, "MirrorDeck.portable")) &&
            !File.Exists(Path.Combine(folder, "PreviewHost", "dxgi.dll"))) return false;
        using var user = WindowsIdentity.GetCurrent();
        if (new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator)) return false;
        try
        {
            using var probe = new FileStream(Path.Combine(folder, $".write-{Guid.NewGuid():N}.tmp"),
                FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            return false;
        }
        catch (UnauthorizedAccessException) { return true; }
        catch (IOException) { return false; }
    }

	protected override void OnStartup(StartupEventArgs e)
	{
        MediaRequested = e.Args.Length != 0;
        InitialMedia = e.Args.Where(Services.MediaQueue.CanLaunch).Take(1000).ToArray();
        if (RequiresElevation() && Environment.ProcessPath is string executable)
        {
            try
            {
                var start = new ProcessStartInfo(executable)
                {
                    UseShellExecute = true, Verb = "runas", WorkingDirectory = AppContext.BaseDirectory
                };
                foreach (var path in InitialMedia) start.ArgumentList.Add(path);
                if (MediaRequested && InitialMedia.Length == 0) start.ArgumentList.Add("--open-media");
                Process.Start(start);
            }
            catch (System.ComponentModel.Win32Exception)
            {
                MessageBox.Show("MirrorDeck cannot save settings here. Move the portable folder to a writable location or run it as administrator.",
                    "MirrorDeck", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            Shutdown();
            return;
        }
		base.OnStartup(e);
		ApplySystemTheme();
		SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
	}

	protected override void OnExit(ExitEventArgs e)
	{
		SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
		base.OnExit(e);
	}

    public static AppearanceSettings Appearance { get; private set; } = new();
    public static string AccentHex(DeckAccent accent, bool light) => light ? accent switch
    {
        DeckAccent.Coral => "#B5312D",
        DeckAccent.Lemon => "#835F00",
        DeckAccent.Mint => "#007452",
        DeckAccent.Sky => "#0066AF",
        DeckAccent.Lilac => "#7342AC",
        DeckAccent.Rose => "#AB2460",
        _ => "#AB4900"
    } : $"#{new AppearanceSettings { Accent = accent }.AccentRgb:X6}";

    public static void UseAppearance(AppearanceSettings settings)
    {
        Appearance = settings;
        ApplyUiRenderer();
        ApplySystemTheme();
    }

    // This affects WPF in the settings process only. The DX12 preview and
    // independent export worker continue to use their selected adapters.
    public static void ApplyUiRenderer()
    {
        var mode = Appearance.SoftwareSettingsWindow ? System.Windows.Interop.RenderMode.SoftwareOnly
            : System.Windows.Interop.RenderMode.Default;
        if (RenderOptions.ProcessRenderMode != mode) RenderOptions.ProcessRenderMode = mode;
    }

    public static void Retint()
    {
        var tint = Math.Clamp(Appearance.Tint, 0, 1);
        var color = UseLightTheme
            ? Color.FromArgb((byte)(70 + tint * 170), 243, 245, 249)
            : Color.FromArgb((byte)(18 + tint * 210), 22, 25, 29);
        SetBrush(Current.Resources, "PanelBrush", SystemParameters.HighContrast ? SystemColors.WindowColor : color);
    }

	public static void ApplySystemTheme()
	{
		UseLightTheme = Appearance.Theme switch
        {
            DeckTheme.Light => true,
            DeckTheme.Dark => false,
            _ => ReadAppsUseLightTheme()
        };
		ResourceDictionary resources = Application.Current.Resources;
        // Pair a low-alpha control surface with a solid popup for readable menus on any backdrop.
        string[][] palette =
        {
            new[] { "AppBackgroundBrush", "#24272D", "#E9EDF2" },
            new[] { "PanelBrush", "#4C16191D", "#83F3F5F9" },
            new[] { "PanelBrushSolid", "#262830", "#F5F7FA" },
            new[] { "CardBrush", "#10FFFFFF", "#58FFFFFF" },
            new[] { "ControlBrush", "#1CFFFFFF", "#11212631" },
            new[] { "ControlHoverBrush", "#2DFFFFFF", "#21212631" },
            new[] { "ControlPressedBrush", "#3DFFFFFF", "#30212631" },
            new[] { "PopupBrush", "#303036", "#F7F8FB" },
            new[] { "AccentBrush", "#FF9A4B", "#B34C00" },
            new[] { "AccentTextBrush", "#231D1A", "#FFFFFF" },
            new[] { "SuccessBrush", "#72E6A1", "#006332" },
            new[] { "WarningBrush", "#FFBC71", "#923400" },
            new[] { "TextBrush", "#F5F5F6", "#1A1D20" },
            new[] { "MutedTextBrush", "#CFD2D7", "#454B53" },
            new[] { "DisabledTextBrush", "#B5B7BF", "#535960" },
            new[] { "BorderBrushSoft", "#22FFFFFF", "#20262D39" }
        };
        foreach (var entry in palette)
            SetBrush(resources, entry[0], (Color)ColorConverter.ConvertFromString(entry[UseLightTheme ? 2 : 1]));

        Retint();
        SetBrush(resources, "AccentBrush", (Color)ColorConverter.ConvertFromString(AccentHex(Appearance.Accent, UseLightTheme)));
        if (SystemParameters.HighContrast)
        {
            foreach (string name in new[] { "AppBackgroundBrush", "PanelBrush", "PanelBrushSolid", "CardBrush", "PopupBrush" })
                SetBrush(resources, name, SystemColors.WindowColor);
            foreach (string name in new[] { "ControlBrush", "ControlHoverBrush", "ControlPressedBrush" })
                SetBrush(resources, name, SystemColors.ControlColor);
            foreach (string name in new[] { "TextBrush", "MutedTextBrush", "SuccessBrush", "WarningBrush", "BorderBrushSoft" })
                SetBrush(resources, name, SystemColors.WindowTextColor);
            SetBrush(resources, "AccentBrush", SystemColors.HighlightColor);
            SetBrush(resources, "AccentTextBrush", SystemColors.HighlightTextColor);
        }
		foreach (Window window in Application.Current.Windows)
		{
			Win11WindowStyler.Apply(window, !UseLightTheme);
		}
	}

	private static void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
	{
		UserPreferenceCategory category = e.Category;
		if ((category == UserPreferenceCategory.Color || category == UserPreferenceCategory.General) ? true : false)
		{
			Application.Current.Dispatcher.Invoke(ApplySystemTheme);
		}
	}

	private static bool ReadAppsUseLightTheme()
	{
		using RegistryKey registryKey = Registry.CurrentUser.OpenSubKey("Software\\Microsoft\\Windows\\CurrentVersion\\Themes\\Personalize");
		return registryKey?.GetValue("AppsUseLightTheme") is int num && num != 0;
	}

	private static void SetBrush(ResourceDictionary resources, string key, Color color)
	{
		if (resources[key] is SolidColorBrush { IsFrozen: false } solidColorBrush)
		{
			solidColorBrush.Color = color;
		}
		else
		{
			resources[key] = new SolidColorBrush(color);
		}
	}
}

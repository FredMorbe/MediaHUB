using System.Diagnostics;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using MediaCenter.App.Services;

namespace MediaCenter.App;

public partial class App : Application
{
    /// <summary>Startargument der Instanz, die nach einem leeren Fenster im Hardware-Rendering neu gestartet wurde.</summary>
    private const string GpuFallbackArgument = "--gpu-fallback";

    /// <summary>Startargument des Autostarts: unsichtbar im Infobereich beginnen (nur bei eingeschaltetem Heimnetz-Server).</summary>
    public const string TrayArgument = "--tray";

    /// <summary>Die App beendet sich wirklich; das Fenster darf sich dann nicht in den Infobereich zurückziehen.</summary>
    public static bool IsExiting { get; private set; }

    private SingleInstance? _instance;

    /// <summary>Beendet die App (auch aus dem Infobereich).</summary>
    public static void Quit()
    {
        IsExiting = true;
        Current.Shutdown();
    }

    /// <summary>Beim Beenden eine neue Instanz starten (nach dem Selbsttest, der das Hardware-Rendering als unbrauchbar erkannt hat).</summary>
    public static bool RestartOnExit { get; set; }

    /// <summary>Diese Instanz läuft nach einem leeren Fenster im Hardware-Rendering jetzt per Software; der Nutzer bekommt einmal einen Hinweis.</summary>
    public static bool StartedAfterGpuFallback { get; private set; }

    public App()
    {
        DispatcherUnhandledException += (_, e) =>
        {
            ErrorLog.Write("Oberfläche", e.Exception);
            MessageBox.Show($"{e.Exception}{Environment.NewLine}{Environment.NewLine}Protokoll: {ErrorLog.FilePath}", "Yunamii Cinema – Fehler", MessageBoxButton.OK, MessageBoxImage.Error);
            e.Handled = true;
            IsExiting = true;
            Shutdown(1);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception exception) ErrorLog.Write("Unbehandelt", exception);
        };
        // Fehler aus Aufgaben, auf die niemand wartet (z. B. ein Befehl an einen beendeten mpv): protokollieren; die App läuft weiter.
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            ErrorLog.Write("Hintergrundaufgabe", e.Exception);
            e.SetObserved();
        };
    }

    /// <summary>Wird die App mit dem Neustart-Flag beendet, startet sie sich neu: erst nach dem Schließen des Fensters und der Datenbank.</summary>
    public static void RestartAfterGpuFallback()
    {
        RestartOnExit = true;
        _restartArgument = GpuFallbackArgument;
        Quit();
    }

    /// <summary>Beendet die App und startet sie neu (z. B. damit eine vorbereitete Wiederherstellung eingespielt wird).</summary>
    public static void Restart()
    {
        RestartOnExit = true;
        _restartArgument = "";
        Quit();
    }

    private static string _restartArgument = GpuFallbackArgument;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        StartedAfterGpuFallback = e.Args.Contains(GpuFallbackArgument);
        var hidden = e.Args.Contains(TrayArgument);
        try
        {
            _instance = SingleInstance.TryAcquire(AppSettings.DataDirectory);
            if (_instance is null)
            {
                // Läuft schon (vielleicht im Infobereich): deren Fenster zeigen, außer der Autostart kam doppelt.
                if (!hidden) SingleInstance.RequestShow(AppSettings.DataDirectory);
                Quit();
                return;
            }

            var services = AppServices.Create();
            // Muss vor dem ersten Fenster stehen.
            if (services.Settings.SoftwareRendering) RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
            services.Theme.Apply();
            var window = new MainWindow(services);
            MainWindow = window;
            _instance.Listen(() => Dispatcher.BeginInvoke(window.ShowFromTray));
            if (hidden && services.Settings is { HomeServer: true, CloseToTray: true }) window.StartHidden();
            else window.Show();
        }
        catch (Exception ex)
        {
            ErrorLog.Write("Start", ex);
            MessageBox.Show($"{ex.Message}{Environment.NewLine}{Environment.NewLine}Protokoll: {ErrorLog.FilePath}", "Yunamii Cinema konnte nicht starten", MessageBoxButton.OK, MessageBoxImage.Error);
            IsExiting = true;
            Shutdown(1);
        }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        IsExiting = true; // Abmelden und Herunterfahren nicht aufhalten
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        base.OnExit(e);
        _instance?.Dispose(); // vor dem Neustart: die neue Instanz soll starten dürfen
        if (!RestartOnExit) return;

        var path = Environment.ProcessPath ?? throw new InvalidOperationException("Der Pfad der laufenden Anwendung ist unbekannt; ein Neustart ist nicht möglich.");
        Process.Start(new ProcessStartInfo(path, _restartArgument) { UseShellExecute = false });
    }
}

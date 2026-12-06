using Adeptstack_App.ContextClasses;
using Adeptstack_App.Net;
using Adeptstack_App.Utils;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Adeptstack_App.WinUI;

/// <summary>
/// Windows hat kein OneSignal. Stattdessen läuft ein unsichtbarer Hintergrundprozess der App, fragt regelmäßig
/// die neuesten Changelogs ab und zeigt für neue eine Windows-Benachrichtigung. Er startet bei der Anmeldung
/// (Autostart) und beim Öffnen der App, falls er noch nicht läuft. So kommen nach dem Einschalten des PCs
/// auch die Releases an, die erschienen sind, während er aus war.
/// </summary>
static class ChangelogWatcher
{
    public const string Argument = "--changelog-watcher";

    // Muss zur TaskId in Package.appxmanifest passen
    private const string StartupTaskId = "ChangelogWatcher";

    // Gibt es den Mutex, läuft schon ein Hintergrundprozess
    private const string MutexName = @"Local\Adeptstack.ChangelogWatcher";

    private const string NotifiedIdsKey = "NotifiedChangelogIds";

    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(2);

    // Wird ein alter Changelog nachträglich sichtbar (z. B. ungelistet -> gelistet), ist das kein Release
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);

    private const int PageSize = 20;
    private const int MaxSingleNotifications = 3;
    private const int RememberedIds = 200;

    // Muss bis zum Prozessende leben, sonst verschwindet der Mutex
    private static Mutex _mutex;

    public static bool IsSupported
    {
        get
        {
            try
            {
                return AppNotificationManager.IsSupported();
            }
            catch (Exception e)
            {
                Debug.WriteLine(e);
                return false;
            }
        }
    }

    /// <summary>
    /// Ob Windows Benachrichtigungen der App anzeigt (Einstellungen > System > Benachrichtigungen).
    /// </summary>
    public static bool HasPermission
    {
        get
        {
            try
            {
                return AppNotificationManager.Default.Setting == AppNotificationSetting.Enabled;
            }
            catch (Exception e)
            {
                Debug.WriteLine(e);
                return true;
            }
        }
    }

    /// <summary>
    /// Aus der normalen App heraus: Autostart und Hintergrundprozess an die Einstellung anpassen.
    /// </summary>
    public static void Apply()
    {
        if (!IsSupported)
        {
            return;
        }

        bool wanted = PushNotifications.WantsChangelogs();
        _ = SetStartupTaskAsync(wanted);

        if (wanted)
        {
            StartIfNotRunning();
        }
        // Ausgeschaltet: Der laufende Prozess merkt das bei der nächsten Prüfung und beendet sich
    }

    private static void StartIfNotRunning()
    {
        if (Mutex.TryOpenExisting(MutexName, out Mutex existing))
        {
            existing.Dispose();
            return;
        }

        try
        {
            // Aus dem Paket gestartet, läuft der neue Prozess mit derselben Paket-Identität
            Process.Start(new ProcessStartInfo(Environment.ProcessPath, Argument) { UseShellExecute = false });
        }
        catch (Exception e)
        {
            Debug.WriteLine($"Starting the changelog watcher failed: {e}");
        }
    }

    /// <summary>
    /// Hat der Nutzer den Autostart in den Windows-Einstellungen abgeschaltet (DisabledByUser), bleibt das so.
    /// </summary>
    private static async Task SetStartupTaskAsync(bool enabled)
    {
        try
        {
            var task = await global::Windows.ApplicationModel.StartupTask.GetAsync(StartupTaskId);

            if (enabled && task.State == global::Windows.ApplicationModel.StartupTaskState.Disabled)
            {
                await task.RequestEnableAsync();
            }
            else if (!enabled && task.State == global::Windows.ApplicationModel.StartupTaskState.Enabled)
            {
                task.Disable();
            }
        }
        catch (Exception e)
        {
            Debug.WriteLine($"Startup task failed: {e}");
        }
    }

    /// <summary>
    /// Die Schleife des Hintergrundprozesses. Kehrt zurück, wenn schon einer läuft oder die Benachrichtigungen aus sind.
    /// </summary>
    public static async Task RunAsync()
    {
        _mutex = new Mutex(false, MutexName, out bool createdNew);

        if (!createdNew || !IsSupported)
        {
            return;
        }

        while (PushNotifications.WantsChangelogs())
        {
            bool success = await CheckAsync();
            ReleaseMemory();
            await Task.Delay(success ? CheckInterval : RetryInterval);
        }
    }

    [DllImport("kernel32.dll")]
    private static extern bool SetProcessWorkingSetSize(IntPtr process, nint minimumSize, nint maximumSize);

    /// <summary>
    /// Der Prozess wartet fast nur. Zwischen den Prüfungen gibt er seinen Arbeitsspeicher an Windows zurück,
    /// sonst stehen im Task-Manager dauerhaft rund 100 MB für ein paar HTTP-Abfragen.
    /// </summary>
    private static void ReleaseMemory()
    {
        try
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            SetProcessWorkingSetSize(Process.GetCurrentProcess().Handle, -1, -1);
        }
        catch (Exception e)
        {
            Debug.WriteLine(e);
        }
    }

    private static async Task<bool> CheckAsync()
    {
        var result = await Web.GetChangelogsPageAsync(null, null, "publishedAt,desc", 0, PageSize);

        if (!result.Success)
        {
            return false;
        }

        DateTime now = DateTime.UtcNow;
        var released = result.Items
            .Where(c => !c.IsUpcoming && now - ReleaseTime(c) < MaxAge)
            .ToList();

        // Beim allerersten Lauf nur merken, was es schon gibt, sonst kommt ein Schwall alter Releases
        string stored = Preferences.Default.Get(NotifiedIdsKey, (string)null);
        bool firstRun = stored == null;
        var notified = (stored ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();

        var fresh = released
            .Where(c => !notified.Contains(c.id.ToString()))
            .OrderBy(ReleaseTime)
            .ToList();

        if (!firstRun && fresh.Count > 0 && PushNotifications.WantsChangelogs())
        {
            await ShowAsync(fresh);
        }

        notified.AddRange(fresh.Select(c => c.id.ToString()));
        Preferences.Default.Set(NotifiedIdsKey, string.Join(",", notified.TakeLast(RememberedIds)));
        return true;
    }

    private static DateTime ReleaseTime(ChangelogContext changelog)
    {
        return (changelog.upcoming ? changelog.releaseAt ?? changelog.publishedAt : changelog.publishedAt).ToUniversalTime();
    }

    private static async Task ShowAsync(List<ChangelogContext> changelogs)
    {
        if (changelogs.Count > MaxSingleNotifications)
        {
            Show(new AppNotificationBuilder()
                .AddText($"{changelogs.Count} new updates")
                .AddText(string.Join(", ", changelogs.Select(c => c.title).Reverse())));
            return;
        }

        // Der App-Name ist nur Beiwerk, ohne ihn geht es auch
        var apps = await Web.GetAppsAsync();

        foreach (var changelog in changelogs)
        {
            var builder = new AppNotificationBuilder()
                .AddArgument("changelog", changelog.id.ToString())
                .AddText(changelog.title);

            if (!string.IsNullOrWhiteSpace(changelog.description))
            {
                builder.AddText(changelog.description);
            }

            string appName = apps.FirstOrDefault(a => a.id == changelog.appId)?.name;

            if (!string.IsNullOrWhiteSpace(appName))
            {
                builder.SetAttributionText(appName);
            }

            Show(builder);
        }
    }

    private static void Show(AppNotificationBuilder builder)
    {
        try
        {
            AppNotificationManager.Default.Show(builder.BuildNotification());
        }
        catch (Exception e)
        {
            Debug.WriteLine($"Showing a notification failed: {e}");
        }
    }
}

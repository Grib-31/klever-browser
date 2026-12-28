using Microsoft.Win32;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Klever;

static class DefaultBrowser
{
    internal const string AppName = "Клевер";
    internal const string Client = @"Software\Clients\StartMenuInternet\Klever";
    internal const string ProgId = "Klever.URL";
    internal const string Capabilities = Client + @"\Capabilities";

    // Register the portable EXE's current path in HKCU. Do not write UserChoice
    // or replace the user's associations. Windows presents the selection itself.
    internal static void Register(RegistryKey root, string exe)
    {
        string quoted = "\"" + exe + "\"";
        void Put(string path, string name, string value)
        {
            using var key = root.CreateSubKey(path, true);
            key.SetValue(name, value, RegistryValueKind.String);
        }
        Put(Client, "", AppName);
        Put(Client + @"\DefaultIcon", "", quoted + ",0");
        Put(Client + @"\shell\open\command", "", quoted);
        Put(Capabilities, "ApplicationName", AppName);
        Put(Capabilities, "ApplicationDescription", "Клевер — веб-браузер для Windows");
        Put(Capabilities, "ApplicationIcon", quoted + ",0");
        Put(Capabilities + @"\Startmenu", "StartMenuInternet", "Klever");
        Put(Capabilities + @"\URLAssociations", "http", ProgId);
        Put(Capabilities + @"\URLAssociations", "https", ProgId);
        string protocol = @"Software\Classes\" + ProgId;
        Put(protocol, "", "Клевер URL");
        Put(protocol, "URL Protocol", "");
        Put(protocol + @"\DefaultIcon", "", quoted + ",0");
        Put(protocol + @"\shell\open\command", "", quoted + " --open-url \"%1\"");
        Put(@"Software\RegisteredApplications", AppName, Capabilities);
    }

    [DllImport("shell32.dll")]
    static extern void SHChangeNotify(uint eventId, uint flags, IntPtr item1, IntPtr item2);

    internal static void OpenSettings()
    {
        string exe = Environment.ProcessPath ?? throw new InvalidOperationException("Не найден путь к Клеверу");
        Register(Registry.CurrentUser, exe);
        SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero);
        string page = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
            ? "ms-settings:defaultapps?registeredAppUser=" + Uri.EscapeDataString(AppName)
            : "ms-settings:defaultapps";
        Process.Start(new ProcessStartInfo(page) { UseShellExecute = true })?.Dispose();
    }
}

sealed partial class Browser
{
    readonly Queue<string> externalLinks = new();

    internal bool AcceptExternalUrl(string url)
    {
        if (exiting || ExternalLinks.Parse(url) is not { } valid) return false;
        if (ready)
        {
            ShowExisting();
            if (exiting) return false;
        }
        externalLinks.Enqueue(valid);
        if (ready) DrainExternalUrls();
        return true;
    }

    void DrainExternalUrls(bool coldStart = false)
    {
        while (externalLinks.TryDequeue(out var url))
        {
            if (coldStart && tabs.Count == 1 && selected.Url.Length == 0 && !selected.IsPrivate)
                Navigate(selected, url);
            else NewTab(url); // External OS links always open in normal tabs.
            coldStart = false;
        }
    }

    void ChooseDefaultBrowser()
    {
        if (test || Environment.GetCommandLineArgs().Contains("--dev"))
        {
            Notify("Выбор браузера по умолчанию доступен в обычной версии Клевера");
            return;
        }
        try { DefaultBrowser.OpenSettings(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException or System.Security.SecurityException)
        { Notify("Не удалось открыть настройки Windows: " + ex.Message); }
    }
}

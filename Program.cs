using System.Reflection;
using System.Text.Json;
using Microsoft.Web.WebView2.WinForms;

namespace Klever;

static class Program
{
    internal static Stream Resource(string file) =>
        Assembly.GetExecutingAssembly().GetManifestResourceStream(file) ?? throw new FileNotFoundException(file);

    internal static string Read(string file)
    {
        using var reader = new StreamReader(Resource(file));
        return reader.ReadToEnd();
    }

    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        bool linkLaunch = args.Length > 0 && args[0] == "--open-url";
        string? link = linkLaunch ? (args.Length == 2 ? ExternalLinks.Parse(args[1]) : null)
            : args.Length == 1 ? ExternalLinks.Parse(args[0]) : null;
        if (linkLaunch && link == null) { Environment.ExitCode = 2; return; }
        bool test = !linkLaunch && (args.Contains("--smoke") || args.Contains("--bench") || args.Contains("--startup-check") || args.Contains("--frames"));
        bool dev = !linkLaunch && !test && args.Contains("--dev");
        string instance = @"Local\Klever_Desktop" + (test ? "_test" : dev ? "_dev" : "");
        using var mutex = new Mutex(true, instance, out bool first);
        string pipe = ExternalLinks.PipeName(instance);
        using var wake = new EventWaitHandle(false, EventResetMode.AutoReset, instance + "_show", out bool canWake);
        if (!first)
        {
            if (link != null)
            {
                if (!ExternalLinks.SendAsync(pipe, link).GetAwaiter().GetResult())
                    MessageBox.Show("Клевер не подтвердил приём ссылки. Если браузер закрывается, дождитесь завершения и повторите переход.", "Клевер");
            }
            else if (!canWake) wake.Set();
            else MessageBox.Show("Закройте окно предыдущей версии Клевера и повторите запуск.", "Клевер");
            return;
        }
        try
        {
            var profile = test ? Path.Combine(Path.GetTempPath(), "Klever-test-" + Guid.NewGuid())
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), dev ? "KleverDev" : "Klever", "Profile");
            if(args.Contains("--startup-check") && Guid.TryParse(args.Last(),out var checkId))
                profile=Path.Combine(Path.GetTempPath(),"Klever-launch-check-"+checkId);
            Directory.CreateDirectory(profile);
            using var browser = new Browser(profile, test);
            if (link != null) browser.AcceptExternalUrl(link);
            // Create the handle on the UI thread before accepting requests.
            _ = browser.Handle;
            using var stop = new CancellationTokenSource();
            var links = ExternalLinks.ListenAsync(pipe, async (url, token) =>
            {
                if (browser.IsDisposed || !browser.IsHandleCreated) return false;
                try
                {
                    // ACK only after the UI actually accepted the link. A closing or
                    // disposed browser must reject it so the caller can retry.
                    return await browser.InvokeAsync<bool>(() =>
                        !token.IsCancellationRequested && browser.AcceptExternalUrl(url), token).ConfigureAwait(false);
                }
                catch (InvalidOperationException) { return false; }
            }, stop.Token);
            var listener = ThreadPool.RegisterWaitForSingleObject(wake, (_, _) =>
            {
                if (!browser.IsHandleCreated || browser.IsDisposed) return;
                try { browser.BeginInvoke(browser.ShowExisting); }
                catch (InvalidOperationException) { }
            }, null, Timeout.Infinite, false);
            try { Application.Run(browser); }
            finally
            {
                stop.Cancel();
                listener.Unregister(null);
                try { links.GetAwaiter().GetResult(); }
                catch (OperationCanceledException) { }
            }
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Клевер"); }
    }
}

sealed class Tab(int id)
{
    public readonly int Id = id;
    public PrivateSession? PrivateSession { get; init; }
    public bool IsPrivate => PrivateSession != null;
    public string Url = "", Title = "";
    public WebView2? View;
    public VideoFrameState? VideoFrames;
    public bool Busy, Suspending, Audio, Muted, Asleep, Back, Forward;
    public bool Parked, Keep, SafeGet, CanDrop;
    public int ScrollY;
    public string RestoreUrl = "";
    public double Zoom = 1, PanelScale = 1;
    public Size MenuClip;
    public DateTime Inactive = DateTime.UtcNow;
}

sealed record Visit(string url, string title, DateTime date);

sealed class Prefs
{
    public bool blockAds {get;set;} = true;
    public List<string> allowedSites {get;set;} = [];
    public string shieldRevision {get;set;} = "";
    public JsonElement? options { get; set; }
    public List<Visit> history { get; set; } = [];
    public List<DownloadItem> transfers { get; set; } = [];
    public List<string> session { get; set; } = [];
    public int active { get; set; }
    public bool maximized { get; set; }
    public int width { get; set; }
    public int height { get; set; }

    public int Number(string name, int fallback) =>
        options is JsonElement o && o.TryGetProperty(name, out var item) &&
        item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out int n) ? n : fallback;

    public bool On(string name, bool fallback = false) =>
        options is JsonElement o && o.TryGetProperty(name, out var item) ? item.ValueKind == JsonValueKind.True : fallback;

    public static Prefs Load(string file)
    {
        if (!File.Exists(file)) return new();
        try { return JsonSerializer.Deserialize<Prefs>(File.ReadAllText(file)) ?? new(); }
        catch (JsonException) { File.Move(file, file + ".broken-" + DateTime.UtcNow.Ticks); return new(); }
    }

    public void Save(string file)
    {
        File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(this));
        File.Move(file + ".tmp", file, true);
    }

    public Prefs Snapshot()
    {
        var copy = (Prefs)MemberwiseClone();
        copy.history = [..history];
        copy.transfers = [..transfers];
        copy.allowedSites = [..allowedSites];
        return copy;
    }
}

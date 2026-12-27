using Microsoft.Web.WebView2.Core;

namespace Klever;

// Each group of private tabs owns an off-the-record environment in an isolated
// temporary directory. Never fall back to the ordinary browser environment.
sealed class PrivateSession
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "Klever-InPrivate-" + Guid.NewGuid().ToString("N"));
    Task<CoreWebView2Environment>? environment;
    bool ending;
    int cleanupQueued;

    internal Task<CoreWebView2Environment> GetEnvironment()
    {
        if (ending) throw new InvalidOperationException("Приватный сеанс закрыт");
        return environment ??= Create();
    }

    async Task<CoreWebView2Environment> Create()
    {
        var result = await CoreWebView2Environment.CreateAsync(null, folder,
            new CoreWebView2EnvironmentOptions {
                AdditionalBrowserArguments = "--disable-features=AudioServiceOutOfProcess"
            });
        result.BrowserProcessExited += (_, _) => { if (ending) QueueCleanup(); };
        if (ending) QueueCleanup();
        return result;
    }

    internal void End()
    {
        if (ending) return;
        ending = true;
        if (environment != null) QueueCleanup();
    }

    void QueueCleanup()
    {
        if (Interlocked.Exchange(ref cleanupQueued, 1) != 0) return;
        _ = Task.Run(async () => {
            try { if (environment != null) await environment; } catch { }
            var expected = Path.GetFullPath(folder);
            var parent = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
            if (!string.Equals(Path.GetDirectoryName(expected), parent, StringComparison.OrdinalIgnoreCase) ||
                !Path.GetFileName(expected).StartsWith("Klever-InPrivate-", StringComparison.Ordinal)) return;
            for (int retry = 0; retry < 12; retry++)
            {
                await Task.Delay(retry == 0 ? 1500 : 500);
                try { if (Directory.Exists(expected)) Directory.Delete(expected, true); return; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        });
    }
}

sealed partial class Browser
{
    PrivateSession? privateSession;
    readonly Dictionary<CoreWebView2DownloadOperation, PrivateSession> privateDownloads = [];

    bool HasPrivateDownloads(PrivateSession session) => privateDownloads.Values.Contains(session);

    void EndPrivateSession(PrivateSession session)
    {
        foreach (var operation in privateDownloads.Where(p => p.Value == session).Select(p => p.Key).ToArray())
        {
            try { if (operation.State == CoreWebView2DownloadState.InProgress) operation.Cancel(); }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
            privateDownloads.Remove(operation);
        }
        session.End();
        if (privateSession == session) privateSession = null;
    }

    // Downloaded files are intentional disk writes, but their metadata must
    // never go into the ordinary download history or saved preferences.
    async void OnPrivateDownload(Tab t, CoreWebView2DownloadStartingEventArgs e)
    {
        e.Handled = true;
        using var pending = e.GetDeferral();
        await Task.Yield();
        await saveDialogs.WaitAsync();
        try
        {
            if (exiting || !tabs.Contains(t) || t.PrivateSession == null) { e.Cancel = true; return; }
            var path = ChooseDownloadPath(e.ResultFilePath);
            if (path == null) { e.Cancel = true; return; }
            e.ResultFilePath = path;
            var operation = e.DownloadOperation;
            privateDownloads[operation] = t.PrivateSession;
            operation.StateChanged += (_, _) => {
                if (operation.State != CoreWebView2DownloadState.InProgress) privateDownloads.Remove(operation);
            };
            Notify("Приватная загрузка: файл сохранится на диск без записи в историю");
        }
        catch (Exception) { e.Cancel = true; Notify("Не удалось сохранить приватную загрузку"); }
        finally { saveDialogs.Release(); }
    }
}

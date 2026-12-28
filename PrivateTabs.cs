using Microsoft.Web.WebView2.Core;

namespace Klever;

// Each group of private tabs owns an off-the-record environment in an isolated
// temporary directory. Never fall back to the ordinary browser environment.
sealed class PrivateSession
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "Klever-InPrivate-" + Guid.NewGuid().ToString("N"));
    Task<CoreWebView2Environment>? environment;
    bool ending;
    internal Task<bool> Cleanup { get; private set; } = Task.FromResult(true);
    internal string Folder => folder;

    internal Task<CoreWebView2Environment> GetEnvironment()
    {
        if (ending) throw new InvalidOperationException("Приватный сеанс закрыт");
        return environment ??= CoreWebView2Environment.CreateAsync(null, folder,
            new CoreWebView2EnvironmentOptions {
                AdditionalBrowserArguments = "--disable-features=AudioServiceOutOfProcess"
            });
    }

    internal Task<bool> End()
    {
        if (ending) return Cleanup;
        ending = true;
        if (environment is not { } pending) return Cleanup;
        // The UI thread remains alive until this task finishes at graceful shutdown.
        return Cleanup = Task.Run(async () => {
            try { await pending.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (TimeoutException) { return false; }
            catch (Exception) { /* A failed creation may have left a partial directory. */ }
            var expected = Path.GetFullPath(folder);
            var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
            if (!string.Equals(Path.GetDirectoryName(expected), parent, StringComparison.OrdinalIgnoreCase) ||
                !Path.GetFileName(expected).StartsWith("Klever-InPrivate-", StringComparison.Ordinal)) return false;
            for (int retry = 0; retry < 16; retry++)
            {
                // Let WebView2 release the browser process and locks after disposing the last controller.
                await Task.Delay(retry == 0 ? 500 : 400);
                try { if (Directory.Exists(expected)) Directory.Delete(expected, true); return true; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            return false;
        });
    }
}

sealed partial class Browser
{
    PrivateSession? privateSession;
    readonly Dictionary<CoreWebView2DownloadOperation, PrivateSession> privateDownloads = [];
    readonly List<Task<bool>> privateCleanupTasks = [];
    bool shutdownComplete;

    async Task FinishPrivateShutdown()
    {
        // FormClosing was cancelled; the message loop must keep pumping until pending
        // controller creation and disposal are complete.
        await Task.Yield();
        bool cleaned = (await Task.WhenAll(privateCleanupTasks)).All(result => result);
        if (!cleaned && test)
        {
            Environment.ExitCode = 1;
            if (File.Exists("smoke.log")) File.AppendAllText("smoke.log", Environment.NewLine + "Private profile cleanup failed" + Environment.NewLine);
        }
        shutdownComplete = true;
        Close();
    }

    bool HasPrivateDownloads(PrivateSession session) => privateDownloads.Values.Contains(session);

    void EndPrivateSession(PrivateSession session)
    {
        foreach (var operation in privateDownloads.Where(p => p.Value == session).Select(p => p.Key).ToArray())
        {
            try { if (operation.State == CoreWebView2DownloadState.InProgress) operation.Cancel(); }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
            privateDownloads.Remove(operation);
        }
        privateCleanupTasks.RemoveAll(t => t.IsCompletedSuccessfully && t.Result);
        privateCleanupTasks.Add(session.End());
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

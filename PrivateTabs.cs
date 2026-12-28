using Microsoft.Web.WebView2.Core;

namespace Klever;

// Each group of private tabs owns an off-the-record environment in an isolated
// temporary directory. Never fall back to the ordinary browser environment.
sealed class PrivateSession
{
    const string Prefix = "Klever-InPrivate-";
    readonly string folder = Path.Combine(Path.GetTempPath(), Prefix + Guid.NewGuid().ToString("N"));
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
        // A tab can close before creation finishes. Keep the cleanup alive for as
        // long as the application runs, not merely for the shutdown grace period.
        return Cleanup = Task.Run(() => CleanupAfterCreation(folder, pending));
    }

    internal static async Task<bool> CleanupAfterCreation(string folder, Task pending)
    {
        try { await pending.ConfigureAwait(false); }
        catch (Exception) { /* A failed creation may have left a partial directory. */ }
        var expected = Path.GetFullPath(folder);
        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        var name = Path.GetFileName(expected);
        if (!string.Equals(Path.GetDirectoryName(expected), parent, StringComparison.OrdinalIgnoreCase) ||
            !name.StartsWith(Prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(name[Prefix.Length..], "N", out _)) return false;
        for (int retry = 0; retry < 16; retry++)
        {
            // Let WebView2 release the browser process and locks after disposing the last controller.
            await Task.Delay(retry == 0 ? 500 : 400).ConfigureAwait(false);
            try { Directory.Delete(expected, true); return true; }
            catch (DirectoryNotFoundException) { return true; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return false;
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
        bool cleaned = false;
        try
        {
            // Only the whole-window exit has a deadline. Closing a tab must not
            // abandon creation/cleanup while ordinary tabs remain open.
            cleaned = (await Task.WhenAll(privateCleanupTasks).WaitAsync(TimeSpan.FromSeconds(15))).All(result => result);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException) { }
        finally
        {
            try
            {
                if (!cleaned && test)
                {
                    Environment.ExitCode = 1;
                    if (File.Exists("smoke.log")) File.AppendAllText("smoke.log", Environment.NewLine + "Private profile cleanup failed or timed out" + Environment.NewLine);
                }
            }
            finally
            {
                shutdownComplete = true;
                Close();
            }
        }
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

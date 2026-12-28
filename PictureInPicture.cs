using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using System.Runtime.InteropServices;

namespace Klever;

sealed class VideoFrameState
{
    internal readonly HashSet<CoreWebView2Frame> Frames = [];
    internal bool Incomplete, PendingConfiguration;
    internal readonly string PreferenceEvent = "klever:pip-" + Guid.NewGuid().ToString("N");
}

sealed partial class Browser
{
    // Do not turn on web messages or expose host objects to arbitrary sites.
    // The overlay invokes the native HTML video API in the original document
    // (also in eligible iframes); the runtime owns the always-on-top window.
    static readonly Lazy<string> PipOverlay = new(() => Program.Read("picture-in-picture.js"));
    long pipRevision;

    // Page scripts remain isolated from the browser's IPC. A per-controller,
    // monotonic preference update applies to documents already loaded, too.
    async Task ApplyPipPreference(VideoFrameState state, Func<string, Task<string>> execute)
    {
        try
        {
            var value = prefs.On("pip", true) ? "true" : "false";
            string script = $"window.dispatchEvent(new CustomEvent('{state.PreferenceEvent}'," +
                $"{{detail:{{enabled:{value},revision:{pipRevision}}}}}));";
            await execute(script).WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotImplementedException or
            NotSupportedException or COMException or TimeoutException)
        { /* Documents can navigate, sleep or close while a preference is being applied. */ }
    }

    void ChangePipPreference()
    {
        pipRevision++;
        foreach (var tab in tabs.ToArray()) RefreshPipPreference(tab);
    }

    void RefreshPipPreference(Tab tab)
    {
        if (exiting || tab.IsPrivate || tab.VideoFrames is not { } state ||
            tab.View is not { IsDisposed: false } view || view.CoreWebView2 is not { } page) return;
        // Don't wake background pages merely to change a setting. Apply when
        // their existing controllers resume, before their next hover.
        if (tab.Asleep || tab.Suspending)
        {
            state.PendingConfiguration = true;
            return;
        }
        state.PendingConfiguration = false;
        _ = ApplyPipPreference(state, page.ExecuteScriptAsync);
        foreach (var frame in state.Frames.ToArray())
        {
            try
            {
                if (frame.IsDestroyed() == 0) _ = ApplyPipPreference(state, frame.ExecuteScriptAsync);
            }
            catch (Exception ex) when (ex is InvalidOperationException or COMException) { }
        }
    }

    void RefreshPipIfPending(Tab tab)
    {
        if (tab.VideoFrames?.PendingConfiguration == true) RefreshPipPreference(tab);
    }

    async Task InstallPictureInPicture(Tab tab, WebView2 view, CoreWebView2 page)
    {
        if (tab.IsPrivate) return;
        var state = tab.VideoFrames = new VideoFrameState();
        void AddFrame(CoreWebView2Frame frame)
        {
            if (!state.Frames.Add(frame)) return;
            frame.Destroyed += (_, _) => state.Frames.Remove(frame);
            try
            {
                frame.FrameCreated += (_, e) => AddFrame(e.Frame);
                frame.DOMContentLoaded += (_, _) => {
                    if (!exiting && !view.IsDisposed && tab.View == view)
                        _ = ApplyPipPreference(state, frame.ExecuteScriptAsync);
                };
            }
            catch (Exception ex) when (ex is NotImplementedException or NotSupportedException or COMException)
            { state.Incomplete = true; }
        }
        page.FrameCreated += (_, e) => AddFrame(e.Frame);
        page.DOMContentLoaded += (_, _) => {
            if (!exiting && !view.IsDisposed && tab.View == view)
                _ = ApplyPipPreference(state, page.ExecuteScriptAsync);
        };
        // Refresh on completion as well; this also handles redirects.
        page.NavigationCompleted += (_, e) => {
            if (e.IsSuccess && !exiting && !view.IsDisposed && tab.View == view)
                _ = ApplyPipPreference(state, page.ExecuteScriptAsync);
        };
        view.Disposed += (_, _) => state.Frames.Clear();
        try
        {
            await page.AddScriptToExecuteOnDocumentCreatedAsync(
                PipOverlay.Value.Replace("klever:pip-preference", state.PreferenceEvent, StringComparison.Ordinal));
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotImplementedException or NotSupportedException or COMException)
        { /* Optional overlay must never stop ordinary navigation. */ }
    }

    const string PipProbe = "Boolean(document.pictureInPictureElement || window.documentPictureInPicture?.window)";

    // A paused or muted floating video is still in use. Never suspend or evict
    // its original controller. Read only a boolean; failures conservatively
    // postpone this sweep. Check child frames without sending page data out.
    async Task<bool> PictureInPictureActive(Tab tab, CoreWebView2 page)
    {
        try
        {
            var state = tab.VideoFrames;
            if (state?.Incomplete == true || state?.Frames.Count > 32) return true;
            var reads = new List<Task<string>> { page.ExecuteScriptAsync(PipProbe) };
            if (state != null)
                foreach (var frame in state.Frames.ToArray())
                    if (frame.IsDestroyed() == 0) reads.Add(frame.ExecuteScriptAsync(PipProbe));
            var values = await Task.WhenAll(reads).WaitAsync(TimeSpan.FromMilliseconds(850));
            return values.Any(value => value != "false");
        }
        catch (Exception ex) when (ex is InvalidOperationException or COMException or TimeoutException or NotImplementedException or NotSupportedException)
        { return true; }
    }
    // Isolated Windows smoke, using generated frames rather than an online
    // service, login, downloaded media, or the user's real profile.
    async Task VerifyPictureInPicture(List<string> log)
    {
        var before = selected;
        NewTab("https://perf.test/pip");
        var tab = selected;
        try
        {
            for (int i = 0; i < 100 && (tab.Busy || tab.View?.CoreWebView2 == null); i++)
                await Task.Delay(50);
            var page = tab.View?.CoreWebView2 ?? throw new Exception("PiP test page missing");
            if (page.Settings.IsWebMessageEnabled || page.Settings.AreHostObjectsAllowed)
                throw new Exception("PiP exposed the host bridge");
            if (await page.ExecuteScriptAsync("Boolean(document.pictureInPictureEnabled && HTMLVideoElement.prototype.requestPictureInPicture)") != "true")
            {
                log.Add("PiP API unavailable in this runtime; native window not tested");
                return;
            }
            await page.ExecuteScriptAsync("""
                (() => {
                  const video=document.createElement('video');video.muted=true;
                  Object.assign(video.style,{display:'block',width:'400px',height:'225px',margin:'20px'});
                  document.body.replaceChildren(video);
                  const c=document.createElement('canvas');c.width=400;c.height=225;
                  const g=c.getContext('2d');let n=0;
                  const draw=()=>{g.fillStyle=n++%2?'#217d58':'#286777';g.fillRect(0,0,400,225)};
                  draw();setInterval(draw,100);
                  video.srcObject=c.captureStream(10);video.play().catch(()=>{});
                })()
                """);
            async Task WaitFor(string expression)
            {
                for (int i = 0; i < 100; i++)
                {
                    if (await page.ExecuteScriptAsync(expression) == "true") return;
                    await Task.Delay(50);
                }
                throw new Exception("PiP condition failed: " + expression);
            }
            await WaitFor("document.querySelector('video').videoWidth>0");
            var point = await page.ExecuteScriptAsync("""
                (()=>{const r=document.querySelector('video').getBoundingClientRect();
                    return {type:'mouseMoved',x:r.x+100,y:r.y+100}})()
                """);
            await page.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", point);
            await WaitFor("Boolean(document.querySelector('[data-klever-pip]')?.getBoundingClientRect().width)");
            await WaitFor("""
                (()=>{const v=document.querySelector('video').getBoundingClientRect(),
                    r=document.querySelector('[data-klever-pip]').getBoundingClientRect();
                    return Math.abs(Math.min(innerWidth,v.right)-r.right-8)<=1 &&
                        Math.abs(Math.max(0,v.top)+8-r.top)<=1})()
                """);
            await Task.Delay(3300);
            await WaitFor("getComputedStyle(document.querySelector('[data-klever-pip]')).display==='none'");
            var nextPoint = await page.ExecuteScriptAsync("""
                (()=>{const r=document.querySelector('video').getBoundingClientRect();
                    return {type:'mouseMoved',x:r.x+120,y:r.y+100}})()
                """);
            await page.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", nextPoint);
            await WaitFor("Boolean(document.querySelector('[data-klever-pip]')?.getBoundingClientRect().width)");
            var center = System.Text.Json.JsonSerializer.Deserialize<double[]>(await page.ExecuteScriptAsync("""
                (()=>{const r=document.querySelector('[data-klever-pip]').getBoundingClientRect();
                    return [r.x+r.width/2,r.y+r.height/2]})()
                """))!;
            foreach (var type in new[] { "mousePressed", "mouseReleased" })
                await page.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
                    System.Text.Json.JsonSerializer.Serialize(new { type, x=center[0], y=center[1], button="left", clickCount=1 }));
            await WaitFor("Boolean(document.pictureInPictureElement)");
            await page.ExecuteScriptAsync("document.pictureInPictureElement.pause()");
            SelectTab(before);
            if (!await PictureInPictureActive(tab,page))
                throw new Exception("Paused background PiP was not protected from memory saving");
            // Exercise the real settings checkbox rather than directly editing
            // the stored options or invoking the video API from the test.
            await shell.CoreWebView2.ExecuteScriptAsync("""
                show('settings');document.querySelector('[data-key=pip]').click()
                """);
            await WaitFor("!document.pictureInPictureElement");
            if (prefs.On("pip", true) || await PictureInPictureActive(tab,page))
                throw new Exception("Disabled PiP still active or preference did not save");
            await shell.CoreWebView2.ExecuteScriptAsync("show('')");
            SelectTab(tab);
            await page.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", point);
            await Task.Delay(300);
            if (await page.ExecuteScriptAsync("Boolean(document.querySelector('[data-klever-pip]')?.getBoundingClientRect().width)") != "false")
                throw new Exception("PiP button visible while disabled");
            await shell.CoreWebView2.ExecuteScriptAsync("""
                show('settings');document.querySelector('[data-key=pip]').click();show('')
                """);
            for (int i = 0; i < 100 && !prefs.On("pip",true); i++) await Task.Delay(50);
            await page.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", nextPoint);
            await WaitFor("Boolean(document.querySelector('[data-klever-pip]')?.getBoundingClientRect().width)");
            log.Add("PiP upper-right, idle fade, native popup, background protection, live settings toggle and exit OK");
        }
        finally
        {
            CloseTab(tab);
            if (tabs.Contains(before)) SelectTab(before);
        }
    }
}

using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using System.Runtime.InteropServices;

namespace Klever;

sealed class VideoFrameState
{
    internal readonly HashSet<CoreWebView2Frame> Frames = [];
    internal bool Incomplete;
}

sealed partial class Browser
{
    // Do not turn on web messages or expose host objects to arbitrary sites.
    // The overlay invokes the native HTML video API in the original document
    // (also in eligible iframes); the runtime owns the always-on-top window.
    static readonly Lazy<string> PipOverlay = new(() => Program.Read("picture-in-picture.js"));

    async Task InstallPictureInPicture(Tab tab, WebView2 view, CoreWebView2 page)
    {
        if (tab.IsPrivate) return;
        var state = tab.VideoFrames = new VideoFrameState();
        void AddFrame(CoreWebView2Frame frame)
        {
            if (!state.Frames.Add(frame)) return;
            frame.Destroyed += (_, _) => state.Frames.Remove(frame);
            try { frame.FrameCreated += (_, e) => AddFrame(e.Frame); }
            catch (Exception ex) when (ex is NotImplementedException or NotSupportedException or COMException)
            { state.Incomplete = true; }
        }
        page.FrameCreated += (_, e) => AddFrame(e.Frame);
        view.Disposed += (_, _) => state.Frames.Clear();
        try { await page.AddScriptToExecuteOnDocumentCreatedAsync(PipOverlay.Value); }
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
            await page.ExecuteScriptAsync("document.exitPictureInPicture()");
            await WaitFor("!document.pictureInPictureElement");
            if (await PictureInPictureActive(tab,page))
                throw new Exception("Closed PiP still protected from memory saving");
            log.Add("Picture-in-picture overlay, native popup, muted/paused background protection and exit OK");
        }
        finally
        {
            CloseTab(tab);
            if (tabs.Contains(before)) SelectTab(before);
        }
    }
}

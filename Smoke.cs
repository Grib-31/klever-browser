using System.Diagnostics;
using Microsoft.Web.WebView2.Core;

namespace Klever;
sealed partial class Browser
{
    int testSyncCount;
    Func<string,string?>? testSavePath;
    TaskCompletionSource<int>? tabRendered;
    void RegisterTestPage(CoreWebView2 page)
    {
        page.AddWebResourceRequestedFilter("https://perf.test/*", CoreWebView2WebResourceContext.All);
        page.AddWebResourceRequestedFilter("https://shield-redirect.test/*", CoreWebView2WebResourceContext.All);
        page.AddWebResourceRequestedFilter("https://ads.doubleclick.net/klever-check*",CoreWebView2WebResourceContext.All);
        page.WebResourceRequested += (_, e) => {
            var uri = new Uri(e.Request.Uri);
            if(uri.Host is not ("perf.test" or "shield-redirect.test" or "ads.doubleclick.net"))return;
            string path = uri.AbsolutePath;
            if(path is "/klever-check" or "/ads/ads.js" or "/article.txt"){
                e.Response=engine.CreateWebResourceResponse(new MemoryStream("ok"u8.ToArray()),200,"OK",
                   "Content-Type: text/plain\r\nAccess-Control-Allow-Origin: *\r\nCache-Control: no-store");
                return;
            }
            string html = "<!doctype html><meta charset=utf-8><title>Test " + path +
                "</title><link rel=icon href=data:,><style>article{background:linear-gradient(90deg,#eef,#fff);padding:10px}</style>" +
                string.Concat(Enumerable.Repeat("<article><h2>Клевер</h2><p>Тестовая страница</p></article>", 250));
            e.Response = engine.CreateWebResourceResponse(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(html)),
                200, "OK", "Content-Type: text/html; charset=utf-8");
        };
    }

    async Task VerifyShield(List<string> log)
    {
        if(shieldError.Length>0)throw new Exception(shieldError);
        NewTab("https://perf.test/shield");
        var target=selected;
        async Task Probe(string expected)
        {
            for(int i=0;i<150 && (target.Busy || target.View?.CoreWebView2==null);i++)await Task.Delay(50);
            var page=target.View!.CoreWebView2;
            await page.ExecuteScriptAsync("""
                (async()=>{
                  window.probe=null;
                  const node=document.createElement("aside");node.className="ad-slot";document.body.append(node);
                  const fetchOK=async url=>{try{return await (await fetch(url)).text()==='ok'}catch{return false}};
                  window.probe=[getComputedStyle(node).display==='none',await fetchOK('/ads/ads.js'),await fetchOK('https://ads.doubleclick.net/klever-check'),await fetchOK('/article.txt')];
                })()
                """);
            string result="null";
            for(int i=0;i<100 && result=="null";i++){await Task.Delay(30); result=await page.ExecuteScriptAsync("window.probe");}
            log.Add("CSS hidden, ad path loaded, ad host loaded, content loaded: "+result);
            if(result!=expected)throw new Exception("Unexpected shield state: "+result);
        }
        await Probe("[true,false,false,true]");
        var oldExceptions = prefs.allowedSites.ToArray();
        await shell.CoreWebView2.ExecuteScriptAsync("show('shield')");
        if (await shell.CoreWebView2.ExecuteScriptAsync("document.querySelector('[data-shield=site]')?.dataset.domain") != "\"perf.test\"")
            throw new Exception("Shield initially displays wrong domain");
        Navigate(target, "https://shield-redirect.test/shield");
        for (int i = 0; i < 100 && (target.Busy || syncQueued ||
            await shell.CoreWebView2.ExecuteScriptAsync("document.querySelector('[data-shield=site]')?.dataset.domain") != "\"shield-redirect.test\""); i++)
            await Task.Delay(50);
        if (await shell.CoreWebView2.ExecuteScriptAsync("document.querySelector('[data-shield=site]')?.dataset.domain") != "\"shield-redirect.test\"")
            throw new Exception("Shield panel failed to refresh after domain change");
        Receive(System.Text.Json.JsonSerializer.SerializeToElement(new {
            cmd = "shield", tabId = target.Id, arg = new { action = "site", domain = "perf.test" }
        }));
        if (installing || !prefs.allowedSites.SequenceEqual(oldExceptions))
            throw new Exception("Stale shield command changed a different domain");
        await shell.CoreWebView2.ExecuteScriptAsync("show('')");
        Navigate(target, "https://perf.test/shield");
        for (int i = 0; i < 100 && target.Busy; i++) await Task.Delay(50);
        await ConfigureShield("site", target, "perf.test");
        log.Add("Shield panel updates domain and rejects stale exception command");
        target.Busy=true;target.View!.Reload();
        await Probe("[false,true,true,true]");
        await ConfigureShield("reset", target);
        target.Busy=true;target.View.Reload();
        await Probe("[true,false,false,true]");
        CloseTab(target);
    }

    async Task MeasurePages(List<string> log)
    {
        var pages = new List<Tab>();
        for (int i = 0; i < 5; i++)
        {
            NewTab("https://perf.test/" + i);
            pages.Add(selected);
            for (int j = 0; j < 100 && (selected.Busy||!selected.Title.Contains("Test")); j++) await Task.Delay(60);
            if (selected.Busy || selected.View == null || !selected.Title.Contains("Test"))
                throw new Exception("Test page not loaded: " + selected.Title);
        }
        var times = new List<double>();
        for (int i = 0; i < 20; i++)
        {
            tabRendered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var watch = Stopwatch.StartNew();
            SelectTab(pages[i % pages.Count]);
            int marked = await tabRendered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            if (marked != selected.Id || !selected.View!.Visible)
                throw new Exception($"Active tab mismatch {marked} vs {selected.Id}, visible {selected.View!.Visible}");
            tabRendered = null;
            times.Add(watch.Elapsed.TotalMilliseconds);
            await Task.Delay(40);
        }
        times.Sort();
        log.Add($"5 loaded local pages, 20 switches to active tab marker: median {times[10]:F1} ms, max {times[^1]:F1} ms");
    }
    async Task MeasureTabs(List<string> log)
    {
        var first = tabs[0];
        var watch = Stopwatch.StartNew();
        int initial = testSyncCount;
        for (int i = 0; i < 36; i++) NewTab();
        for (int i = 0; i < 80; i++) SelectTab(tabs[i % tabs.Count]);
        SelectTab(first);
        foreach (var t in tabs.Skip(1).Reverse().ToArray()) CloseTab(t);
        await Task.Delay(1);
        await shell.CoreWebView2.ExecuteScriptAsync("document.querySelector('#tabs').childElementCount");
        log.Add($"Burst 36 open, 80 switches, 36 close: {watch.Elapsed.TotalMilliseconds:F0} ms, {testSyncCount-initial} tab messages");
    }

    async Task Smoke()
    {
        var log = new List<string>();
        async Task<string> Js(string js) => await shell.CoreWebView2.ExecuteScriptAsync(js);
        async Task Preview(string name)
        {
            await Task.Delay(420);
            await using var target = File.Create(Path.Combine("preview", name + ".jpg"));
            await shell.CoreWebView2.CapturePreviewAsync(Microsoft.Web.WebView2.Core.CoreWebView2CapturePreviewImageFormat.Jpeg, target);
        }
        async Task Wait(Func<bool> done)
        {
            for (int i = 0; i < 100; i++) { if (done()) return; await Task.Delay(100); }
            throw new Exception("Timeout: " + selected.Url + " " + selected.Title);
        }
        async Task UiContrast(string mode)
        {
            foreach(var selector in new[]{"[data-go=menu]","#rail .brand","#addTab","[data-go=sidebar]","#windowKeys [data-go=quit]"})
            {
                string point=await Js("(()=>{const r=document.querySelector('"+selector+"').getBoundingClientRect();return {type:'mouseMoved',x:r.x+r.width/2,y:r.y+r.height/2}})()");
                string state="";
                for(int attempt=0;attempt<4;attempt++){
                    await shell.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",point);
                    await Task.Delay(255);
                    state=await Js("(()=>{const b=document.querySelector('"+selector+"'),s=getComputedStyle(b);return [b.matches(':hover'),s.backgroundColor,s.color,s.outlineStyle,s.backgroundImage]})()");
                    if(state.StartsWith("[true")&&state.Contains("rgb(255, 255, 255)"))break;
                }
                log.Add(mode+" "+selector+" "+state);
                if(!state.StartsWith("[true")||!state.Contains("rgb(255, 255, 255)"))throw new Exception("Hover contrast "+selector);
                if(selector=="#rail .brand"&&!state.Contains("rgba(0, 0, 0, 0)"))throw new Exception("Logo background");
                if(selector=="[data-go=menu]")await Preview("hover-"+mode);
            }
            await shell.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent","{\"type\":\"mouseMoved\",\"x\":480,\"y\":135}");
        }
        try
        {
            Directory.CreateDirectory("preview");
            await Task.Delay(2180);
            await Wait(()=>cover==null);
            await startupFilter.Task;
            // Check registration without touching real URL associations or Windows defaults.
            string registryTest = @"Software\KleverTest-" + Guid.NewGuid().ToString("N");
            try
            {
                using var root = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(registryTest);
                const string testExe = @"C:\Program Files\Клевер\Klever.exe";
                DefaultBrowser.Register(root, testExe);
                using var apps = root.OpenSubKey(@"Software\RegisteredApplications");
                using var capabilities = root.OpenSubKey(DefaultBrowser.Capabilities + @"\URLAssociations");
                using var command = root.OpenSubKey(@"Software\Classes\" + DefaultBrowser.ProgId + @"\shell\open\command");
                if (!Equals(apps?.GetValue(DefaultBrowser.AppName), DefaultBrowser.Capabilities) ||
                    !Equals(capabilities?.GetValue("http"), DefaultBrowser.ProgId) ||
                    !Equals(capabilities?.GetValue("https"), DefaultBrowser.ProgId) ||
                    !Equals(command?.GetValue(""), "\"" + testExe + "\" --open-url \"%1\""))
                    throw new Exception("Default browser registry");
                using var associations = root.OpenSubKey(@"Software\Microsoft\Windows\Shell\Associations");
                if (associations != null) throw new Exception("Registration overwrote default selection");
            }
            finally { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(registryTest, false); }
            if (await Js("show('settings');!!document.querySelector('[data-go=defaultBrowser]')") != "true")
                throw new Exception("Default browser settings button");
            await Preview("default-browser-settings");
            await Js("show('')");
            var initial = selected;
            var savedClosed = closed.Reverse().ToArray();
            const string external = "https://perf.test/external?x=1&y=2#part";
            var previousEngine = await Js("p.engine");
            await Js("window.externalTestEngine=p.engine;p.engine='DuckDuckGo';appearance()");
            if (ExternalLinks.Parse("javascript:alert(1)") != null || ExternalLinks.Parse("https://user@perf.test/") != null ||
                ExternalLinks.Parse("file:///C:/test.html") != null ||
                ExternalLinks.Parse("https://perf.test/" + new string('я', 6000)) != null || ExternalLinks.Parse(external) != external)
                throw new Exception("External link validation");
            // Simulate the asynchronous private shutdown interval without closing the test window.
            var beforeReject = tabs.Count;
            exiting = true;
            bool rejected;
            try { rejected = !await ExternalLinks.SendAsync(ExternalLinks.PipeName(@"Local\Klever_Desktop_test"), external); }
            finally { exiting = false; }
            if (!rejected || tabs.Count != beforeReject || externalLinks.Count != 0)
                throw new Exception("IPC acknowledged a link while exiting");
            log.Add("Closing browser rejects external link over IPC");
            NewTab(incognito: true);
            var privateBeforeExternal = selected;
            if (!await ExternalLinks.SendAsync(ExternalLinks.PipeName(@"Local\Klever_Desktop_test"), external))
                throw new Exception("Single instance external link delivery");
            await Wait(() => selected != privateBeforeExternal && !selected.Busy && selected.View?.CoreWebView2 != null);
            if (selected.IsPrivate || selected.Url != external ||
                await Js("p.engine==='DuckDuckGo'&&urlOf('test query').startsWith(engines.DuckDuckGo)") != "true")
                throw new Exception("External URL or saved search engine");
            var externalTab = selected;
            // Deliver commands exactly as a stale shell message from the old private tab,
            // after the external link switched the native selection to a normal tab.
            const string privateRace = "https://perf.test/incognito-race";
            const string privateRaceNew = "https://perf.test/incognito-race-new";
            Receive(System.Text.Json.JsonSerializer.SerializeToElement(new { cmd = "open", arg = privateRace, tabId = privateBeforeExternal.Id }));
            await Wait(() => !privateBeforeExternal.Busy && privateBeforeExternal.View?.CoreWebView2 != null);
            if (selected != externalTab || externalTab.Url != external || privateBeforeExternal.Url != privateRace ||
                !privateBeforeExternal.View!.CoreWebView2.Profile.IsInPrivateModeEnabled)
                throw new Exception("Stale private navigation used the normal tab");
            Receive(System.Text.Json.JsonSerializer.SerializeToElement(new { cmd = "newUrl", arg = privateRaceNew, tabId = privateBeforeExternal.Id }));
            var privateRaceTab = selected;
            await Wait(() => !privateRaceTab.Busy && privateRaceTab.View?.CoreWebView2 != null);
            if (!privateRaceTab.IsPrivate || privateRaceTab.PrivateSession != privateBeforeExternal.PrivateSession ||
                privateRaceTab.Url != privateRaceNew || prefs.history.Any(v => v.url == privateRace || v.url == privateRaceNew))
                throw new Exception("Stale private new-tab navigation escaped the private session");
            CloseTab(privateRaceTab);
            CloseTab(privateBeforeExternal);
            SelectTab(externalTab);
            int afterClose = tabs.Count;
            Receive(System.Text.Json.JsonSerializer.SerializeToElement(new { cmd = "newUrl", arg = privateRaceNew, tabId = privateBeforeExternal.Id }));
            Receive(System.Text.Json.JsonSerializer.SerializeToElement(new { cmd = "open", arg = privateRace, tabId = privateBeforeExternal.Id }));
            Receive(System.Text.Json.JsonSerializer.SerializeToElement(new { cmd = "open", arg = privateRace }));
            if (tabs.Count != afterClose || externalTab.Url != external)
                throw new Exception("Missing or closed navigation source must be ignored");
            CloseTab(externalTab);
            SelectTab(initial);
            closed.Clear(); foreach (var url in savedClosed) closed.Push(url);
            prefs.history.RemoveAll(v => v.url == external);
            Send(new { prefs.history });
            await Js("p.engine=window.externalTestEngine;appearance()");
            if (await Js("p.engine") != previousEngine) throw new Exception("Restore search engine");
            log.Add("Default browser registration, external link IPC and search engine OK");
            log.Add("Stale private navigation stays private; missing/closed source ignored");
            if (await Js("""
                ['ftp://example.com/file','file:///C:/test file.txt','javascript:alert(1)','mailto:user@example.com',
                 'https://alice:secret@example.com/path','https://example.com:99999/token=private',
                 'https://example.com/private path','example.com:99999/token=private','example.com/private path','https: invalid','https ://alice:secret@example.com/path'].every(u=>urlOf(u,true)===''&&urlOf(u)==='') &&
                urlOf('example.com:8080',true)==='https://example.com:8080/' &&
                urlOf('localhost:8080',true)==='http://localhost:8080/' &&
                urlOf('https://example.com/path',true)==='https://example.com/path' &&
                urlOf('what is example.com')===engines[p.engine]+encodeURIComponent('what is example.com') &&
                urlOf('localhost documentation')===engines[p.engine]+encodeURIComponent('localhost documentation')
                """) != "true") throw new Exception("URL scheme validation");
            log.Add("Unsupported/invalid URL schemes and credentials rejected without search fallback; search and valid URLs OK");
            if (await Js("""
                urlOf('[fd00::1]:8080/private?token=SYNTHETIC')==='https://[fd00::1]:8080/private?token=SYNTHETIC' &&
                urlOf('[::1]:8080')==='http://[::1]:8080/' &&
                urlOf('[2001:db8::1]/path',true)==='https://[2001:db8::1]/path' &&
                urlOf('http://[fd00::1]:8080/path')==='http://[fd00::1]:8080/path' &&
                ['[fd00::1]:99999/private?token=SYNTHETIC','[2001:db8::1/private','[fd00::gg]/private',
                 '[fd00::1]/private path','2001:db8::1/private?token=SYNTHETIC','::1','2001:db8:0:0:0:0:0:1'].every(u=>urlOf(u)===''&&urlOf(u,true)==='') &&
                urlOf('IPv6 address')===engines[p.engine]+encodeURIComponent('IPv6 address') &&
                urlOf('13:40:00')===engines[p.engine]+encodeURIComponent('13:40:00')
                """) != "true") throw new Exception("IPv6 URL must not become a search query");
            log.Add("IPv6 URLs navigate directly or reject; no fallback to search");
            // A late creation must still be cleaned after the old five-second deadline.
            var delayedFolder = Path.Combine(Path.GetTempPath(), "Klever-InPrivate-" + Guid.NewGuid().ToString("N"));
            var creation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var delayedCleanup = PrivateSession.CleanupAfterCreation(delayedFolder, creation.Task);
            try
            {
                await Task.Delay(5300);
                if (delayedCleanup.IsCompleted) throw new Exception("Private cleanup abandoned pending creation");
                Directory.CreateDirectory(delayedFolder);
                File.WriteAllText(Path.Combine(delayedFolder, "synthetic-profile.txt"), "test");
                creation.SetResult();
                if (!await delayedCleanup.WaitAsync(TimeSpan.FromSeconds(10)) || Directory.Exists(delayedFolder))
                    throw new Exception("Late private profile was not cleaned");
            }
            finally { creation.TrySetResult(); }
            log.Add("Late private-profile creation cleanup OK");
            // InPrivate isolation: use local synthetic pages rather than a real search service.
            var beforePrivate = selected;
            var previousClosed = closed.Reverse().ToArray();
            bool restoreBefore = prefs.On("restore");
            NewTab("https://perf.test/incognito-normal");
            var normalPrivacy = selected;
            await Wait(()=>!normalPrivacy.Busy && normalPrivacy.View?.CoreWebView2 != null);
            var normalPage = normalPrivacy.View!.CoreWebView2;
            if (await Js("document.querySelector('#status').glyph==='globe'") != "true")
                throw new Exception("HTTPS scheme must not imply verified TLS");
            if(await normalPage.ExecuteScriptAsync("document.cookie='kleverNormal=normal; path=/';localStorage.setItem('kleverNormal','normal');document.cookie.includes('kleverNormal=normal')")!="true")
                throw new Exception("Normal test cookie");
            await Js("window.normalPalette=['--a','--b'].map(k=>document.documentElement.style.getPropertyValue(k));show('menu');document.querySelector('[data-go=newPrivate]').click()");
            await Wait(()=>selected.IsPrivate && !syncQueued);
            var firstPrivate = selected;
            if(await Js("document.body.classList.contains('incognito') && document.querySelector('.tab.selected span').textContent==='Новая вкладка инкогнито' && getComputedStyle(document.querySelector('#shade'),'::after').backgroundColor==='rgba(0, 0, 0, 0.4)' && urlOf('privacy test').startsWith(engines[p.engine])")!="true")
                throw new Exception("Private tab shell or selected engine");
            if(await Js("getComputedStyle(document.querySelector('h1 .privateLogo')).display!=='none' && getComputedStyle(document.querySelector('h1 .normalLogo')).display==='none' && document.querySelectorAll('h1 .privateLogo use[href=\\\"#privateLens\\\"]').length===2 && document.querySelector('h1 span').textContent==='Клевер'")!="true")
                throw new Exception("Private spy logo");
            if(await Js("document.querySelectorAll('#privateLens use').length===4 && [...document.querySelectorAll('h1 .privateLogo use')].every(l=>l.getAttribute('width')==='32' && l.getAttribute('height')==='32') && !!document.querySelector('h1 .privateLogo path[d=\\\"M41 68H59\\\"]')")!="true")
                throw new Exception("Private clover lenses or straight bridge");
            if(await Js("JSON.stringify(['--a','--b'].map(k=>document.documentElement.style.getPropertyValue(k)))===JSON.stringify(window.normalPalette.map(c=>'#'+[1,3,5].map(i=>Math.round(parseInt(c.slice(i,i+2),16)*0.6).toString(16).padStart(2,'0')).join('')))")!="true")
                throw new Exception("Private palette is not 40% darker");
            await Js("window.privateOriginalColors=[p.customColors,p.a,p.b];p.customColors=true;p.a='#abcdef';p.b='#123456';appearance()");
            if(await Js("document.documentElement.style.getPropertyValue('--a')==='#677b8f' && document.documentElement.style.getPropertyValue('--b')==='#0b1f34' && p.a==='#abcdef' && p.b==='#123456'")!="true")
                throw new Exception("Private custom gradient");
            await Js("[p.customColors,p.a,p.b]=window.privateOriginalColors;appearance()");
            if(await Js("""
                (()=>{
                    const previous=p.outlines[designKey()];
                    const svg=document.querySelector('h1 .privateLogo'),edges=[...svg.querySelectorAll('.privateEdge')];
                    const strokes=()=>edges.map(e=>getComputedStyle(e));
                    const check=(fn)=>edges.length===3&&strokes().every(fn);
                    try {
                        p.outlines[designKey()]={all:{...baseEdge(),type:'solid',palette:false,a:'#123456',width:2,alpha:70}};
                        applyDesign();
                        if(!check(s=>s.stroke==='rgb(18, 52, 86)'&&s.strokeWidth==='2px'&&s.strokeOpacity==='0.7'))return false;
                        p.outlines[designKey()].all.type='gradient';applyDesign();
                        if(!check(s=>s.stroke.includes('#privateOutline')))return false;
                        p.outlines[designKey()].all.type='off';applyDesign();
                        if(!check(s=>s.stroke==='none'))return false;
                        p.outlines[designKey()].all={...baseEdge(),type:'flow',play:'always'};
                        applyDesign();
                        if(animateUI()&&!document.hidden&&!document.querySelector('#privateOutline animateTransform').motionKey)return false;
                        return check(s=>s.stroke.includes('#privateOutline'))&&getComputedStyle(svg.querySelector('path[d="M41 68H59"]')).stroke.includes('#tint');
                    } finally {
                        if(previous===undefined)delete p.outlines[designKey()];else p.outlines[designKey()]=previous;
                        applyDesign();
                    }
                })()
                """)!="true") throw new Exception("Incognito logo contour settings");
            await Preview("incognito");
            await Js("search.value='https://perf.test/incognito-a';document.querySelector('#searchForm').requestSubmit()");
            await Wait(()=>!firstPrivate.Busy && firstPrivate.View?.CoreWebView2 != null);
            var privatePage = firstPrivate.View!.CoreWebView2;
            if(!privatePage.Profile.IsInPrivateModeEnabled || normalPage.Profile.IsInPrivateModeEnabled)
                throw new Exception("Private controller flag");
            if(await privatePage.ExecuteScriptAsync("!document.cookie.includes('kleverNormal=') && localStorage.getItem('kleverNormal')===null")!="true")
                throw new Exception("Normal data leaked into incognito");
            if(await privatePage.ExecuteScriptAsync("document.cookie='kleverPrivate=private; path=/';localStorage.setItem('kleverPrivate','private');document.cookie.includes('kleverPrivate=private')")!="true")
                throw new Exception("Private test cookie");
            var originalSavePath=testSavePath;
            var privateFile=Path.Combine(profile,"private-download-check.txt");
            int normalTransfers=prefs.transfers.Count;
            try
            {
                testSavePath=_=>privateFile;
                await privatePage.ExecuteScriptAsync("(()=>{const a=document.createElement('a');a.href=URL.createObjectURL(new Blob(['private-check']));a.download='private-check.txt';a.click()})()");
                await Wait(()=>File.Exists(privateFile)&&privateDownloads.Count==0);
                if(File.ReadAllText(privateFile)!="private-check" || prefs.transfers.Count!=normalTransfers ||
                    prefs.transfers.Any(d=>d.path==privateFile))throw new Exception("Private download entered ordinary history");
            }
            finally{testSavePath=originalSavePath;}
            await Js("send('newUrl','https://perf.test/incognito-b')");
            await Wait(()=>selected!=firstPrivate&&selected.IsPrivate);
            var secondPrivate=selected;
            await Wait(()=>!secondPrivate.Busy&&secondPrivate.View?.CoreWebView2!=null);
            if(secondPrivate.PrivateSession!=firstPrivate.PrivateSession ||
               await secondPrivate.View!.CoreWebView2.ExecuteScriptAsync("document.cookie.includes('kleverPrivate=private') && localStorage.getItem('kleverPrivate')==='private'")!="true")
                throw new Exception("Incognito tabs did not share private session");
            if(await normalPage.ExecuteScriptAsync("!document.cookie.includes('kleverPrivate=') && localStorage.getItem('kleverPrivate')===null")!="true")
                throw new Exception("Incognito data leaked into normal profile");
            await Js("p.restore=true;save()");
            await Wait(()=>prefs.On("restore"));
            Save();await pendingSave;
            if(prefs.history.Any(v=>v.url is "https://perf.test/incognito-a" or "https://perf.test/incognito-b") ||
                prefs.session.Any(url=>url is "https://perf.test/incognito-a" or "https://perf.test/incognito-b") ||
                File.ReadAllText(file).Contains("https://perf.test/incognito-a") || File.ReadAllText(file).Contains("https://perf.test/incognito-b"))
                throw new Exception("Private URL persisted");
            int reopenCount=closed.Count;
            CloseTab(secondPrivate);CloseTab(firstPrivate);
            if(closed.Count!=reopenCount || privateSession!=null)throw new Exception("Private tabs were stored for reopening");
            NewTab("https://perf.test/incognito-c",incognito:true);
            var freshPrivate=selected;
            await Wait(()=>!freshPrivate.Busy&&freshPrivate.View?.CoreWebView2!=null);
            if(freshPrivate.PrivateSession==firstPrivate.PrivateSession ||
                await freshPrivate.View!.CoreWebView2.ExecuteScriptAsync("!document.cookie.includes('kleverPrivate=') && localStorage.getItem('kleverPrivate')===null")!="true")
                throw new Exception("Private data survived last tab close");
            CloseTab(freshPrivate);
            if (!await firstPrivate.PrivateSession!.Cleanup || Directory.Exists(firstPrivate.PrivateSession.Folder) ||
                !await freshPrivate.PrivateSession!.Cleanup || Directory.Exists(freshPrivate.PrivateSession.Folder))
                throw new Exception("Private session directory cleanup");
            await Wait(()=>!syncQueued);
            if(await Js("!document.body.classList.contains('incognito') && JSON.stringify(['--a','--b'].map(k=>document.documentElement.style.getPropertyValue(k)))===JSON.stringify(window.normalPalette)")!="true")
                throw new Exception("Ordinary palette did not restore");
            if(await Js("getComputedStyle(document.querySelector('h1 .privateLogo')).display==='none' && getComputedStyle(document.querySelector('h1 .normalLogo')).display!=='none'")!="true")
                throw new Exception("Ordinary clover logo did not restore");
            if(await normalPage.ExecuteScriptAsync("document.cookie.includes('kleverNormal=normal') && localStorage.getItem('kleverNormal')==='normal'")!="true")
                throw new Exception("Normal data was altered");
            CloseTab(normalPrivacy);SelectTab(beforePrivate);
            closed.Clear();foreach(var previous in previousClosed)closed.Push(previous);
            prefs.history.RemoveAll(v=>v.url.StartsWith("https://perf.test/incognito-",StringComparison.Ordinal));
            Send(new{prefs.history});
            await Js("p.restore="+(restoreBefore?"true":"false")+";save()");
            await Wait(()=>prefs.On("restore")==restoreBefore);
            log.Add("InPrivate tabs: UI, separate cookie/storage, no saved history/session, shared session and fresh restart OK");
            await VerifyShield(log);
            await VerifyPictureInPicture(log);
            await Task.Delay(2400);
            Directory.CreateDirectory("preview");
            // Quick-link appearance must support both new and pre-v7 profiles.
            if(await Js("loadStyle({version:6,labels:false}).tileLayout==='icons' && loadStyle(null).tileLayout==='cards'")!="true")
                throw new Exception("Tile layout migration");
            if(await Js("document.body.dataset.tileLayout==='cards' && document.querySelectorAll('#shortcuts .tile').length===p.tiles.length+1")!="true")
                throw new Exception("Quick-link cards missing");
            await Js("""
                show("theme");section="tiles";renderStyle();
                function setTileOption(key,value){
                 const field=document.querySelector('[data-key='+key+']');
                 field.value=value;
                 field.dispatchEvent(new Event('input',{bubbles:true}));
                 field.dispatchEvent(new Event('change',{bubbles:true}));
                }
                setTileOption("tileLayout","icons");
                """);
            if(await Js("document.body.dataset.tileLayout==='icons' && p.tileLayout==='icons'")!="true")
                throw new Exception("Classic quick-link layout");
            if(await Js("getComputedStyle(document.querySelector('#shortcuts .tile span')).textShadow==='none'")!="true")
                throw new Exception("Icon tile caption shadow");
            await Js("""
                setTileOption("tileLayout","cards");
                setTileOption("tileBoard","compact");
                setTileOption("tileGap","16");
                """);
            if(await Js("document.body.dataset.tileLayout==='cards' && document.body.dataset.tileBoard==='compact' && p.tileGap===16 && getComputedStyle(document.querySelector('#shortcuts')).columnGap==='16px'")!="true")
                throw new Exception("Quick-link settings");
            if(await Js("getComputedStyle(document.querySelector('#shortcuts .tile span')).textShadow==='none'")!="true")
                throw new Exception("Card tile caption shadow");
            var tileWindowState = WindowState;
            var tileWindowSize = Size;
            try
            {
                WindowState = FormWindowState.Normal;
                Size = new Size(980, Math.Min(Screen.FromControl(this).WorkingArea.Height, 740));
                await Task.Delay(350);
                if (await Js("""
                    (()=>{const b=document.querySelector('#shortcuts .tile'),i=b.querySelector('i');
                    return innerWidth<=1040 && !document.querySelector('aside').hidden &&
                        i.offsetWidth===b.offsetWidth && i.offsetHeight===b.offsetHeight && i.offsetWidth>42;})()
                    """) != "true") throw new Exception("Narrow quick-link card dimensions");
            }
            finally { Size = tileWindowSize; WindowState = tileWindowState; }
            await Task.Delay(300);
            await Js("""
                setTileOption("tileBoard","auto");
                setTileOption("tileGap","10");
                show("");
                """);
            // The same palette must color every tile, even after changing both gradient stops.
            if(await Js("!Object.hasOwn(loadStyle({version:7,tileTint:'site'}),'tileTint')")!="true")
                throw new Exception("Legacy tile tint migration");
            await Js("""
                window.tilePaletteBefore=p.customColors;
                window.tileColorsBefore=[p.a,p.b];
                window.tileBackgroundBefore=getComputedStyle(document.querySelector('#shortcuts .tile i')).backgroundImage;
                p.customColors=true;p.a="#9a66ff";p.b="#19e4dd";appearance();
                """);
            if(await Js("(()=>{const backgrounds=[...document.querySelectorAll('#shortcuts .tile i')].map(e=>getComputedStyle(e).backgroundImage);return new Set(backgrounds).size===1&&backgrounds[0]!==window.tileBackgroundBefore&&backgrounds[0].includes('linear-gradient')})()")!="true")
                throw new Exception("Quick-link custom gradient");
            await Preview("tiles-custom");
            await Js("p.customColors=window.tilePaletteBefore;[p.a,p.b]=window.tileColorsBefore;appearance()");
            log.Add("Quick-link appearance, theme gradient and legacy migration OK");
            // Background options are separate from global appearance and leave glyphs opaque.
            if(await Js("loadStyle({version:8}).tileBackground==='theme' && loadStyle({version:8}).tileTransparency===0 && loadStyle({tileTransparency:200}).tileTransparency===100")!="true")
                throw new Exception("Tile background migration");
            await Js("""
                show("theme");section="tiles";renderStyle();
                setTileOption("tileBackground","gradient");
                setTileOption("tileColorA","#8b46c9");
                setTileOption("tileColorB","#13bba4");
                setTileOption("tileTransparency","35");
                window.customTileFill=getComputedStyle(document.querySelector('#shortcuts .tile i')).backgroundImage;
                """);
            if(await Js("p.tileBackground==='gradient' && p.tileColorA==='#8b46c9' && p.tileColorB==='#13bba4' && p.tileTransparency===35 && document.documentElement.style.getPropertyValue('--tile-opacity')==='65%' && window.customTileFill.includes('linear-gradient') && p.a===window.tileColorsBefore[0] && p.b===window.tileColorsBefore[1]")!="true")
                throw new Exception("Independent tile gradient");
            await Preview("tiles-fill-settings");
            await Js("""
                p.customColors=true;p.a="#ff5500";p.b="#35aaff";appearance();
                """);
            if(await Js("getComputedStyle(document.querySelector('#shortcuts .tile i')).backgroundImage===window.customTileFill")!="true")
                throw new Exception("Tile gradient changed with theme");
            await Js("""
                p.customColors=window.tilePaletteBefore;[p.a,p.b]=window.tileColorsBefore;appearance();
                setTileOption("tileBackground","solid");
                setTileOption("tileColorA","#3050c0");
                setTileOption("tileTransparency","0");
                window.tilePixel=()=>{
                  const canvas=document.createElement("canvas");canvas.width=canvas.height=1;
                  const ctx=canvas.getContext("2d");ctx.fillStyle=getComputedStyle(document.querySelector('#shortcuts .tile i')).backgroundColor;ctx.fillRect(0,0,1,1);
                  return [...ctx.getImageData(0,0,1,1).data]
                };
                """);
            if(await Js("getComputedStyle(document.querySelector('#shortcuts .tile i')).backgroundImage==='none' && JSON.stringify(window.tilePixel())==='[48,80,192,255]'")!="true")
                throw new Exception("Solid tile color");
            await Js("setTileOption('tileTransparency','50')");
            if(await Js("Math.abs(window.tilePixel()[3]-128)<=1")!="true")
                throw new Exception("Partial tile transparency");
            await Js("setTileOption('tileTransparency','100');show('')");
            if(await Js("window.tilePixel()[3]===0 && getComputedStyle(document.querySelector('#shortcuts .tile i')).opacity==='1'")!="true")
                throw new Exception("Transparent tile background");
            await Preview("tiles-clear");
            await Js("""
                p.tileBackground=defaults.tileBackground;p.tileTransparency=defaults.tileTransparency;
                p.tileColorA=defaults.tileColorA;p.tileColorB=defaults.tileColorB;
                appearance();save();
                """);
            log.Add("Independent gradient, solid fill, transparency and legacy defaults OK");

            await Preview("normal");
            await Js("show('settings');document.querySelector('[data-go=about]').click()");
            for(int i=0;i<50&&await Js("document.querySelectorAll('.notice pre').length")!="5";i++)await Task.Delay(100);
            if(await Js("document.querySelectorAll('.notice pre').length")!="5")throw new Exception("Missing third-party notices");
            log.Add("Version and component notices OK");
            await Js("show('')");
            ShowGreeting(true);
            await Task.Delay(720);
            if(cover==null||Controls.GetChildIndex(cover)!=0)throw new Exception("Greeting not on top");
            using(var shot=new Bitmap(cover.Width,cover.Height)){
                cover.DrawToBitmap(shot,cover.ClientRectangle);
                shot.Save(Path.Combine("preview","welcome.jpg"),System.Drawing.Imaging.ImageFormat.Jpeg);
            }
            cover.Skip();
            if(cover!=null)throw new Exception("Skip greeting");
            log.Add("Greeting and skip OK");
            if(await Js("getComputedStyle(document.querySelector('.tab span')).display!=='none'")!="true")throw new Exception("Missing title");
            log.Add("Bevel support: "+await Js("CSS.supports('corner-shape:bevel')"));
            await Js("""
                for(const url of ['youtube.com','github.com','vk.com','web.telegram.org','unused.test']){
                  document.querySelector('#pinAdd').click();
                  document.querySelector('#pinUrl').value=url;
                  document.querySelector('[data-go=savePin]').click();
                }
                document.querySelector('#pins button:last-child').dispatchEvent(new MouseEvent('contextmenu',{bubbles:true}));
                document.querySelector('[data-go=deletePin]').click();
                document.querySelector('#pinAdd').click()
                """);
            await Preview("sidebar");
            if(await Js("document.querySelectorAll('#pins button').length")!="4")throw new Exception("Sidebar pin failed");
            await Js("document.querySelector('#shield').click()");
            await Preview("shield");
            await Js("document.querySelector('#panelClose').click();document.querySelector('#addTab').click()");
            await Wait(()=>tabs.Count==2);
            await Task.Delay(180);
            if(await Js("!!document.querySelector('.tab [data-act=close]')")!="false")throw new Exception("Close button");
            await Js("document.querySelector('.tab.selected').dispatchEvent(new MouseEvent('dblclick',{bubbles:true,button:0}))");
            await Wait(()=>tabs.Count==1);
            log.Add("Sidebar add / remove and double click OK");
            await VerifySnapFrame(log);
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            {
                var previousState = WindowState;
                WindowState = FormWindowState.Maximized;
                await Task.Delay(180);
                var result = DwmGetWindowAttribute(Handle, 33, out int maximized, sizeof(int));
                WindowState = FormWindowState.Normal;
                await Task.Delay(180);
                result |= DwmGetWindowAttribute(Handle, 33, out int normal, sizeof(int));
                if (result != 0 || normal != 2 || maximized != 1)
                    throw new Exception($"Window corners: {normal}, {maximized}, {result}");
                log.Add("DWM corners: rounded window, square maximized");
                WindowState = previousState;
            }
            await Js("""
                window.railFrames=[];
                document.querySelector('[data-go=sidebar]').click();
                const now=performance.now();
                requestAnimationFrame(function tick(){
                 railFrames.push([document.querySelector('header').getBoundingClientRect().left,document.querySelector('#rail').getBoundingClientRect().right]);
                 if(performance.now()-now<330)requestAnimationFrame(tick)
                })
                """);
            await Wait(()=>left==0);
            log.Add("Sidebar intermediate frames "+await Js("railFrames.filter(([x,y])=>x>0&&x<56&&Math.abs(x-y)<1).length"));
            await Js("document.querySelector('[data-go=sidebar]').click()");
            await Wait(()=>left==56);
            log.Add("Sidebar toggle ok");
            log.Add("Manrope ready: " + await Js("Array.from(document.fonts).some(f=>f.family==='Manrope' && f.status==='loaded')"));
            await Js("document.querySelector('[data-go=menu]').click()");
            await Preview("menu");
            await Js("document.querySelector('#panelClose').click()");
            await Task.Delay(250);
            log.Add(await Js("document.body.innerText"));
            int Processes() => engine.GetProcessInfos().Count;
            Dictionary<int, double> Sample()
            {
                var totals = new Dictionary<int, double>();
                foreach (int id in engine.GetProcessInfos().Select(p => p.ProcessId).Append(Environment.ProcessId))
                {
                    try
                    {
                        using var process = Process.GetProcessById(id);
                        totals[id] = process.TotalProcessorTime.TotalMilliseconds;
                    }
                    catch (ArgumentException) { }
                    catch (InvalidOperationException) { }
                }
                return totals;
            }
            int one = Processes();
            for (int i = 0; i < 11; i++) NewTab();
            await Task.Delay(1200);
            if(await Js("getComputedStyle(document.querySelector('.tab span')).display==='none'")!="true") throw new Exception("Overflow tabs not collapsed");
            log.Add("Automatic compact tabs OK");
            log.Add($"WebView2 processes: one blank tab {one}, twelve blank tabs {Processes()}");
            log.Add("Input focus: " + await Js("document.activeElement.id"));
            var start = Sample();
            var watch = Stopwatch.StartNew();
            await Task.Delay(5000);
            var end = Sample();
            double elapsed = watch.Elapsed.TotalMilliseconds;
            if (start.Keys.ToHashSet().SetEquals(end.Keys))
                log.Add($"Idle CPU: {end.Values.Sum() - start.Values.Sum():F1} ms over {elapsed:F1} ms, host + WebView2");
            else log.Add("CPU sample invalid, process list changed");
            foreach (var t in tabs.Skip(1).Reverse().ToArray()) CloseTab(t);
            await MeasureTabs(log);
            await Task.Delay(200);
            await Js("document.getElementById('addTab').click()");
            await Wait(() => tabs.Count == 2);
            log.Add("new tab ok");
            await Js("document.querySelector('#themeBtn').click()");
            await Preview("catalog");
            await Js("document.querySelector('[data-mode=game]').click(); document.getElementById('panelClose').click()");
            await Preview("game");
            await UiContrast("Game");
            await Js("document.querySelector('#themeBtn').click()");
            await Preview("game-panel");
            await Js("document.querySelector('[data-section=edges]').click();document.querySelector('[data-paint=flow]').click()");
            await Preview("contour");
            var before=await Js("getComputedStyle(document.querySelector('#edgePreview .stroke em')).transform");
            await Task.Delay(150);
            var after=await Js("getComputedStyle(document.querySelector('#edgePreview .stroke em')).transform");
            if(before==after)throw new Exception("Stroke stationary");
            log.Add("Outline progress "+before+" to "+after);
            if(await Js("""
                (()=>{
                    const active=()=>document.querySelector('.tab.selected .stroke');
                    const animation=active().effect;
                    if(!animation||animation.effect.getTiming().iterations!==Infinity)return false;
                    const time=animation.currentTime;
                    changeEdge("seconds",7.5);
                    if(active().effect!==animation||Math.abs(animation.currentTime-time*1.5)>20)return false;
                    changeEdge("seconds",5);
                    changeEdge("play","auto");
                    if(active().effect!==animation||!document.querySelector("#addressForm .stroke em"))return false;
                    changeEdge("play","hover");
                    const outside=[...document.querySelectorAll("#rail [data-outlined], #tools [data-outlined]")]
                        .filter(el=>!el.matches(":hover,:focus-visible"));
                    if(!outside.length||outside.some(el=>el.querySelector(".stroke em")))return false;
                    changeEdge("play","always");
                    return outside.every(el=>el.querySelector(".stroke em"));
                })()
                """)!="true")throw new Exception("Flow modes or timing failed");
            log.Add("Continuous, selective, hover and speed change OK");
            await Js("""
                document.querySelector('[data-scope=one]').click();
                document.querySelector('[data-paint=solid]').click();
                const size=document.querySelector('[data-edge=width]');size.value=3;size.dispatchEvent(new Event('input',{bubbles:true}));size.dispatchEvent(new Event('change',{bubbles:true}));
                document.querySelector('[data-section=details]').click();
                document.querySelector('[data-form=tabForm][data-variant=pill]').click();
                document.querySelector('[data-formgroup=buttons]').click();
                document.querySelector('[data-form=buttonForm][data-variant=soft]').click();
                """);
            await Preview("shapes");
            if(await Js("document.querySelector('.tab.selected .stroke')?.dataset.paint==='solid'&&document.querySelector('#addressForm .stroke')?.dataset.paint==='flow'")!="true")throw new Exception("Edge override");
            await Js("document.querySelector('[data-section=details]').click()");
            await Preview("game-forms");
            await Js("document.querySelector('[data-section=edges]').click();document.querySelector('[data-mode=normal]').click()");
            if(await Js("!!document.querySelector('.tab .stroke')")!="false")throw new Exception("Mode isolation");
            await Js("document.querySelector('[data-mode=game]').click()");
            if(await Js("document.querySelector('.tab.selected .stroke')?.dataset.paint==='solid'")!="true")throw new Exception("Switch back");
            await Js("document.querySelector('[data-section=themes]').click()");
            await Js("document.querySelector('[data-theme=\"3\"]').click();document.querySelector('#panelClose').click()");
            await Preview("sakura");
            await Js("document.querySelector('#clock').click()");
            await Preview("clock");
            await Js("document.querySelector('[data-key=seconds]').click();document.querySelector('[data-key=hour12]').click()");
            if(await Js("!!document.querySelector('#clock time em') && !!document.querySelector('#clock time sup')")!="true")
                throw new Exception("Clock format failed");
            await Js("document.querySelector('[data-key=seconds]').click();document.querySelector('[data-key=hour12]').click()");
            foreach (var face in new[] {"flip","dial","line","sun","world","glass"})
            {
                await Js($"document.querySelector('[data-clocktype={face}]').click()");
                if (await Js($"!!document.querySelector('#clock .watch.{face}')") != "true")
                    throw new Exception("Clock failed: " + face);
                if (face != "glass") await Preview("clock-" + face);
            }
            foreach(var key in new[]{"week","memo","focus","time"}){
                await Js($"document.querySelector('[data-widget={key}]').click()");
                if(key!="time")await Preview("widget-"+key);
                if(key=="focus"){
                    await Js("document.querySelector('[data-focus=toggle]').click()");
                    await Task.Delay(1200);
                    if(await Js("secondsLeft()<1500")!="true")throw new Exception("Timer");
                    await Js("document.querySelector('[data-focus=reset]').click()");
                }
            }
            await Js("document.querySelector('[data-section=walls]').click();document.querySelector('[data-scene=coast]').click()");
            if(await Js("p.theme===4&&document.documentElement.style.getPropertyValue('--a')==='#ff3737'")!="true")throw new Exception("Wrong palette");
            log.Add("Sakura to Lighthouse palette OK");
            await Preview("coast");
            await Js("document.querySelector('[data-section=themes]').click();document.querySelector('[data-theme=\"5\"]').click();document.querySelector('#panelClose').click()");
            await Preview("midnight");
            await Js("document.querySelector('#themeBtn').click(); document.querySelector('[data-theme=\"1\"]').click()");
            await Preview("stag-game");
            await Js("document.querySelector('[data-mode=normal]').click();document.getElementById('panelClose').click()");
            await Task.Delay(260);
            await UiContrast("Normal");
            await Js("document.querySelector('#themeBtn').click(); document.querySelector('[data-theme=\"2\"]').click()");
            await Wait(() => prefs.Number("theme", -1) == 2);
            log.Add("theme ok");
            await Preview("bay");
            await Js("document.querySelector('[data-section=walls]').click();document.querySelector('[data-key=linkPalette]').click(); document.querySelector('[data-scene=stag]').click()");
            await Preview("forest");
            log.Add("Independent wallpaper: " + await Js("document.querySelector('#wall img')?.getAttribute('src')"));
            await Js("document.querySelector('[data-section=details]').click(); document.querySelector('[data-key=eco]').click()");
            await Preview("details");
            log.Add("Eco mode: " + await Js("document.body.classList.contains('eco')"));
            log.Add("panel overflow: " + await Js("document.querySelector('#content').scrollWidth - document.querySelector('#content').clientWidth"));
            var original = Size;
            Size = new Size(740, 490);
            await Js("document.querySelector('[data-section=themes]').click()");
            await Preview("small");
            log.Add("Small window overflow: " + await Js("document.querySelector('#content').scrollWidth - document.querySelector('#content').clientWidth"));
            Size = original;
            string[] images = ["dusk","stag","bay","blossom","coast","midnight","aurora"];
            for (int index = 0; index < images.Length; index++)
            {
                string name = images[index];
                await Js($"document.querySelectorAll('button[data-theme]')[{index}].click()");
                string? loaded = null;
                for (int n = 0; n < 30; n++)
                {
                    await Task.Delay(50);
                    loaded = await Js("document.querySelector('#wall img')?.getAttribute('src')");
                    if (loaded == $"\"{name}.jpg\"") break;
                }
                if (loaded != $"\"{name}.jpg\"") throw new Exception("Wallpaper failed: " + name);
            }
            log.Add("All 7 theme wallpapers ok");
            await Js("document.querySelector('[data-theme=\"2\"]').click()");
            await Js("document.querySelector('[data-section=details]').click();document.querySelector('[data-key=eco]').click()");
            await Js("document.getElementById('panelClose').click()");
            await Js("document.querySelector('#search').value='example.com'; document.querySelector('#searchForm').requestSubmit()");
            await Wait(() => !selected.Busy && selected.Url.Length > 0);
            log.Add(selected.Url + " " + selected.Title);
            if (prefs.history.Count == 0) throw new Exception("No successful navigation");
            await Task.Delay(350);
            if(await Js("document.querySelector('.tab.selected span').innerText.length>0 && !document.body.classList.contains('iconTabs')")!="true")throw new Exception("Missing website title");
            await Js("document.querySelector('[data-go=sidebar]').click()");
            await Wait(()=>left==0);
            await Wait(()=>selected.View?.Left==Edge);
            await Js("document.querySelector('[data-go=sidebar]').click()");
            await Wait(()=>left==56);
            await Wait(()=>selected.View?.Left==Edge+Px(56));
            log.Add("Website tab title and rail alignment OK");
            var tab = selected;
            NewTab();
            tab.Inactive = DateTime.UtcNow.AddMinutes(-6);
            await SleepTabs();
            log.Add("suspended: " + tab.View!.CoreWebView2.IsSuspended);
            SelectTab(tab);
            log.Add("resumed: " + !tab.View.CoreWebView2.IsSuspended);
            Ui("bookmark");
            await Task.Delay(400);
            Save();
            await pendingSave;
            var saved = Prefs.Load(file);
            if(saved.options!.Value.GetProperty("pins").GetArrayLength()!=4)throw new Exception("Pins not saved");
            var design=saved.options.Value.GetProperty("outlines").GetProperty("game-0");
            if(design.GetProperty("tab").GetProperty("width").GetInt32()!=3||
               design.GetProperty("all").GetProperty("type").GetString()!="flow"||
               saved.options.Value.GetProperty("buttonForm").GetString()!="soft")throw new Exception("Design was not saved");
            log.Add("Mode isolation, persisted stroke width, animation and shapes OK");
            log.Add("saved theme " + saved.Number("theme", -1) + ", bookmarks: " +
                saved.options!.Value.GetProperty("bookmarks").GetArrayLength());
            CloseTab(tab); Reopen();
            await Wait(() => !selected.Busy && selected.Url == tab.Url);
            log.Add("restore ok");
            await MeasurePages(log);
            var form=selected;
            await form.View!.CoreWebView2.ExecuteScriptAsync("const field=document.createElement('input');document.body.append(field);field.value='draft'");
            NewTab("https://perf.test/scroll");
            var article=selected;
            await Wait(()=>!article.Busy);
            await article.View!.CoreWebView2.ExecuteScriptAsync("window.scrollTo(0,480)");
            var kept=tabs.First(t=>t.Url=="https://perf.test/1");
            kept.Keep=true;
            NewTab();
            form.Inactive=article.Inactive=kept.Inactive=DateTime.UtcNow.AddMinutes(-16);
            await SleepTabs();
            if(!article.Parked || article.View!=null || form.View==null || kept.View==null || kept.Asleep)
                throw new Exception("Tab protection check failed");
            SelectTab(article);
            await Wait(()=>!article.Busy);
            await Task.Delay(250);
            if(await article.View!.CoreWebView2.ExecuteScriptAsync("scrollY")!="480")throw new Exception("Scroll not restored");
            SelectTab(form);
            if(await form.View!.CoreWebView2.ExecuteScriptAsync("field.value==='draft'")!="true")throw new Exception("Form lost");
            log.Add("Protected form, keep, discard, restore and scroll OK");
            var destination = Directory.CreateDirectory(Path.Combine(profile, "Мои загрузки")).FullName;
            SetDownloadFolder(destination);
            Ui("downloads");
            await Task.Delay(300);
            const string toggleAsk = "document.querySelector('[data-key=askDownload]').click()";
            await Js(toggleAsk);
            await Wait(()=>!prefs.On("askDownload",true));
            Ui("downloads");
            await selected.View!.CoreWebView2.ExecuteScriptAsync("const a=document.createElement('a');a.href=URL.createObjectURL(new Blob(['Klever']));a.download='Klever.txt';a.click();");
            await Wait(()=>prefs.transfers.Any(t=>t.status=="done"));
            var sample=prefs.transfers.First(d=>d.status=="done");
            if(Path.GetDirectoryName(sample.path)!=destination)throw new Exception("Wrong download folder");
            if (File.ReadAllText(sample.path)!="Klever") throw new Exception("Download mismatch");
            log.Add("Local download ok");
            NewTab();
            await Task.Delay(300);
            Ui("bookmarks");
            await Preview("bookmarks");
            if(await Js("document.querySelectorAll('.markGrid [data-entry]').length")!="1")throw new Exception("Bookmark icons");
            await Js("""
                document.querySelector('.markGrid [data-entry]').dispatchEvent(new MouseEvent('contextmenu',{bubbles:true}));
                document.querySelector('[data-pinmark]').click()
                """);
            if(await Js("document.querySelectorAll('#pins button').length")!="5")throw new Exception("Pin from bookmark");
            log.Add("Bookmark icon and pin from bookmark OK");
            Ui("history");
            await Preview("history");
            if(await Js(@"(()=>{
                const f=document.querySelector('#filter');
                f.value='no-match-klever-23456';
                f.dispatchEvent(new Event('input'));
                if(document.querySelector('#entries [data-entry]'))return false;
                f.dispatchEvent(new KeyboardEvent('keydown',{key:'Escape',bubbles:true}));
                return !f.value && panel==='history' && !!document.querySelector('#entries [data-entry]');
            })()")!="true")throw new Exception("Escape should reset history search");
            await Js("document.querySelector('#filter').value='example';document.querySelector('#filter').dispatchEvent(new Event('input'))");
            log.Add("History filter: " + await Js("document.querySelectorAll('[data-entry]').length"));
            await Js("document.querySelector('[data-forget]').click()");
            await Wait(()=>!prefs.history.Any(v=>v.url.Contains("example.com")));
            Ui("downloads");
            await Preview("downloads");
            if(await Js("document.querySelector('#downloadFolder').textContent===downloadFolder && downloadFolder.endsWith('Мои загрузки')")!="true")
                throw new Exception("Download folder label");
            log.Add("Transfer cards: " + await Js("document.querySelectorAll('.transfer').length"));
            await Js("document.querySelector('[data-file=remove]').click()");
            await Wait(()=>prefs.transfers.Count==0);
            if (!File.Exists(sample.path)) throw new Exception("Download removed with record");
            log.Add("Removal only affects the list");
            await Js(toggleAsk);
            await Wait(()=>prefs.On("askDownload"));
            int prompts = 0;
            string chosen = Path.Combine(profile, "Другой файл.txt");
            testSavePath = _ => ++prompts == 1 ? null : chosen;
            async Task RequestFile(string name)
            {
                NewTab("https://perf.test/" + name);
                var target = selected;
                await Wait(()=>target.View?.CoreWebView2 != null && !target.Busy);
                await target.View!.CoreWebView2.ExecuteScriptAsync(
                    "const a=document.createElement('a');a.href=URL.createObjectURL(new Blob(['SaveAs']));a.download='"+name+".txt';a.click();");
            }
            await RequestFile("cancel");
            await Wait(()=>prompts==1);
            await RequestFile("accept");
            await Wait(()=>prefs.transfers.Any(t=>t.status=="done"));
            if(prompts!=2 || prefs.transfers.Count!=1 || File.Exists(Path.Combine(destination,"cancel.txt")) ||
               prefs.transfers[0].path!=chosen || File.ReadAllText(chosen)!="SaveAs")
                throw new Exception("Save As mismatch");
            log.Add("Save As cancel and custom path OK");
            await Js("show('')");
            await Wait(()=>!slidingPanel && right==0);
            var site = selected.View!;
            int wide = site.Width;
            double initialZoom=site.ZoomFactor;
            await site.CoreWebView2.ExecuteScriptAsync("""
                document.body.innerHTML='<div style="position:fixed;inset:0;background:#bbddbb;display:grid;place-items:center"><div style="width:220px;height:130px;background:#993355"></div></div><div style="position:fixed;inset:0 auto 0 0;width:18%;background:white"><div style="background:#333;height:42px"></div></div>';
                window.widths=[innerWidth];addEventListener('resize',()=>widths.push(innerWidth))
                """);
            await Task.Delay(200);
            bool animated = await Js("animateUI()")=="true";
            await Js("""
                window.slideStats={frames:0,blended:0,gap:0,distortion:0,bottomGap:0,centerError:0,samples:0};
                window.measureSlide=()=>{
                    if(!panelSlide)return;
                    if(!slideLayer.hidden){
                        slideStats.frames++;
                        if(slideLayer.children.length>1)slideStats.blended++;
                        const img=slideLayer.firstElementChild, box=img.getBoundingClientRect();
                        const iw=img.naturalWidth||img.width,ih=img.naturalHeight||img.height;
                        slideStats.distortion=Math.max(slideStats.distortion,Math.abs(box.width*ih/iw-box.height));
                        if(img.tagName==="CANVAS" && slideStats.frames%8===0){
                            const pixels=img.getContext('2d').getImageData(Math.floor(iw/2),0,1,ih).data;
                            let first=ih,last=-1;
                            for(let y=0;y<ih;y++)if(pixels[4*y]>pixels[4*y+1]+55){first=Math.min(first,y);last=y}
                            if(last<0)throw Error('Missing center marker');
                            slideStats.samples++;
                            slideStats.centerError=Math.max(slideStats.centerError,Math.abs((first+last+1)*box.height/ih-slideLayer.clientHeight)/2);
                        }
                        slideStats.bottomGap=Math.max(slideStats.bottomGap,slideLayer.getBoundingClientRect().bottom-box.bottom);
                        slideStats.gap=Math.max(slideStats.gap,document.querySelector('#panel').getBoundingClientRect().left-slideLayer.getBoundingClientRect().right);
                    }
                    requestAnimationFrame(measureSlide);
                };
                show('menu');measureSlide()
                """);
            await Wait(()=>!slidingPanel && right>0 && site.Width<wide && site.Region==null);
            await Task.Delay(150);
            if(Math.Abs(site.ZoomFactor/initialZoom-site.Width/(double)wide)>.002)
                throw new Exception("Panel zoom mismatch");
            await Js("show('');measureSlide()");
            await Wait(()=>!slidingPanel && right==0 && site.Width==wide && slideOwner==null);
            await Task.Delay(150);
            var widths=System.Text.Json.JsonSerializer.Deserialize<int[]>(await site.CoreWebView2.ExecuteScriptAsync("window.widths"))!;
            log.Add("Menu page widths: "+string.Join(",",widths));
            log.Add("Menu animation: "+await Js("slideStats"));
            if(Math.Abs(site.ZoomFactor-initialZoom)>.0001 || Math.Abs(widths.First()-widths.Last())>1 ||
                (animated && await Js("slideStats.samples>=2 && slideStats.centerError<3 && slideStats.blended===0 && slideStats.distortion<1 && slideStats.gap<1 && slideStats.bottomGap<1 && slideLayer.hidden")!="true"))
                throw new Exception("Menu resize regression");
            await Js("show('menu');setTimeout(()=>show(''),70);setTimeout(()=>show('settings'),130)");
            await Task.Delay(600);
            await Wait(()=>!slidingPanel && right>0 && site.Width<wide && site.Region==null);
            await Js("show('')");
            await Wait(()=>!slidingPanel && right==0 && site.Width==wide && site.Region==null);
            const string switchOverlay="document.querySelector('[data-key=overlayMenu]').click()";
            await Js("show('settings')");
            await Wait(()=>!slidingPanel && right>0 && slideOwner==null);
            await Js(switchOverlay);
            await Wait(()=>prefs.On("overlayMenu") && overlayInset>0 && site.Region!=null && site.Width==wide);
            await Task.Delay(150);
            int captures=slideGeneration,changes=0;
            void CountChanges(object? sender,EventArgs e)=>changes++;
            site.SizeChanged+=CountChanges;
            site.ZoomFactorChanged+=CountChanges;
            await Js("show('')");
            await Wait(()=>!slidingPanel && overlayInset==0 && site.Region==null);
            await Js("show('menu')");
            await Wait(()=>!slidingPanel && overlayInset>0 && site.Region!=null);
            if(site.Region!.IsVisible(site.Width-1,10) || !site.Region.IsVisible(1,10))
                throw new Exception("Incorrect overlay bounds");
            await Js("show('settings')");
            await Wait(()=>!slidingPanel && overlayInset>0);
            await Task.Delay(150);
            site.SizeChanged-=CountChanges;
            site.ZoomFactorChanged-=CountChanges;
            if(changes!=0 || captures!=slideGeneration || site.Width!=wide ||
               Math.Abs(site.ZoomFactor-initialZoom)>.0001 ||
               await Js("document.querySelector('[data-key=overlayMenu]').checked")!="true")
                throw new Exception("Overlay changed the live viewport");
            log.Add("Overlay: no captures, resizes or zoom changes");
            await Js(switchOverlay);
            await Wait(()=>!prefs.On("overlayMenu") && right>0 && site.Region==null && site.Width<wide);
            await Js("show('')");
            await Wait(()=>!slidingPanel && right==0 && site.Width==wide && slideOwner==null);
            if (Environment.GetCommandLineArgs().Contains("--test-audio"))
            {
                var mediaTab = selected;
                var page = mediaTab.View!.CoreWebView2;
                await page.CallDevToolsProtocolMethodAsync("Runtime.evaluate", """
                    {"userGesture":true,"expression":"const ctx=new AudioContext(),tone=ctx.createOscillator(),gain=ctx.createGain();gain.gain.value=0.005;tone.connect(gain).connect(ctx.destination);tone.start();tone.stop(ctx.currentTime+1);"}
                    """);
                await Wait(()=>mediaTab.Audio);
                await Wait(()=>!mediaTab.Audio);
                await page.ExecuteScriptAsync("ctx.close()");
                log.Add("WebView2 audio playback started and stopped OK");
            }
            // Leave a real private controller open to exercise graceful whole-window shutdown.
            NewTab("https://perf.test/incognito-shutdown", incognito: true);
            await Wait(()=>!selected.Busy && selected.View?.CoreWebView2 != null);
            if (!Directory.Exists(selected.PrivateSession!.Folder)) throw new Exception("Missing private shutdown profile");
            log.Add("PASS");
        }
        catch (Exception ex) { log.Add(ex.ToString()); Environment.ExitCode = 1; }
        File.WriteAllLines("smoke.log", log);
        Close();
    }
}

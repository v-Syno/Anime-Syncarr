// Anime Syncarr for the web client served by Jellyfin.
(() => {
    'use strict';
    if (window.animeSyncarrWeb) return;
    window.animeSyncarrWeb = true;
    const root = 'AnimeSyncarr/Web/';
    const guid = id => /^[a-f0-9]{32}$/i.test((id || '').replaceAll('-', ''));
    const identity = () => window.ApiClient?.getCurrentUserId?.() || '';
    const same = (a, b) => a.replaceAll('-', '').toLowerCase() === b.replaceAll('-', '').toLowerCase();
    const element = (tag, text) => {
        const el = document.createElement(tag);
        if (text) el.textContent = text;
        return el;
    };
    async function request(path, body) {
        const client = window.ApiClient;
        const url = client.getUrl(path);
        if (new URL(url, location.href).origin !== location.origin) throw Error('Different server');
        const options = {url, type:body ? 'POST' : 'GET', dataType:'json'};
        if (body) Object.assign(options, {contentType:'application/json', data:JSON.stringify(body)});
        return client.ajax(options);
    }
    const season = id => request(root + 'Season/' + id);
    let current, closeTimer, pageKey = '', button, playback, account = '';
    const queue = [];
    const panel = element('div');
    panel.id = 'animeSyncarrRating';
    const shadow = panel.attachShadow({mode:'open'});
    const style = element('style', `
        :host{--accent:var(--uiAccentColor,#8b5cf6);--base:var(--darkerGradientPoint,#080812);--surface:var(--lighterGradientPoint,#151024);
            --top:calc(var(--appBarHeight,5em) + 12px + env(safe-area-inset-top));
            position:fixed;inset:var(--top) max(1rem,env(safe-area-inset-right)) auto auto;
            z-index:2147483646;color:white;font-size:15px;font-family:inherit;line-height:1.4;letter-spacing:normal;text-align:left}
        section{background:linear-gradient(140deg,var(--surface),var(--base));border:1px solid #ffffff30;
            border-color:color-mix(in srgb,var(--accent) 48%,transparent);border-radius:18px;box-shadow:0 12px 42px #0009;
            box-sizing:border-box;width:min(348px,calc(100vw - 2rem));padding:16px;max-height:calc(100dvh - var(--top) - 12px);overflow:auto}
        header{display:flex;justify-content:space-between;align-items:center;gap:8px}
        strong{font-size:18px;font-weight:650}
        strong:before{content:"★";margin-right:8px;color:var(--accent)}
        small{display:block;color:#cfcadd;overflow-wrap:anywhere;margin-top:6px;font-size:13px}
        button,select{font:inherit;color:inherit;background:#ffffff10;border:1px solid #ffffff12;border-radius:10px;cursor:pointer}
        select{color-scheme:dark;background:var(--surface);width:100%;padding:8px;margin-top:12px}
        button{min-height:42px;padding:4px 10px}
        header button{background:transparent;color:#d4cce6;font-size:14px}
        div{display:grid;gap:6px;grid-template-columns:repeat(5,1fr);margin:12px 0}
        div button{font-weight:600;font-variant-numeric:tabular-nums}
        button:hover,button[aria-pressed=true]{background:var(--accent);color:white}
        :focus-visible{outline:2px solid var(--accent);outline-offset:2px}
        button:disabled{opacity:.6}
        @media(max-height:450px){:host{top:8px}section{max-height:calc(100dvh - 16px);padding:10px}}
    `);
    const card = element('section');
    card.setAttribute('role','dialog');
    card.setAttribute('aria-label','Anime rating');
    shadow.append(style,card);
    function mount() {
        const full = document.fullscreenElement;
        const parent = full && full.tagName !== 'VIDEO' ? full : document.body;
        if (parent && panel.parentNode !== parent) parent.append(panel);
    }
    function close() {
        clearTimeout(closeTimer);
        current = null;
        panel.remove();
        if (queue.length) show(queue.shift());
    }
    function offer(job) {
        if (!job.targets.length || job.user !== identity()) return;
        if (current) queue.push(job);
        else show(job);
    }
    function show(job) {
        if (job.user !== identity()) return;
        current = job;
        const head = element('header'), title = element('strong'), dismiss = element('button', job.manual ? 'Close' : 'Skip');
        dismiss.onclick = close;
        head.append(title,dismiss);
        const name = element('small',job.name);
        const select = element('select'), grid = element('div'), note = element('small');
        note.setAttribute('role','status');
        select.setAttribute('aria-label','What to rate');
        job.targets.forEach((t,i) => select.add(new Option(t.label + (t.score ? ' · '+t.score+'/10' : ''),String(i))));
        select.hidden = job.targets.length === 1;
        card.replaceChildren(head,name,select,grid,note);
        function render() {
            const t = job.targets[select.selectedIndex];
            title.textContent = 'Rate ' + t.label;
            note.textContent = t.episode ? 'Episode ratings stay in Anime Syncarr.' :
                'Season scores sync to linked lists when Live sync is on.';
            if (job.remaining) note.textContent = job.remaining + (job.remaining === 1 ? ' episode' : ' episodes') + ' left before season scoring. Episode ratings stay local.';
            if (job.unmapped) note.textContent = 'Map all local episodes to unlock season scoring.';
            grid.replaceChildren();
            for (let i=1;i<=10;i++) {
                const pick = element('button',String(i));
                pick.setAttribute('aria-label',i+' out of 10');
                pick.setAttribute('aria-pressed',String(t.score === i));
                pick.onclick = async () => {
                    if (job.user !== identity() || current !== job) return;
                    clearTimeout(closeTimer);
                    select.disabled = true;
                    for (const b of grid.children) b.disabled = true;
                    try {
                        await request(root+'Rate',{Key:t.key,Episode:t.episode,Score:i});
                        if (current !== job) return;
                        note.textContent = 'Saved '+i+'/10';
                        if (button) button.title = 'Rate season';
                        closeTimer = setTimeout(close,850);
                    } catch {
                        if (current !== job) return;
                        note.textContent = 'Could not save. Check the mapping or try again.';
                        select.disabled = false;
                        for (const b of grid.children) b.disabled = false;
                    }
                };
                grid.append(pick);
            }
        }
        select.onchange = render;
        render();
        mount();
        if (job.manual) dismiss.focus();
        else closeTimer = setTimeout(close,20000);
    }
    card.onpointerenter = () => { if (!card.querySelector('select').disabled) clearTimeout(closeTimer); };
    card.onpointerleave = () => {
        if (current && !current.manual && !card.querySelector('select').disabled) closeTimer = setTimeout(close,12000);
    };
    card.addEventListener('keydown', e => {
        if (e.key === 'Escape') { e.stopPropagation(); close(); }
    });
    document.addEventListener('fullscreenchange', () => { if (current) mount(); });
    function partTarget(part,split) {
        return {key:part.Key,episode:0,score:part.Score,
            label:split ? 'E'+part.First+'–'+(part.First+part.Count-1) : 'season'};
    }
    function completed(user, data) {
        if (!data.Enabled || !data.Prompts.Seasons || !data.Season.Complete) return;
        const parts = data.Season.Parts;
        for (const p of parts) if (!p.Score)
            offer({user,name:p.Name,targets:[partTarget(p,parts.length>1)]});
    }
    async function manual(user,id) {
        const data = await season(id);
        if (!data.Enabled || user !== identity() || !pageKey.endsWith(id)) return;
        const {Parts:parts,Complete:done} = data.Season;
        const targets = done ? parts.map(p => partTarget(p,parts.length>1)) : [];
        let remaining = 0;
        for (const p of parts) {
            remaining += p.Count - p.Watched;
            for (let i=1;i<=p.Count;i++) targets.push({key:p.Key,episode:i,score:p.Ratings?.[i],label:'episode '+(p.First+i-1)});
        }
        offer({user,manual:true,name:parts[0].Name,targets,remaining,unmapped:!done && !remaining});
    }
    function details(user) {
        const hash = location.hash.slice(1);
        const id = /^\/?details\?/i.test(hash) && new URLSearchParams(hash.split('?')[1]).get('id');
        const row = id && document.querySelector('.itemDetailPage:not(.hide) .mainDetailButtons');
        const key = row && guid(id) ? user+'/'+id : '';
        if (key === pageKey && (!button || button.parentNode === row)) return;
        button?.remove();
        button = null;
        pageKey = key;
        if (current?.manual) close();
        if (!key) return;
        season(id).then(data => {
            if (!data.Enabled || key !== pageKey || user !== identity() || !row.isConnected) return;
            button = element('button','★ Rate season');
            button.type = 'button';
            button.id = 'animeSyncarrRateSeason';
            button.style.cssText = 'display:inline-flex;align-items:center;justify-content:center;margin:.3em;padding:.75em 1.2em;min-height:42px;border:0;border-radius:2em;background:var(--uiAccentColor,#8b5cf6) !important;color:white !important;font:inherit;font-size:.95em;font-weight:600;white-space:nowrap;cursor:pointer';
            button.onclick = () => manual(user,id).catch(() => { if(button) button.textContent='Try rating again'; });
            row.append(button);
        }).catch(() => { if (key === pageKey) pageKey = ''; });
    }

    async function identify(state) {
        // Wait for Jellyfin to announce the new item, including blob/HLS streams.
        for (const delay of [900,1500,3000,6000]) {
            await new Promise(resolve => setTimeout(resolve,delay));
            if (playback !== state || state.user !== identity()) return;
            let data;
            try { data = await request(root+'Playing'); } catch { continue; }
            if (data.Waiting) continue;
            if (!data.Enabled) return;
            const match = state.src.match(/\/videos\/([a-f0-9-]{32,36})\//i);
            if (match && !same(match[1],data.Id)) continue;
            if (state.user !== identity() || playback !== state) return;
            state.data = data;
            if (data.Prompts.Episodes && data.Prompts.BeforeOutro) {
                try {
                    const result = await request('MediaSegments/'+data.Id+'?includeSegmentTypes=Outro');
                    const starts = result.Items.filter(x => x.Type === 'Outro' || x.Type === 4).map(x => x.StartTicks/1e7)
                        .filter(n => n > 5 && n < data.RunTimeTicks/1e7);
                    if (starts.length) state.outro = Math.min(...starts)-5;
                } catch { /* Missing media segment support falls back to 80%. */ }
            }
            state.ready = true;
            return;
        }
    }
    async function checkFinish(state) {
        if (state.checked || !state.data?.CanFinish || state.data.Season.Complete || !state.data.Prompts.Seasons) return;
        state.checked = true;
        // The server records playback asynchronously. Allow stop/next to commit
        // progress, but never mark an episode watched from a prompt.
        for (const delay of [0,2000,4000,8000,12000]) {
            await new Promise(resolve => setTimeout(resolve,delay));
            if (state.user !== identity()) return;
            try {
                const data = await season(state.data.SeasonId);
                if (!data.Enabled || !data.Prompts.Seasons) return;
                if (data.Season.Complete) { completed(state.user,data); return; }
            } catch { /* Retry briefly after the final playback report. */ }
        }
        if (playback === state) state.checked = false;
    }
    function tick() {
        const user = identity();
        if (user !== account) {
            account = user;
            queue.length = 0;
            close();
            playback = null;
            button?.remove();
            button = null;
            pageKey = '';
        }
        if (!guid(user)) return;
        details(user);
        const video = document.querySelector('video.htmlvideoplayer');
        const src = video?.currentSrc || video?.src;
        if (playback && (playback.video !== video || playback.src !== src || video.ended)) {
            checkFinish(playback);
            playback = null;
        }
        if (!src || video.ended || video.readyState < 1) return;
        if (!playback) {
            if (video.paused) return;
            playback = {user,video,src};
            identify(playback);
        }
        const s = playback;
        if (!s.ready || video.seeking) return;
        const data = s.data;
        const runtime = data.RunTimeTicks/1e7 || video.duration;
        if (!Number.isFinite(runtime) || runtime <= 0) return;
        const position = video.currentTime;
        if (data.Prompts.Episodes && !s.offered && position >= (s.outro ?? runtime*.8)) {
            s.offered = true;
            for (const t of data.Targets) if (!t.Score)
                offer({user,name:data.Season.Parts[0].Name,targets:[{key:t.Key,episode:t.Episode,label:'episode '+t.Number}]});
        }
        if (position >= runtime*data.Threshold/100) checkFinish(s);
    }
    setInterval(tick,750);
})();

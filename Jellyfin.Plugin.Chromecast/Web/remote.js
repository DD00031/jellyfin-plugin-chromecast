/*
 * Remote control screen for Chromecasts, added to Jellyfin's web client by the Chromecast plugin.
 *
 * It covers the client's own remote control page (#/queue) while a Chromecast of this plugin is
 * the selected player, so going back, and everything in the client that opens that page, keeps
 * working. If anything here fails, the client's own page is simply visible.
 *
 * - It only uses Jellyfin's public API, plus the selected player's name in the page header (the
 *   client doesn't tell scripts which player is selected).
 * - It lives in a shadow root, where the styles of themes don't reach.
 * - Keep it working on older iPhones: nothing that needs more than iOS 14.5.
 */
(function () {
    'use strict';

    const script = document.currentScript;
    const look = script && script.dataset.look === 'neutralfin' ? 'neutralfin' : 'artwork';
    const TICKS = 10000000;
    const FIRST_TIMING = 1000000; // SubtitleTiming.FirstChoiceIndex
    const PAGE = '#/queue';

    const css = `
:host{all:initial;position:fixed;top:0;right:0;bottom:0;left:0;z-index:1250;display:block}
:host([hidden]){display:none}
*{box-sizing:border-box;min-width:0;margin:0;-webkit-tap-highlight-color:transparent}
.root{
 --bg:#101113;--ink:#fff;--dim:#c3c7cc;--fill:rgba(255,255,255,.13);--line:transparent;--accent:#00a4dc;--played:#00a4dc;--rest:rgba(255,255,255,.26);
 --play:#fff;--onplay:#101113;--sheet:#25272b;--pick:rgba(255,255,255,.13);--onpick:#fff;--round:14px;--panel:22px;--font:system-ui,-apple-system,"Segoe UI",Roboto,sans-serif;
 --h:100vh; /* Replaced by the real height: on iOS, vh ignores the browser's own bars. */
 --p:clamp(60px,calc(40px + 6.5vmin),84px);
 --t:max(16px,env(safe-area-inset-top,0px));--b:max(24px,env(safe-area-inset-bottom,0px));
 --x:clamp(24px,4.5vw,56px);--l:max(var(--x),env(safe-area-inset-left,0px));--r:max(var(--x),env(safe-area-inset-right,0px));
 position:absolute;top:0;right:0;bottom:0;left:0;overflow:hidden;display:flex;flex-direction:column;background:var(--bg);color:var(--ink);
 font:400 16px/1.35 var(--font);-webkit-font-smoothing:antialiased;-webkit-user-select:none;user-select:none;-webkit-text-size-adjust:100%}
.neutralfin{
 --bg:var(--darkerGradientPoint,#131313);--ink:var(--textColor,#d1d5db);--dim:var(--dimTextColor,#9ca3af);--fill:var(--selectorBackgroundColorAlpha,rgba(60,60,60,.5));--line:var(--borderColor,#474747);
 --accent:var(--fullContrastColor,#fff);--played:var(--osdSeekBarPlayedColor,#d1d5db);--rest:var(--osdSeekBarBufferedColorAlpha,rgba(128,128,128,.5));--play:var(--btnPlayColor,#d1d5db);--onplay:var(--zeroContrastColor,#000);
 --sheet:var(--drawerColor,rgba(40,40,40,.9));--pick:var(--accentColor,#646464);--onpick:var(--activeTextColor,#fff);--round:8px;--panel:16px;--font:Inter,system-ui,-apple-system,"Segoe UI",sans-serif;
 background:var(--backgroundGradient,linear-gradient(0deg,#131313 35%,#1e1e1e))}
button{font:inherit;color:inherit;background:none;border:0;padding:0;cursor:pointer;display:flex;align-items:center;justify-content:center;touch-action:manipulation}
button:focus{outline:0}
button:focus-visible,input:focus-visible{outline:2px solid var(--accent);outline-offset:3px}
button:active{opacity:.6}
button:disabled{opacity:.32;cursor:default}
svg{width:24px;height:24px;fill:currentColor;display:block;flex:none}
.bg{position:absolute;top:-60px;right:-60px;bottom:-60px;left:-60px;background:center/cover;filter:blur(34px) brightness(.4) saturate(1.15);opacity:0;transition:opacity .5s}
.bg.on{opacity:1}
.neutralfin .bg{display:none}
header,main,.idle{position:relative}
header{flex:none;display:flex;align-items:center;justify-content:space-between;padding:var(--t) calc(var(--r) - 10px) 0 calc(var(--l) - 10px)}
header button,header i{width:44px;height:44px;border-radius:50%}
.dev{flex:0 1 auto;width:auto;border-radius:22px;padding:0 18px;gap:10px;background:var(--fill);font-weight:600;border:1px solid var(--line)}
.dev svg{width:20px;height:20px;color:var(--accent)}
.dev span,.sub{overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
main{flex:1;min-height:0;width:100%;max-width:720px;margin:0 auto;display:flex;flex-direction:column;gap:clamp(14px,calc(var(--h)*.026),30px);padding:clamp(14px,calc(var(--h)*.024),28px) var(--r) max(var(--b),calc(var(--h)*.034)) var(--l)}
.art{flex:1 1 0;min-height:0;position:relative}
.art img{position:absolute;top:0;right:0;bottom:0;left:0;margin:auto;max-width:100%;max-height:100%;width:auto;height:auto;border-radius:var(--round);box-shadow:0 12px 36px rgba(0,0,0,.45)}
.ctl{flex:none;display:flex;flex-direction:column;gap:clamp(12px,calc(var(--h)*.02),24px)}
.head{display:flex;align-items:center;gap:14px}
.head div{flex:1}
h1{font-size:clamp(22px,calc(15px + 1.9vmin),34px);line-height:1.15;font-weight:700;display:-webkit-box;-webkit-box-orient:vertical;-webkit-line-clamp:2;overflow:hidden;padding-bottom:.1em;margin-bottom:-.1em}
.neutralfin h1,.neutralfin h2{font-weight:600}
.sub{color:var(--dim);font-size:clamp(15px,calc(13px + .6vmin),19px);margin-top:3px}
.fav{flex:none;width:44px;height:44px;margin-right:-10px}
.fav[aria-pressed=true]{color:#ff5a6e}
input[type=range]{-webkit-appearance:none;appearance:none;display:block;width:100%;height:40px;background:none;cursor:pointer;touch-action:none;--v:0%;--c:var(--played)}
input::-webkit-slider-runnable-track{height:6px;border-radius:3px;background:linear-gradient(to right,var(--c) var(--v),var(--rest) var(--v))}
input::-moz-range-track{height:6px;border-radius:3px;background:linear-gradient(to right,var(--c) var(--v),var(--rest) var(--v))}
input::-webkit-slider-thumb{-webkit-appearance:none;width:20px;height:20px;margin-top:-7px;border:0;border-radius:50%;background:#fff;box-shadow:0 1px 4px rgba(0,0,0,.45)}
input::-moz-range-thumb{width:20px;height:20px;border:0;border-radius:50%;background:#fff}
.neutralfin input::-webkit-slider-thumb{width:6px;margin-top:-7px;border-radius:3px;background:var(--osdSeekBarThumbColor,#fff);box-shadow:0 0 0 3px var(--bg)}
.neutralfin input::-moz-range-thumb{width:6px;border-radius:3px;background:var(--osdSeekBarThumbColor,#fff)}
.time{display:flex;justify-content:space-between;color:var(--dim);font-variant-numeric:tabular-nums;font-size:15px;margin-top:-4px}
.go{display:flex;align-items:center;justify-content:space-between;width:100%;max-width:440px;margin:0 auto}
.go button{border-radius:50%;width:calc(var(--p)*.72);height:calc(var(--p)*.72)}
.go svg{width:calc(var(--p)*.4);height:calc(var(--p)*.4)}
.go .skip{background:var(--fill);border:1px solid var(--line)}
.go text{font:700 7.4px var(--font);text-anchor:middle}
.go .play{width:var(--p);height:var(--p);background:var(--play);color:var(--onplay)}
.go .play svg{width:calc(var(--p)*.52);height:calc(var(--p)*.52)}
.busy svg{animation:turn 1s linear infinite}
@keyframes turn{to{transform:rotate(360deg)}}
.more{display:flex;gap:10px}
.more button{flex:1 1 0;flex-direction:column;gap:3px;height:56px;border-radius:var(--round);background:var(--fill);border:1px solid var(--line);font-size:14px;font-weight:500}
.more svg{width:20px;height:20px}
.more .on svg{color:var(--accent)}
.neutralfin .more .on{background:var(--pick);color:var(--onpick)}
.vol{display:flex;align-items:center;gap:10px}
.vol button{flex:none;width:44px;height:44px;margin-left:-10px}
.vol input{--c:var(--ink)}
.vol output{flex:none;width:3.4em;text-align:right;color:var(--dim);font-variant-numeric:tabular-nums;font-size:15px}
.idle{display:none;margin:auto;text-align:center;padding:24px var(--r) 24px var(--l);max-width:520px}
.idle>svg{width:72px;height:72px;margin:0 auto 20px;color:var(--accent)}
.idle p{color:var(--dim);margin:8px 0 24px}
.wide{width:100%;min-height:48px;padding:0 18px;border-radius:var(--round);background:var(--fill);border:1px solid var(--line);font-weight:600}
.nothing main{display:none}.nothing .idle{display:block}.nothing .bg{opacity:0}
@media(min-aspect-ratio:1/1){
 main{max-width:1200px;flex-direction:row;align-items:center;justify-content:center;gap:clamp(28px,5vw,80px)}
 .art{flex:none;align-self:center;width:min(34vw,calc(var(--h)*.7*2/3),420px);height:min(calc(var(--h)*.7),630px)}
 .ctl{flex:0 1 600px}
}
@media(min-aspect-ratio:1/1) and (min-width:900px){
 .neutralfin main{flex:none;margin:auto;padding:32px;width:auto;max-width:min(1120px,calc(100vw - var(--l) - var(--r)));background:var(--headerColor,rgba(40,40,40,.5));border:1px solid var(--lighterBorderColor,rgba(255,255,255,.2));border-radius:20px;box-shadow:0 2px 6px rgba(0,0,0,.3)}
 .neutralfin .art{height:min(calc(var(--h)*.58),560px);width:min(30vw,calc(var(--h)*.58*2/3),374px)}
 .neutralfin .ctl{flex:0 1 580px;width:580px}
}
@media(max-height:480px){
 .root{--p:56px;--t:max(14px,env(safe-area-inset-top,0px));--b:max(16px,env(safe-area-inset-bottom,0px))}
 main{padding-top:6px;padding-bottom:var(--b)}
 .ctl{gap:6px}h1{font-size:20px;-webkit-line-clamp:1}.sub{font-size:14px;margin:0}
 input[type=range]{height:28px}.time{margin-top:-4px;font-size:13px}
 .go button{width:44px;height:44px}
 .more{gap:8px}.more button{flex-direction:row;gap:6px;height:38px;font-size:13px}.more svg{width:17px;height:17px}
 .vol button{height:32px}
}
@media(max-height:365px){
 .root{--t:max(12px,env(safe-area-inset-top,0px));--b:max(14px,env(safe-area-inset-bottom,0px))}
 header button,header i{height:36px}
 .ctl{gap:3px}.head div{display:flex;align-items:baseline;gap:12px}.sub{flex:0 1 auto}.fav{height:32px}
 .art{height:calc(var(--h) - 56px - var(--b));width:min(30vw,calc((var(--h) - 56px - var(--b))*2/3))}
}
.scrim{position:absolute;top:0;right:0;bottom:0;left:0;background:rgba(0,0,0,.55);display:flex;align-items:flex-end;justify-content:center}
.scrim[hidden]{display:none}
.sheet{width:100%;max-width:520px;max-height:86%;overflow:auto;-webkit-overflow-scrolling:touch;overscroll-behavior:contain;background:var(--sheet);border:1px solid var(--line);border-radius:var(--panel) var(--panel) 0 0;padding:18px max(18px,env(safe-area-inset-right,0px)) max(24px,env(safe-area-inset-bottom,0px)) max(18px,env(safe-area-inset-left,0px))}
.neutralfin .sheet{-webkit-backdrop-filter:blur(10px);backdrop-filter:blur(10px)}
@media(min-width:620px){.scrim{padding-bottom:24px}.sheet{border-radius:var(--panel)}}
.sheet h2{font-size:20px;display:flex;justify-content:space-between;align-items:center;margin-bottom:8px;font-weight:700}
.done{font-size:16px;font-weight:600;color:var(--accent);min-height:44px;padding:0 8px}
.row{width:100%;min-height:50px;justify-content:flex-start;gap:14px;text-align:left;padding:7px 12px;border-radius:var(--round)}
.row[aria-pressed=true]{background:var(--pick);color:var(--onpick);font-weight:600}
.row span{flex:1}.row small{display:block;color:var(--dim);font-size:14px;font-weight:400}
.row[aria-pressed=true] small{color:inherit;opacity:.8}
.row img{width:40px;height:60px;object-fit:cover;border-radius:6px;background:var(--fill)}
.row img.still{width:78px;height:46px}
.row svg{color:var(--accent)}
.timing{margin-top:12px;padding-top:14px;border-top:1px solid var(--rest)}
.timing b{font-weight:600}.timing p{color:var(--dim);font-size:14px;margin:10px 0 0}
.steps{display:flex;gap:8px;margin-top:10px}
.steps .wide{padding:0 4px;flex:1 1 0;width:auto;font-size:15px}
.timing>.wide{margin-top:12px}
@media(prefers-reduced-motion:reduce){.busy svg{animation-duration:3s}.bg{transition:none}}
`;

    const icons = {
        down: 'M7.4 8.6 12 13.2l4.6-4.6L18 10l-6 6-6-6z',
        cast: 'M1 18v3h3a3 3 0 0 0-3-3zm0-4v2a5 5 0 0 1 5 5h2a7 7 0 0 0-7-7zm0-4v2a9 9 0 0 1 9 9h2A11 11 0 0 0 1 10zM21 3H3a2 2 0 0 0-2 2v3h2V5h18v14h-7v2h7a2 2 0 0 0 2-2V5a2 2 0 0 0-2-2z',
        list: 'M3 6h13v2H3zm0 5h13v2H3zm0 5h9v2H3zm12-1.500 6 3.500-6 3.500z',
        play: 'M8 5v14l11-7z',
        pause: 'M6.500 5h4v14h-4zM13.500 5h4v14h-4z',
        busy: 'M12 3a9 9 0 1 0 9 9h-2.500A6.500 6.500 0 1 1 12 5.500z',
        previous: 'M6 6h2.200v12H6zM9.500 12l8.500 6V6z',
        next: 'M6 18l8.500-6L6 6zM15.800 6H18v12h-2.200z',
        skip: 'M12 5V1L7 6l5 5V7a6 6 0 1 1-6 6H4a8 8 0 1 0 8-8z',
        subtitles: 'M19 4H5a2 2 0 0 0-2 2v12a2 2 0 0 0 2 2h14a2 2 0 0 0 2-2V6a2 2 0 0 0-2-2zM6 11h7v2H6zm9 0h3v2h-3zm-9 4h3v2H6zm5 0h7v2h-7z',
        audio: 'M12 3v10.600A4 4 0 1 0 14 17V7h4V3z',
        stop: 'M7 6h10a1 1 0 0 1 1 1v10a1 1 0 0 1-1 1H7a1 1 0 0 1-1-1V7a1 1 0 0 1 1-1z',
        volume: 'M3 9v6h4l5 5V4L7 9zM16.500 12A4.500 4.500 0 0 0 14 8v8a4.500 4.500 0 0 0 2.500-4zM14 3.200v2.100a7 7 0 0 1 0 13.400v2.100a9 9 0 0 0 0-17.600z',
        muted: 'M3 9v6h4l5 5V4L7 9zm18.500.900L20.100 8.500 18 10.600l-2.100-2.100-1.400 1.400 2.100 2.100-2.100 2.100 1.400 1.400 2.100-2.100 2.100 2.100 1.400-1.400-2.100-2.100z',
        heart: 'M12 21l-1.500-1.300C5.400 15 2 12 2 8.500 2 5.400 4.400 3 7.500 3c1.700 0 3.400.8 4.500 2.100C13.100 3.800 14.800 3 16.500 3 19.600 3 22 5.400 22 8.500c0 3.500-3.400 6.500-8.500 11.200z',
        check: 'M9 16.200 4.800 12l-1.400 1.400L9 19 21 7l-1.400-1.400z'
    };
    const svg = content => `<svg viewBox="0 0 24 24" aria-hidden="true">${content}</svg>`;
    const icon = name => svg(`<path d="${icons[name]}"/>`);
    const skipIcon = (seconds, forward) => svg(`<g${forward ? ' transform="matrix(-1 0 0 1 24 0)"' : ''}><path d="${icons.skip}"/></g><text x="12" y="15.700">${seconds}</text>`);

    const html = `<div class="root ${look}">
<div class="bg"></div>
<header><button data-do="close" aria-label="Back">${icon('down')}</button><button class="dev" data-do="device">${icon('cast')}<span></span></button><i></i></header>
<main><div class="art"><img alt="" hidden></div><div class="ctl">
<div class="head"><div><h1></h1><p class="sub"></p></div><button class="fav" data-do="favorite" aria-label="Favourite" aria-pressed="false">${icon('heart')}</button></div>
<div class="seek"><input class="pos" type="range" min="0" max="1" step="1" value="0" aria-label="Position"><div class="time"><span></span><span></span></div></div>
<div class="go"><button data-do="previous" aria-label="Previous">${icon('previous')}</button><button class="skip" data-do="back" aria-label="Back 10 seconds">${skipIcon(10)}</button><button class="play" data-do="play"></button><button class="skip" data-do="forward" aria-label="Forward 30 seconds">${skipIcon(30, true)}</button><button data-do="next" aria-label="Next">${icon('next')}</button></div>
<div class="more"><button data-sheet="subtitles">${icon('subtitles')}Subtitles</button><button data-sheet="audio">${icon('audio')}Audio</button><button data-sheet="queue">${icon('list')}Queue</button><button data-do="stop">${icon('stop')}Stop</button></div>
<div class="vol"><button data-do="mute"></button><input class="level" type="range" min="0" max="100" step="1" aria-label="Volume"><output></output></div>
</div></main>
<div class="idle">${icon('cast')}<h1>Ready to cast</h1><p></p><button class="wide" data-do="close">Choose something to watch</button></div>
<div class="scrim" hidden><div class="sheet" role="dialog" aria-modal="true"></div></div>
</div>`;

    let host = null; // The element holding the screen, once made.
    let $ = null; // Finds an element in it.
    let failed = false;

    let session = null; // The selected Chromecast's session, as last received.
    let starting = null; // { id, until, item }: an item sent to the Chromecast that isn't playing yet.
    let queue = { key: '', ids: [], items: {} };
    let details = { id: '', favorite: false };
    let clock = { ticks: 0, at: 0, reported: -1 }; // The position, counted on between reports.
    let sheet = '';
    let drawn = {}; // What is on screen, to only touch what changes.
    const held = {}; // Values just chosen here, shown until the Chromecast reports them.
    let lastVolume = null;
    let dragging = false;
    let polling = false;
    let nextPoll = 0;
    let wasConnected = '';
    let castAs = { name: '', next: 0 }; // Whose account this Chromecast uses, if not the user's own.

    const api = () => window.ApiClient;
    const onPage = () => location.hash.split('?')[0] === PAGE;
    const visible = () => !!host && !host.hidden;
    const text = value => String(value == null ? '' : value).replace(/[&<>"']/g, c => `&#${c.charCodeAt(0)};`);

    function formatTime(ticks) {
        const total = Math.max(0, Math.round(ticks / TICKS));
        const h = Math.floor(total / 3600);
        const m = Math.floor(total % 3600 / 60);
        const s = String(total % 60).padStart(2, '0');
        return h ? `${h}:${String(m).padStart(2, '0')}:${s}` : `${m}:${s}`;
    }

    // --- Talking to the server ---

    const post = (path, query, body) => api().ajax({
        type: 'POST',
        url: api().getUrl(path, query),
        data: body ? JSON.stringify(body) : undefined,
        contentType: body ? 'application/json' : undefined
    }).then(() => pollSoon(), error => {
        console.warn('Chromecast remote: the command failed', error);
        pollSoon();
    });
    const playstate = (command, query) => session && post(`Sessions/${session.Id}/Playing/${command}`, query);
    const command = (name, args) => session && post(`Sessions/${session.Id}/Command`, null, { Name: name, Arguments: args || {} });
    const pollSoon = () => {
        nextPoll = Math.min(nextPoll, Date.now() + 400);
    };

    // The name of the selected player, from the page header: the newer one, or the older one.
    function connectedName() {
        const button = document.querySelector('[aria-controls="app-remote-play-active-menu"]');
        const label = button || document.querySelector('.headerSelectedPlayer');
        return label ? label.textContent.trim() : '';
    }

    const isOurs = s => s.Client === 'Chromecast' && /^chromecast-/i.test(s.DeviceId || '');
    const getSessions = () => api().getJSON(api().getUrl('Sessions', { ControllableByUserId: api().getCurrentUserId() }));

    async function poll() {
        const name = connectedName();
        if (!name) {
            session = null;
            starting = null;
            castAs = { name: '', next: 0 };
            lastVolume = null;
            wasConnected = '';
            return;
        }

        const found = (await getSessions()).filter(s => isOurs(s) && s.DeviceName === name)[0] || null;
        if (connectedName() !== name) {
            return;
        }

        if (found && visible()) {
            loadCastAs(found.Id);
        }

        const joined = found && wasConnected !== name && found.NowPlayingItem;
        wasConnected = name;
        receive(found);
        if (joined && !onPage() && !location.hash.startsWith('#/video')) {
            open(); // Connected to a Chromecast that is already playing.
        }
    }

    // Whether the item sent to the Chromecast really plays. While it loads, the Chromecast already
    // reports it, at a position around 0 even when it is going to resume somewhere else.
    function isPlaying(item, state) {
        if (!item || item.Id !== starting.id || !(state.PositionTicks > 0)) {
            return false;
        }

        // Cast as another user, it may start elsewhere than asked: then believe it after a while.
        starting.reported = starting.reported || Date.now();
        return Math.abs(state.PositionTicks - starting.ticks) < 15 * TICKS || Date.now() - starting.reported > 8000;
    }

    function receive(next) {
        const before = session && session.NowPlayingItem && session.NowPlayingItem.Id;
        session = next;
        const item = session && session.NowPlayingItem;
        const state = (session && session.PlayState) || {};
        if (starting && (isPlaying(item, state) || Date.now() > starting.until)) {
            starting = null;
        }

        for (const key of Object.keys(held)) {
            if (Date.now() > held[key].until || held[key].matches(state)) {
                delete held[key];
            }
        }

        if (!item) {
            clock = { ticks: 0, at: Date.now(), reported: -1 };
            return;
        }

        const ticks = state.PositionTicks || 0;
        if (item.Id !== before || (ticks !== clock.reported && !held.position)) {
            clock = { ticks: ticks, at: Date.now(), reported: ticks };
        }

        if (visible()) {
            loadDetails(item.Id);
            loadQueue(item.Id);
        }
    }

    function loadDetails(id) {
        if (details.id === id) {
            return;
        }

        details = { id: id, favorite: false };
        api().getItem(api().getCurrentUserId(), id).then(full => {
            if (details.id === id) {
                details.favorite = !!(full.UserData && full.UserData.IsFavorite);
                draw();
            }
        }).catch(() => { /* Only the heart depends on it. */ });
    }

    // Only administrators can cast as someone else, and see who is cast as.
    function loadCastAs(sessionId) {
        if (Date.now() < castAs.next) {
            return;
        }

        castAs.next = Date.now() + 4000;
        api().getCurrentUser().then(user => user && user.Policy.IsAdministrator
            ? api().getJSON(api().getUrl('Chromecast/CastAs')).then(info => {
                const chromecast = info.Chromecasts.filter(c => c.SessionId === sessionId)[0] || {};
                const next = info.Users.filter(u => u.Id === chromecast.UserId)[0];
                castAs.name = session && session.NowPlayingItem ? chromecast.PlayingAs || '' : next ? next.Name : '';
                draw();
            })
            : null).catch(() => { /* Only the name next to the Chromecast's depends on it. */ });
    }

    function loadQueue(itemId, again) {
        const key = `${session.Id}/${itemId}`;
        if (queue.key === key && !again) {
            return;
        }

        queue.key = key;
        api().getJSON(api().getUrl(`Chromecast/Remote/Queue/${session.Id}`)).then(ids => {
            queue.ids = ids;
            const missing = ids.filter(id => !queue.items[id]).slice(0, 150);
            draw();
            return missing.length
                ? api().getItems(api().getCurrentUserId(), { Ids: missing.join(','), EnableTotalRecordCount: false }).then(result => {
                    result.Items.forEach(i => {
                        queue.items[i.Id] = i;
                    });
                    draw();
                })
                : null;
        }).catch(() => { /* Without it, the queue is empty and Previous and Next stay available. */ });
    }

    // --- What is playing ---

    const current = () => (starting ? starting.item : session && session.NowPlayingItem) || null;
    const playState = () => (!starting && session && session.PlayState) || {};
    const value = (key, reported) => held[key] ? held[key].value : reported;
    const hold = (key, chosen, matches, ms) => {
        held[key] = { value: chosen, matches: matches, until: Date.now() + (ms || 4000) };
    };

    function position() {
        const item = current();
        const paused = value('paused', playState().IsPaused);
        // It reports every second or so; much longer without means it is loading.
        const since = paused ? 0 : Math.min(3, (Date.now() - clock.at) / 1000);
        const ticks = starting ? starting.ticks : clock.ticks + since * TICKS;
        return Math.min(ticks, (item && item.RunTimeTicks) || ticks);
    }

    const streams = type => ((current() || {}).MediaStreams || []).filter(s => s.Type === type);
    const titleOf = item => item.Name || '';
    function subtitleOf(item) {
        if (item.Type === 'Episode') {
            const number = item.IndexNumber != null ? `${item.ParentIndexNumber != null ? `S${item.ParentIndexNumber} ` : ''}E${item.IndexNumber}` : '';
            return [item.SeriesName, number].filter(Boolean).join(' · ');
        }

        return (item.Artists && item.Artists.join(', ')) || item.ProductionYear || '';
    }

    const image = (id, type, options) => api().getUrl(`Items/${id}/Images/${type}`, options);
    const posterOf = (item, height) => image(item.Type === 'Episode' && item.SeriesId ? item.SeriesId : item.Id, 'Primary', { maxHeight: height, quality: 90 });
    // An episode's own picture, which tells episodes apart; otherwise the poster.
    function thumbnailOf(item) {
        const still = item.Type === 'Episode' && item.ImageTags && item.ImageTags.Primary;
        return `<img${still ? ' class="still"' : ''} src="${text(still ? image(item.Id, 'Primary', { maxHeight: 180, quality: 90 }) : posterOf(item, 180))}" alt="" loading="lazy">`;
    }

    function backdropOf(item) {
        const id = item.BackdropImageTags && item.BackdropImageTags.length ? item.Id : item.ParentBackdropItemId;
        // It is blurred, so a small one will do.
        return id ? image(id, 'Backdrop', { maxWidth: 480, quality: 60 }) : posterOf(item, 300);
    }

    // --- Drawing ---

    function set(key, next, apply) {
        if (drawn[key] !== next) {
            drawn[key] = next;
            apply(next);
        }
    }

    const setText = (selector, next) => set(selector, String(next == null ? '' : next), v => {
        $(selector).textContent = v;
    });
    const fill = input => input.style.setProperty('--v', `${100 * input.value / input.max}%`);

    function draw() {
        if (!visible()) {
            return;
        }

        set('height', host.clientHeight, v => $('.root').style.setProperty('--h', `${v}px`));
        const item = current();
        const state = playState();
        setText('.dev span', ((session && session.DeviceName) || wasConnected) + (castAs.name ? ` · as ${castAs.name}` : ''));
        setText('.idle p', `What you play appears on ${(session && session.DeviceName) || 'the TV'}.`);
        set('nothing', !item, v => $('.root').classList.toggle('nothing', v));
        if (!item) {
            closeSheet();
            return;
        }

        setText('main h1', titleOf(item));
        setText('.sub', starting ? 'Starting…' : subtitleOf(item));
        set('art', `${item.Id}`, () => {
            const img = $('.art img');
            img.hidden = false;
            img.onerror = () => {
                img.onerror = () => {
                    img.hidden = true;
                };
                img.src = image(item.Id, 'Primary', { maxHeight: 900, quality: 90 });
            };
            img.src = posterOf(item, 900);
            if (look === 'artwork') {
                const background = new Image();
                background.onload = () => {
                    $('.bg').style.backgroundImage = `url("${background.src}")`;
                    $('.bg').classList.add('on');
                };
                background.src = backdropOf(item);
            }
        });
        set('favorite', details.id === item.Id && details.favorite, v => $('.fav').setAttribute('aria-pressed', v));

        const paused = !!value('paused', state.IsPaused);
        set('play', starting ? 'busy' : paused ? 'play' : 'pause', v => {
            $('.play').innerHTML = icon(v);
            $('.play').classList.toggle('busy', v === 'busy');
            $('.play').setAttribute('aria-label', v === 'busy' ? 'Starting' : v === 'play' ? 'Play' : 'Pause');
        });
        set('waiting', !!starting, v => ['.pos', '.play', '[data-do=back]', '[data-do=forward]'].forEach(s => {
            $(s).disabled = v;
        }));

        const index = queue.ids.indexOf(item.Id);
        set('previous', !starting && index !== 0, v => {
            $('[data-do=previous]').disabled = !v;
        });
        set('next', !starting && (index < 0 || index < queue.ids.length - 1), v => {
            $('[data-do=next]').disabled = !v;
        });
        const subtitles = streams('Subtitle');
        set('subtitles', !starting && subtitles.length > 0, v => {
            $('[data-sheet=subtitles]').disabled = !v;
        });
        set('subtitles on', value('subtitle', state.SubtitleStreamIndex) >= 0, v => $('[data-sheet=subtitles]').classList.toggle('on', v));
        set('audio', !starting && streams('Audio').length > 1, v => {
            $('[data-sheet=audio]').disabled = !v;
        });

        const muted = !!value('muted', state.IsMuted);
        if (state.VolumeLevel != null) {
            lastVolume = state.VolumeLevel; // It is missing from some reports, e.g. right after resuming.
        }

        const level = value('volume', lastVolume);
        set('volume', `${muted}/${level}`, () => {
            const input = $('.level');
            input.value = muted ? 0 : level || 0;
            fill(input);
            $('.vol output').textContent = muted ? 'Muted' : level == null ? '' : `${level}%`;
            $('[data-do=mute]').innerHTML = icon(muted ? 'muted' : 'volume');
            $('[data-do=mute]').setAttribute('aria-label', muted ? 'Unmute' : 'Mute');
        });
        drawPosition();
        if (sheet) {
            drawSheet();
        }
    }

    function drawPosition() {
        const item = current();
        if (!item) {
            return;
        }

        const input = $('.pos');
        const length = item.RunTimeTicks || 0;
        set('length', length, v => {
            $('.seek').style.visibility = v ? '' : 'hidden';
            input.max = Math.max(1, Math.round(v / TICKS));
        });
        if (!dragging) {
            input.value = Math.round(position() / TICKS);
        }

        set('at', `${input.value}/${input.max}`, () => {
            fill(input);
            const spans = $('.time').children;
            spans[0].textContent = formatTime(input.value * TICKS);
            spans[1].textContent = `-${formatTime(length - input.value * TICKS)}`;
            input.setAttribute('aria-valuetext', spans[0].textContent);
        });
    }

    // --- Subtitles, audio and queue ---

    const row = (label, on, action, before) => `<button class="row" aria-pressed="${!!on}" data-do="${action}">${before || ''}<span>${label}</span>${on && look === 'artwork' ? icon('check') : ''}</button>`;
    const sheetHead = title => `<h2>${title}<button class="done" data-do="done">Done</button></h2>`;

    const sheets = {
        subtitles() {
            const all = streams('Subtitle');
            const active = value('subtitle', playState().SubtitleStreamIndex);
            const choices = all.filter(s => s.Index < FIRST_TIMING);
            // The plugin offers these for text subtitles: back to normal, +0.25, -0.25, +1, -1 s.
            const timing = all.filter(s => s.Index >= FIRST_TIMING);
            const now = timing.filter(s => s.Index === FIRST_TIMING).map(s => (/\(now (.+?)\)/.exec(s.Title || s.DisplayTitle) || [])[1])[0];
            const step = (offset, label, words) => `<button class="wide" data-do="timing:${FIRST_TIMING + offset}" aria-label="${words}">${label}</button>`;
            return sheetHead('Subtitles')
                + row('Off', !(active >= 0), 'subtitle:-1')
                + choices.map(s => row(text(s.DisplayTitle || s.Title || s.Language || `Track ${s.Index}`), s.Index === active, `subtitle:${s.Index}`)).join('')
                + (timing.length && active >= 0
                    ? `<div class="timing"><b>Timing: ${now ? text(now) : 'in sync'}</b><div class="steps">${step(4, '−1 s', '1 second earlier')}${step(2, '−0.25 s', '0.25 seconds earlier')}${step(1, '+0.25 s', '0.25 seconds later')}${step(3, '+1 s', '1 second later')}</div>${now ? `<button class="wide" data-do="timing:${FIRST_TIMING}">Back to normal</button>` : ''}<p>Minus shows the subtitles earlier, plus later. The video reloads for a few seconds.</p></div>`
                    : '');
        },
        audio() {
            const active = value('audio', playState().AudioStreamIndex);
            return sheetHead('Audio') + streams('Audio').map(s => row(text(s.DisplayTitle || s.Title || s.Language || `Track ${s.Index}`), s.Index === active, `audio:${s.Index}`)).join('');
        },
        queue() {
            const item = current();
            const known = queue.ids.map((id, i) => ({ item: queue.items[id], i: i, id: id })).filter(q => q.item);
            const at = queue.ids.indexOf(item.Id);
            return sheetHead('Queue') + (known.length ? known : [{ item: item, i: -1, id: item.Id }]).map(q => row(
                `${text(titleOf(q.item))}<small>${text(subtitleOf(q.item))}</small>`,
                q.i === at,
                `jump:${q.i}`,
                thumbnailOf(q.item))).join('');
        }
    };

    function drawSheet() {
        set('sheet', sheets[sheet](), v => {
            const box = $('.sheet');
            const focused = host.shadowRoot.activeElement;
            const action = focused && box.contains(focused) && focused.dataset.do;
            const scrolled = box.scrollTop;
            box.innerHTML = v;
            box.scrollTop = scrolled;
            if (action) {
                const same = box.querySelector(`[data-do="${action}"]`) || box.querySelector('.done');
                same.focus({ preventScroll: true });
            }
        });
    }

    function openSheet(name) {
        sheet = name;
        delete drawn.sheet;
        $('.sheet').setAttribute('aria-label', name);
        drawSheet();
        $('.scrim').hidden = false;
        $('.done').focus({ preventScroll: true });
        if (name === 'queue') {
            const active = $('.sheet [aria-pressed=true]');
            if (active) {
                active.scrollIntoView({ block: 'center' });
            }

            loadQueue(current().Id, true);
        }
    }

    function closeSheet() {
        if (sheet) {
            const button = $(`[data-sheet=${sheet}]`);
            sheet = '';
            $('.scrim').hidden = true;
            button.focus({ preventScroll: true });
        }
    }

    // --- Controls ---

    function seekTo(ticks) {
        const item = current();
        const target = Math.round(Math.max(0, Math.min(ticks, item.RunTimeTicks ? item.RunTimeTicks - TICKS : ticks)));
        clock = { ticks: target, at: Date.now(), reported: clock.reported };
        hold('position', target, state => Math.abs((state.PositionTicks || 0) - target) < 6 * TICKS, 10000);
        playstate('Seek', { seekPositionTicks: target });
        draw();
    }

    const actions = {
        close() {
            if (history.length > 1) {
                history.back();
            } else {
                location.hash = '#/home';
            }
        },
        device() {
            // Jellyfin's own menu, with Disconnect in it. It opens on top of this screen.
            const button = document.querySelector('[aria-controls="app-remote-play-active-menu"]') || document.querySelector('.headerCastButton');
            if (button) {
                button.click();
            }
        },
        favorite() {
            const id = current().Id;
            details = { id: id, favorite: !details.favorite };
            api().updateFavoriteStatus(api().getCurrentUserId(), id, details.favorite).catch(() => {
                details = { id: '', favorite: false };
            });
        },
        play() {
            const paused = !value('paused', playState().IsPaused);
            clock = { ticks: position(), at: Date.now(), reported: clock.reported };
            hold('paused', paused, state => !!state.IsPaused === paused);
            playstate(paused ? 'Pause' : 'Unpause');
        },
        back: () => seekTo(position() - 10 * TICKS),
        forward: () => seekTo(position() + 30 * TICKS),
        previous: () => playstate('PreviousTrack'),
        next: () => playstate('NextTrack'),
        stop: () => playstate('Stop'),
        mute() {
            const muted = !value('muted', playState().IsMuted);
            hold('muted', muted, state => !!state.IsMuted === muted);
            command(muted ? 'Mute' : 'Unmute');
        },
        done: closeSheet,
        subtitle(index) {
            hold('subtitle', +index, state => (state.SubtitleStreamIndex == null ? -1 : state.SubtitleStreamIndex) === +index, 8000);
            command('SetSubtitleStreamIndex', { Index: index });
        },
        audio(index) {
            hold('audio', +index, state => state.AudioStreamIndex === +index, 8000);
            command('SetAudioStreamIndex', { Index: index });
        },
        timing: index => command('SetSubtitleStreamIndex', { Index: index }),
        jump(index) {
            closeSheet();
            const id = queue.ids[+index];
            if (id && id !== current().Id) {
                const from = Math.max(0, +index - 20);
                const ids = queue.ids.slice(from, from + 80);
                starting = { id: id, until: Date.now() + 45000, item: queue.items[id], ticks: 0 };
                post(`Sessions/${session.Id}/Playing`, { playCommand: 'PlayNow', itemIds: ids.join(','), startIndex: +index - from });
            }
        }
    };

    let volumeTimer = 0;
    function onVolume() {
        const level = +$('.level').value;
        hold('volume', level, state => state.VolumeLevel === level);
        if (value('muted', playState().IsMuted)) {
            hold('muted', false, state => !state.IsMuted);
            command('Unmute');
        }

        clearTimeout(volumeTimer);
        volumeTimer = setTimeout(() => command('SetVolume', { Volume: String(level) }), 150);
        draw();
    }

    function onClick(event) {
        const target = event.target.closest ? event.target : event.target.parentNode;
        if (target === $('.scrim')) {
            closeSheet();
            return;
        }

        const button = target.closest('button');
        if (!button || button.disabled) {
            return;
        }

        if (button.dataset.sheet) {
            openSheet(button.dataset.sheet);
        } else if (button.dataset.do) {
            const parts = button.dataset.do.split(':');
            actions[parts[0]](parts[1]);
            draw();
        }
    }

    function onKey(event) {
        // The page underneath has its own keys, such as space for pause.
        event.stopPropagation();
        const target = event.composedPath()[0];
        if (event.key === 'Escape') {
            event.preventDefault();
            if (sheet) {
                closeSheet();
            } else {
                actions.close();
            }
        } else if (event.key === ' ' && target.tagName !== 'BUTTON' && current() && !starting) {
            event.preventDefault();
            actions.play();
            draw();
        }
    }

    // --- Opening and closing ---

    function build() {
        host = document.createElement('div');
        host.id = 'chromecastRemote';
        host.hidden = true;
        host.tabIndex = -1;
        host.attachShadow({ mode: 'open' }).innerHTML = `<style>${css}</style>${html}`;
        $ = selector => host.shadowRoot.querySelector(selector);
        host.shadowRoot.addEventListener('click', guard(onClick));
        $('.sheet').addEventListener('error', event => {
            event.target.style.visibility = 'hidden'; // A picture that doesn't exist.
        }, true);
        host.addEventListener('keydown', guard(onKey));
        const pos = $('.pos');
        pos.addEventListener('input', guard(() => {
            dragging = true;
            drawPosition();
        }));
        pos.addEventListener('change', guard(() => {
            dragging = false;
            seekTo(+pos.value * TICKS);
        }));
        $('.level').addEventListener('input', guard(onVolume));
        document.body.appendChild(host);
    }

    // Shows the screen when the remote control page is open for one of our Chromecasts.
    function update() {
        const show = onPage() && !!connectedName() && !!(session || starting);
        if (!show) {
            if (visible()) {
                closeSheet();
                host.hidden = true;
            }

            return;
        }

        if (!host) {
            build();
        }

        if (host.hidden) {
            host.hidden = false;
            host.focus({ preventScroll: true });
            nextPoll = 0;
        }

        draw();
    }

    function open() {
        if (!onPage()) {
            location.hash = PAGE;
        }

        update();
    }

    // A cast started in this client opens the screen right away, before anything plays.
    async function onCastStarted(sessionId, options) {
        if (!options || options.PlayCommand !== 'PlayNow' || !options.ItemIds) {
            return;
        }

        const target = (await getSessions()).filter(s => s.Id === sessionId && isOurs(s))[0];
        // Leaving the video player's page makes the client stop what it has just moved to the TV.
        if (!target || location.hash.startsWith('#/video')) {
            return;
        }

        const ids = String(options.ItemIds).split(',');
        const id = ids[options.StartIndex || 0] || ids[0];
        const item = await api().getItem(api().getCurrentUserId(), id);
        session = target;
        wasConnected = target.DeviceName;
        if (!(target.NowPlayingItem && target.NowPlayingItem.Id === id)) {
            starting = { id: item.Id, until: Date.now() + 45000, item: item, ticks: options.StartPositionTicks || 0 };
        }

        open();
    }

    function watchCasts() {
        const client = api();
        if (client && client.sendPlayCommand && !client.sendPlayCommand.chromecastRemote) {
            const send = client.sendPlayCommand;
            client.sendPlayCommand = function (sessionId, options) {
                const result = send.apply(this, arguments);
                Promise.resolve(onCastStarted(sessionId, options)).catch(error => console.warn('Chromecast remote: could not open', error));
                return result;
            };
            client.sendPlayCommand.chromecastRemote = true;
        }
    }

    // An unexpected error must leave the user with the client's own remote control.
    function guard(action) {
        return function () {
            if (failed) {
                return;
            }

            try {
                action.apply(this, arguments);
            } catch (error) {
                failed = true;
                console.error('Chromecast remote: showing the standard remote control instead', error);
                if (host) {
                    host.remove();
                }
            }
        };
    }

    const tick = guard(() => {
        if (!api() || !api().getCurrentUserId()) {
            return;
        }

        watchCasts();
        update();
        if (polling || document.hidden || Date.now() < nextPoll || (!connectedName() && !session)) {
            return;
        }

        polling = true;
        nextPoll = Date.now() + (visible() ? 1000 : 3000);
        poll().catch(() => { /* Tried again on the next turn. */ }).then(() => {
            polling = false;
            guard(update)();
        });
    });

    window.addEventListener('hashchange', () => setTimeout(tick, 0));
    window.addEventListener('resize', guard(() => draw()));
    document.addEventListener('visibilitychange', () => {
        nextPoll = 0;
        tick();
    });
    setInterval(tick, 250);
}());

/*
 * "Cast as" in Jellyfin's cast menu, added to its web client by the Chromecast plugin: lets an
 * administrator choose whose account the next cast uses.
 *
 * - In the menu to connect, the choice starts at the administrator every time the menu opens and is
 *   sent when a Chromecast is picked. In the menu of a connected Chromecast it shows and changes
 *   the current choice. The server forgets it when the administrator disconnects.
 * - It knows two versions of each menu: the newer one, and the one of the older layout.
 * - If anything here fails, the menu works as it always does.
 * - Keep it working on older iPhones: nothing that needs more than iOS 14.5.
 */
(function () {
    'use strict';

    const api = () => window.ApiClient;
    const shown = element => !!element && getComputedStyle(element).visibility !== 'hidden' && element.getClientRects().length > 0;

    let info = { Users: [], Chromecasts: [] };
    let chosen = ''; // In the menu to connect; empty for the administrator.
    let openMenu = null; // The menu the row was last made for, while it stays open.
    let watchUntil = 0;
    let timer = 0;

    function find() {
        const connect = document.getElementById('app-remote-play-menu');
        if (shown(connect)) {
            return { root: connect, box: connect.querySelector('.MuiPaper-root'), active: false };
        }

        const active = document.getElementById('app-remote-play-active-menu');
        if (shown(active)) {
            const button = document.querySelector('[aria-controls="app-remote-play-active-menu"]');
            return { root: active, box: active.querySelector('.MuiPaper-root'), active: true, name: button ? button.textContent.trim() : '' };
        }

        // The older layout. Its connect menu is a general one: recognized by having a Chromecast.
        const items = Array.from(document.querySelectorAll('.actionSheet .actionSheetMenuItem'));
        const item = items.filter(i => info.Chromecasts.some(c => c.SessionId === i.dataset.id))[0];
        if (item) {
            return { root: item.closest('.actionSheet'), box: item.parentNode, active: false };
        }

        const disconnect = document.querySelector('.promptDialogContent .btnDisconnect');
        if (disconnect) {
            const content = disconnect.closest('.promptDialogContent');
            const title = content.querySelector('h2');
            return { root: content, box: content, before: disconnect.parentNode, active: true, name: title ? title.textContent.trim() : '' };
        }

        return null;
    }

    const byName = name => info.Chromecasts.filter(c => c.Name === name)[0];

    function send(chromecast, userId) {
        return api().ajax({
            type: 'POST',
            url: api().getUrl(`Chromecast/CastAs/${chromecast.SessionId}`, userId ? { userId: userId } : {})
        }).then(() => {
            chromecast.UserId = userId || null;
        });
    }

    // Casting on the wrong account without noticing is worse than a message.
    function tellFailed(error) {
        console.error('Chromecast: could not set who to cast as', error);
        const message = 'Could not change who you cast as. Disconnect from the Chromecast and try again.';
        if (window.Dashboard && window.Dashboard.alert) {
            window.Dashboard.alert(message);
        } else {
            window.alert(message);
        }
    }

    function makeRow(menu, current, me) {
        const row = document.createElement('div');
        row.className = 'chromecastCastAs';
        row.style.cssText = 'display:flex;flex-wrap:wrap;align-items:center;gap:6px 14px;padding:10px 16px;margin-top:4px;border-top:1px solid rgba(128,128,128,.35);font-size:16px;';

        const label = document.createElement('label');
        label.textContent = 'Cast as';
        label.htmlFor = 'chromecastCastAsUser';

        const select = document.createElement('select');
        select.id = 'chromecastCastAsUser';
        // 16px keeps iPhones from zooming in on it.
        select.style.cssText = 'flex:1;min-width:130px;min-height:44px;padding:0 10px;font:inherit;font-size:16px;color:inherit;background-color:rgba(128,128,128,.22);border:1px solid rgba(128,128,128,.45);border-radius:8px;';
        [{ Id: '', Name: `Me (${me})` }].concat(info.Users).forEach(user => {
            const option = document.createElement('option');
            option.value = user.Id;
            option.textContent = user.Name;
            option.style.cssText = 'color:#111;background:#fff;';
            select.appendChild(option);
        });
        select.value = current;
        row.append(label, select);

        if (menu.active) {
            const note = document.createElement('div');
            note.textContent = 'For what you play from now on, until you disconnect.';
            note.style.cssText = 'flex-basis:100%;max-width:260px;font-size:13px;opacity:.7;';
            row.appendChild(note);
        }

        // The menu has its own keys, such as letters to jump to an item.
        row.addEventListener('keydown', event => {
            if (event.key !== 'Escape' && event.key !== 'Tab') {
                event.stopPropagation();
            }
        });
        select.addEventListener('change', () => {
            if (!menu.active) {
                chosen = select.value;
                return;
            }

            const chromecast = byName(menu.name);
            const before = (chromecast && chromecast.UserId) || '';
            send(chromecast, select.value).catch(error => {
                select.value = before;
                tellFailed(error);
            });
        });
        return row;
    }

    async function show(menu) {
        const user = await api().getCurrentUser();
        if (!user || !user.Policy.IsAdministrator) {
            return;
        }

        info = await api().getJSON(api().getUrl('Chromecast/CastAs'));
        const again = find(); // It may have closed, or its content may have been replaced.
        if (!again || again.root !== menu.root || !info.Users.length) {
            return;
        }

        const chromecast = again.active ? byName(again.name) : info.Chromecasts[0];
        // Closed menus stay in the page, so the other one may still have its row.
        document.querySelectorAll('.chromecastCastAs').forEach(old => old.remove());

        if (chromecast && again.box) {
            again.box.insertBefore(makeRow(again, (again.active && chromecast.UserId) || '', user.Name), again.before || null);
        }
    }

    function look() {
        const menu = find();
        if (menu && menu.root !== openMenu) {
            openMenu = menu.root;
            chosen = '';
            show(menu).catch(error => console.warn('Chromecast: no "Cast as" in the cast menu', error));
        } else if (!menu) {
            openMenu = null;
        }

        // While a menu is open: to notice it closing, so that opening it again starts afresh.
        if (menu || Date.now() < watchUntil) {
            timer = setTimeout(look, 100);
        } else {
            timer = 0;
        }
    }

    function onClick(event) {
        const target = event.target;
        if (!target || !target.closest || !api()) {
            return;
        }

        // A Chromecast is picked: tell the server before the client connects to it.
        const item = target.closest('#app-remote-play-menu [role=menuitem], .actionSheetMenuItem');
        if (item && openMenu && openMenu.contains(item)) {
            const label = item.textContent.trim();
            const chromecast = info.Chromecasts.filter(c => c.SessionId === item.dataset.id || label === `${c.Name} - Chromecast`)[0];
            if (chromecast && (chosen || chromecast.UserId)) {
                send(chromecast, chosen).catch(tellFailed);
            }

            return;
        }

        // Anything else might open a cast menu; look for one for a moment.
        watchUntil = Date.now() + 3000;
        if (!timer) {
            timer = setTimeout(look, 50);
        }
    }

    // For the older layout, whose connect menu is only recognized by the Chromecasts in it.
    function prepare() {
        if (api() && api().getCurrentUserId() && document.querySelector('.headerCastButton')) {
            api().getCurrentUser().then(user => user && user.Policy.IsAdministrator
                ? api().getJSON(api().getUrl('Chromecast/CastAs')).then(next => {
                    info = next;
                })
                : null).catch(() => { /* Asked again later. */ });
        }
    }

    document.addEventListener('click', event => {
        try {
            if (event.target && event.target.closest && event.target.closest('.headerCastButton')) {
                prepare();
            }

            onClick(event);
        } catch (error) {
            console.warn('Chromecast: "Cast as" failed', error);
        }
    }, true);
}());

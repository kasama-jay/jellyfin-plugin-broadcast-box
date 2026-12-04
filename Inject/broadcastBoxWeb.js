(() => {
  if (window.__broadcastBoxWeb) return;
  window.__broadcastBoxWeb = true;
  const log = (...args) => console.info('[Broadcast Box]', ...args);
  const params = () => new URLSearchParams((location.hash.split('?')[1] || ''));
  const itemId = () => params().get('id');
  let refreshGeneration = 0;
  const request = (type, path, data) => ApiClient.fetch({ type, url: ApiClient.getUrl(path), data: data && JSON.stringify(data), contentType: 'application/json' })
    .then(result => result?.status !== 204 && typeof result?.json === 'function' ? result.json() : result);

  function openControl() {
    const id = itemId();
    if (!id) return;
    const detail = document.querySelector('#itemDetailPage:not(.hide)');
    const mediaSourceId = detail?.querySelector('.selectSource')?.value;
    const subtitleStreamIndex = detail?.querySelector('.selectSubtitles')?.value;
    const route = new URLSearchParams({ id, serverId: params().get('serverId') || '', broadcastBox: 'true' });
    if (mediaSourceId) route.set('mediaSourceId', mediaSourceId);
    if (subtitleStreamIndex) route.set('subtitleStreamIndex', subtitleStreamIndex);
    location.hash = `#/details?${route}`;
  }

  function addMenuItem() {
    const sheet = document.querySelector('.actionSheet');
    if (!sheet || sheet.querySelector('.broadcastBoxMenuItem')) return;
    const target = sheet.querySelector('.actionSheetContent');
    if (!target || !itemId()) return;
    const button = document.createElement('button');
    button.type = 'button';
    button.className = 'actionSheetMenuItem emby-button broadcastBoxMenuItem';
    button.innerHTML = '<span class="material-icons">live_tv</span><span class="actionSheetItemText">Broadcast</span>';
    button.onclick = openControl;
    target.appendChild(button);
    log('Broadcast item added to More menu', itemId());
  }

  function renderControl() {
    if (params().get('broadcastBox') !== 'true') return false;
    const id = itemId();
    const detail = document.querySelector('#itemDetailPage');
    if (!id || !detail) return false;
    let page = document.querySelector('#broadcastBoxControlPage');
    if (!page) {
      page = document.createElement('div');
      page.id = 'broadcastBoxControlPage';
      page.className = 'page libraryPage';
      page.innerHTML = '<div class="padded pageContainer"><h1>Broadcast</h1><p>Item: <code></code></p><p id="broadcastBoxLink" hidden>Watch: <a target="_blank" rel="noopener noreferrer"></a></p><button is="emby-button" id="broadcastBoxPlay" class="raised button-submit">Play</button> <button is="emby-button" id="broadcastBoxPause" class="raised" disabled>Pause</button> <button is="emby-button" id="broadcastBoxStop" class="raised button-cancel">Stop</button><p id="broadcastBoxError" role="alert"></p><pre id="broadcastBoxStatus"></pre></div>';
      page.querySelector('code').textContent = id;
      detail.parentElement.appendChild(page);
      const selection = params();
      const mediaSourceId = selection.get('mediaSourceId');
      const subtitle = selection.get('subtitleStreamIndex');
      const subtitleStreamIndex = subtitle === null ? null : Number(subtitle);
      const clearError = () => { page.querySelector('#broadcastBoxError').textContent = ''; };
      page.querySelector('#broadcastBoxPlay').onclick = async () => {
        clearError();
        try {
          const config = await ApiClient.getPluginConfiguration('b4d3d127-a4cb-4d11-aab9-8b29fe6b74f4');
          await request('POST', 'BroadcastBox/session', { itemId: id, preset: config.DefaultPreset ?? 1, mediaSourceId, subtitleStreamIndex });
          await refresh();
        } catch (error) {
          await showError(error);
        }
      };
      const pause = page.querySelector('#broadcastBoxPause');
      pause.onclick = async () => {
        clearError();
        pause.disabled = true;
        page.dataset.pausePending = 'true';
        try {
          await request('POST', `BroadcastBox/items/${id}/pause`);
        } catch (error) {
          showError(error);
        } finally {
          delete page.dataset.pausePending;
          pause.disabled = false;
        }
        await refresh().catch(showError);
      };
      page.querySelector('#broadcastBoxStop').onclick = () => {
        clearError();
        return request('DELETE', 'BroadcastBox/session').then(refresh).catch(showError);
      };
      refresh().catch(showError);
    }
    detail.style.display = 'none'; page.style.display = '';
    return true;
  }

  async function showError(error) {
    const alert = document.querySelector('#broadcastBoxError');
    if (!alert) return;
    const response = error?.response || error;
    let problem;
    try { problem = await response?.json?.(); } catch { /* Not a JSON API error. */ }
    alert.textContent = problem?.detail || problem?.Detail || error?.message || response?.statusText || String(error);
  }

  async function refresh() {
    const page = document.querySelector('#broadcastBoxControlPage');
    if (!page || page.dataset.pausePending) return;
    const generation = ++refreshGeneration;
    const session = await request('GET', 'BroadcastBox/session');
    if (!page.isConnected || page.dataset.pausePending || generation !== refreshGeneration) return;
    page.querySelector('#broadcastBoxStatus').textContent = JSON.stringify(session, null, 2);
    const state = session.Status ?? session.status;
    const currentItem = (session.ItemId ?? session.itemId ?? '').replaceAll('-', '').toLowerCase();
    const pause = page.querySelector('#broadcastBoxPause');
    const paused = state === 'Paused';
    pause.textContent = paused ? 'Resume' : 'Pause';
    pause.disabled = currentItem !== itemId()?.replaceAll('-', '').toLowerCase() || !(paused || state === 'Running');
    const link = page.querySelector('#broadcastBoxLink');
    const url = session.ViewerUrl ?? session.viewerUrl;
    link.hidden = !url;
    if (url) {
      const anchor = link.querySelector('a');
      anchor.href = url;
      anchor.textContent = url;
    }
  }
  document.addEventListener('click', event => { if (event.target.closest('.btnMoreCommands')) setTimeout(addMenuItem, 150); });
  const observer = new MutationObserver(() => { addMenuItem(); renderControl(); });
  observer.observe(document.documentElement, { childList: true, subtree: true });
  setInterval(() => { if (!document.hidden) refresh().catch(showError); }, 2000);
  window.addEventListener('hashchange', () => { document.querySelector('#broadcastBoxControlPage')?.remove(); const detail=document.querySelector('#itemDetailPage'); if(detail) detail.style.display=''; renderControl(); });
  log('Web integration loaded');
})();

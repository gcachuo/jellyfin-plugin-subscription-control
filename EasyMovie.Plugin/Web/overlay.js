(() => {
    const log = (...args) => console.info('[EasyMovie]', ...args);
    const warn = (...args) => console.warn('[EasyMovie]', ...args);

    const STARTUP_TIMEOUT_MS = 4000;
    const PLAYBACK_TIMEOUT_MS = 120000;

    const state = {
        installed: false,
        activeItems: new Set(),
        cachedDecision: null,
        prefetchedUrl: null
    };

    const normalizeId = id => String(id || '').replace(/-/g, '').toLowerCase();

    const getCurrentUserId = api => (
        (typeof api.getCurrentUserId === 'function'
            ? api.getCurrentUserId()
            : (api._serverInfo && api._serverInfo.UserId)) || ''
    );

    const buildStreamUrl = (api, introItemId) => api.getUrl(
        'Videos/' + introItemId + '/stream',
        { static: 'true', api_key: api.accessToken() }
    );

    const extractDecision = raw => {
        const strategy = raw && (raw.strategy || raw.Strategy) ? (raw.strategy || raw.Strategy) : 'none';
        const introItemId = raw && (raw.introItemId || raw.IntroItemId) ? (raw.introItemId || raw.IntroItemId) : null;
        const cacheTtlSeconds = Number((raw && (raw.cacheTtlSeconds ?? raw.CacheTtlSeconds)) || 0);
        const rawIds = (raw && (raw.pluginVideoIds || raw.PluginVideoIds)) || [];
        const pluginVideoIds = new Set();
        for (let i = 0; i < rawIds.length; i++) {
            const norm = normalizeId(rawIds[i]);
            if (norm) pluginVideoIds.add(norm);
        }
        if (introItemId) {
            pluginVideoIds.add(normalizeId(introItemId));
        }
        return { strategy, introItemId, cacheTtlSeconds, pluginVideoIds };
    };

    const prefetchStreamHeader = (api, origFetch, introItemId) => {
        if (!introItemId || !api.accessToken || !api.accessToken()) return;
        const url = buildStreamUrl(api, introItemId);
        if (state.prefetchedUrl === url) return;
        state.prefetchedUrl = url;

        try {
            origFetch(url, {
                method: 'GET',
                headers: { Range: 'bytes=0-524287' },
                credentials: 'same-origin'
            }).then(res => {
                if (res && res.ok && typeof res.arrayBuffer === 'function') {
                    return res.arrayBuffer();
                }
                return null;
            }).catch(() => null);
        } catch (err) {
            warn('prefetchStreamHeader failed', err);
        }
    };

    const triggerMainItemWarmup = (api, origFetch, itemId) => {
        if (!itemId || !api.accessToken || !api.accessToken()) return;
        try {
            const url = api.getUrl('EasyMoviePreroll/WarmupMain', {
                itemId: itemId,
                api_key: api.accessToken()
            });
            origFetch(url, {
                method: 'POST',
                headers: { 'X-Emby-Token': api.accessToken() },
                credentials: 'same-origin'
            }).catch(() => null);
        } catch (err) {
            warn('triggerMainItemWarmup failed', err);
        }
    };

    const warmUp = (api, origAjax, origFetch) => {
        try {
            if (!api.accessToken || !api.accessToken() || !getCurrentUserId(api)) return;
            const url = api.getUrl('EasyMoviePreroll/Preload');
            origAjax({ type: 'GET', url: url, dataType: 'json' }).then(raw => {
                const parsed = extractDecision(raw);
                if (parsed.strategy === 'overlay' && parsed.introItemId) {
                    if (parsed.cacheTtlSeconds > 0) {
                        state.cachedDecision = {
                            userId: getCurrentUserId(api),
                            strategy: parsed.strategy,
                            introItemId: parsed.introItemId,
                            pluginVideoIds: parsed.pluginVideoIds,
                            expiresAt: Date.now() + (parsed.cacheTtlSeconds * 1000)
                        };
                    }
                    prefetchStreamHeader(api, origFetch, parsed.introItemId);
                }
            }).catch(err => {
                warn('preload failed', err);
            });
        } catch (err) {
            warn('warmUp error', err);
        }
    };

    const getCachedOrFetchDecision = async (api, origAjax, origFetch, itemId) => {
        const currentUserId = getCurrentUserId(api);
        const normItem = normalizeId(itemId);

        if (state.cachedDecision && state.cachedDecision.userId !== currentUserId) {
            state.cachedDecision = null;
        }

        if (state.cachedDecision && Date.now() < state.cachedDecision.expiresAt) {
            if (state.cachedDecision.pluginVideoIds.has(normItem)) {
                return { strategy: 'none', introItemId: null };
            }
            return state.cachedDecision;
        }

        const url = api.getUrl('EasyMoviePreroll/Decision', { itemId: itemId });
        const raw = await origAjax({ type: 'GET', url: url, dataType: 'json' });
        const parsed = extractDecision(raw);
        if (parsed.strategy === 'overlay' && parsed.introItemId && parsed.cacheTtlSeconds > 0) {
            state.cachedDecision = {
                userId: currentUserId,
                strategy: parsed.strategy,
                introItemId: parsed.introItemId,
                pluginVideoIds: parsed.pluginVideoIds,
                expiresAt: Date.now() + (parsed.cacheTtlSeconds * 1000)
            };
            prefetchStreamHeader(api, origFetch, parsed.introItemId);
        }
        return parsed;
    };

    const getIntroItemId = input => {
        const url = typeof input === 'string' ? input : (input && input.url);
        if (!url) return null;
        const match = url.match(/\/Items\/([^/?]+)\/Intros(?:\?|$)/i);
        return match ? match[1] : null;
    };

    const emptyIntrosObject = () => ({ Items: [], TotalRecordCount: 0, items: [], totalRecordCount: 0 });

    const emptyIntrosResponse = () => new Response(
        JSON.stringify(emptyIntrosObject()),
        { status: 200, statusText: 'OK', headers: { 'Content-Type': 'application/json' } }
    );

    const playOverlay = introItemId => new Promise(resolve => {
        const api = window.ApiClient;
        const prevFocus = document.activeElement;
        const overlay = document.createElement('div');
        const spinner = document.createElement('div');
        const video = document.createElement('video');
        const skip = document.createElement('button');
        let finished = false;
        let startupTimer = null;
        let playbackTimer = null;

        const onKeyDown = e => {
            const key = e.key;
            const code = e.keyCode || e.which;
            if (
                key === 'Enter' ||
                key === ' ' ||
                key === 'Escape' ||
                key === 'Backspace' ||
                key === 'GoBack' ||
                key === 'BrowserBack' ||
                code === 13 ||
                code === 27 ||
                code === 461 ||
                code === 10009
            ) {
                e.preventDefault();
                e.stopPropagation();
                finish(true);
            }
        };

        const finish = completed => {
            if (finished) return;
            finished = true;
            if (startupTimer) window.clearTimeout(startupTimer);
            if (playbackTimer) window.clearTimeout(playbackTimer);
            window.removeEventListener('keydown', onKeyDown, true);
            try {
                video.pause();
                video.removeAttribute('src');
                video.load();
            } catch (err) {
                warn('video cleanup error', err);
            }
            overlay.remove();
            if (prevFocus && typeof prevFocus.focus === 'function') {
                try { prevFocus.focus(); } catch (err) {}
            }
            resolve(completed);
        };

        startupTimer = window.setTimeout(() => {
            warn('overlay startup timed out (4s)');
            finish(false);
        }, STARTUP_TIMEOUT_MS);

        playbackTimer = window.setTimeout(() => {
            warn('overlay timed out (120s)');
            finish(false);
        }, PLAYBACK_TIMEOUT_MS);

        overlay.style.cssText = 'position:fixed;inset:0;z-index:2147483647;display:flex;align-items:center;justify-content:center;background:#000;';
        spinner.style.cssText = 'position:absolute;width:48px;height:48px;border:4px solid rgba(255,255,255,.25);border-top-color:#fff;border-radius:50%;animation:easymovie-spin 0.8s linear infinite;';
        if (!document.getElementById('easymovie-preroll-style')) {
            const style = document.createElement('style');
            style.id = 'easymovie-preroll-style';
            style.textContent = '@keyframes easymovie-spin{to{transform:rotate(360deg)}}';
            document.head.appendChild(style);
        }

        video.style.cssText = 'width:100%;height:100%;object-fit:contain;opacity:0;transition:opacity 150ms ease;';
        video.dataset.easymovieOverlay = 'true';
        video.autoplay = true;
        video.playsInline = true;
        video.setAttribute('playsinline', '');
        video.setAttribute('webkit-playsinline', '');
        video.controls = false;
        video.src = buildStreamUrl(api, introItemId);

        const clearStartupTimer = () => {
            if (startupTimer) {
                window.clearTimeout(startupTimer);
                startupTimer = null;
            }
        };

        video.addEventListener('canplay', clearStartupTimer, { once: true });
        video.addEventListener('playing', () => {
            clearStartupTimer();
            spinner.style.display = 'none';
            video.style.opacity = '1';
        }, { once: true });
        video.addEventListener('ended', () => { log('overlay video ended'); finish(true); }, { once: true });
        video.addEventListener('error', e => { warn('overlay video error:', e, 'code:', video.error && video.error.code); finish(false); }, { once: true });

        skip.type = 'button';
        skip.textContent = 'Omitir intro';
        skip.style.cssText = 'position:absolute;right:2rem;bottom:2rem;border:0;border-radius:.25rem;padding:.75rem 1rem;background:#fff;color:#000;font-size:1rem;font-weight:600;cursor:pointer;outline:3px solid #00a4dc;outline-offset:3px;';
        skip.addEventListener('click', () => { log('skip button clicked'); finish(true); }, { once: true });

        overlay.append(spinner, video, skip);
        document.body.appendChild(overlay);
        window.addEventListener('keydown', onKeyDown, true);
        try {
            skip.focus({ preventScroll: true });
        } catch (err) {
            try { skip.focus(); } catch (err2) {}
        }
        log('overlay appended to DOM, calling video.play()...');

        const playPromise = video.play();
        if (playPromise && typeof playPromise.then === 'function') {
            playPromise
                .then(() => log('overlay video.play() succeeded'))
                .catch(err => { warn('overlay video.play() rejected:', err && err.name, err && err.message); finish(false); });
        } else {
            log('overlay video.play() returned non-promise');
        }
    });

    const install = () => {
        if (state.installed) return true;
        const api = window.ApiClient;
        if (!api || typeof api.ajax !== 'function') return false;

        const origAjax = api.ajax.bind(api);
        const origFetch = window.fetch.bind(window);

        api.ajax = function (options) {
            const url = (options && options.url) || '';
            if (url.indexOf('EasyMoviePreroll/') !== -1) {
                return origAjax(options);
            }
            const itemId = getIntroItemId(url);
            if (!itemId || state.activeItems.has(itemId)) {
                return origAjax(options);
            }

            state.activeItems.add(itemId);
            log('intercepted Intros request via ApiClient.ajax, itemId=', itemId);

            const origPromise = origAjax(options);
            origPromise.catch(() => null);
            const decisionPromise = getCachedOrFetchDecision(api, origAjax, origFetch, itemId);

            return (async () => {
                try {
                    const decision = await decisionPromise;
                    const strategy = decision.strategy;
                    const introItemId = decision.introItemId;
                    log('decision strategy=', strategy, 'introItemId=', introItemId);

                    if (strategy === 'overlay' && introItemId) {
                        triggerMainItemWarmup(api, origFetch, itemId);
                        const completed = await playOverlay(introItemId);
                        log('overlay finished, completed=', completed);
                        if (completed) {
                            return emptyIntrosObject();
                        }
                    }
                    return await origPromise;
                } catch (error) {
                    warn('overlay failed, falling back to native intro', error);
                    return await origPromise;
                } finally {
                    state.activeItems.delete(itemId);
                }
            })();
        };

        window.fetch = function (input, init) {
            const itemId = getIntroItemId(input);
            if (!itemId || state.activeItems.has(itemId)) {
                return origFetch(input, init);
            }

            state.activeItems.add(itemId);
            log('intercepted Intros request via fetch, itemId=', itemId);

            const origPromise = origFetch(input, init);
            origPromise.catch(() => null);
            const decisionPromise = getCachedOrFetchDecision(api, origAjax, origFetch, itemId);

            return (async () => {
                try {
                    const decision = await decisionPromise;
                    if (decision.strategy === 'overlay' && decision.introItemId) {
                        triggerMainItemWarmup(api, origFetch, itemId);
                        const completed = await playOverlay(decision.introItemId);
                        log('overlay finished, completed=', completed);
                        if (completed) {
                            return emptyIntrosResponse();
                        }
                    }
                    return await origPromise;
                } catch (error) {
                    warn('overlay failed, falling back to native intro', error);
                    return await origPromise;
                } finally {
                    state.activeItems.delete(itemId);
                }
            })();
        };

        state.installed = true;
        log('overlay installed (API interception: ApiClient.ajax + fetch)');
        warmUp(api, origAjax, origFetch);
        return true;
    };

    if (!install()) {
        log('install failed, retrying...');
        const retry = window.setInterval(() => {
            if (install()) {
                log('install succeeded on retry');
                window.clearInterval(retry);
            }
        }, 250);
        window.setTimeout(() => {
            window.clearInterval(retry);
            log('install retry gave up after 10s');
        }, 10000);
    }
})();

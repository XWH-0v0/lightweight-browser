// Skiff page monitor v2 (M0-3 / M1 lifecycle / M1 diagnostics).
// Injected once per document by CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync
// (see src/Skiff/Services/MonitorScript.cs).
//
// Contract, once per second. The v0/v1 messages below are unchanged; v2 only
// adds the longtask signal:
//   - player (only while the page has a "main" video):
//       { type: "player", url, currentTime, playbackRate, volume, muted, paused,
//         fullscreen, partIndex, qualityLabel, readyState, bufferedEnd }
//     No main video -> no player message. MonitorScript clears its cache on
//     navigation, so "no message" is what a non-video page or a player rewrite
//     looks like.
//   - form (only when the value changed, throttled to the same 1s cadence):
//       { type: "form", hasInput: bool }
//     true while a VISIBLE editable element (text-like input, textarea,
//     explicitly contenteditable element) holds a non-empty value; false once
//     cleared. Hidden token inputs and invisible editables are excluded (R24:
//     "user has in-progress form input", not site default values).
//   - capture (only when the value changed, same cadence):
//       { type: "capture", active: bool }
//     true while a MediaStream obtained through navigator.mediaDevices.getUserMedia
//     or navigator.mediaDevices.getDisplayMedia (screen share) still has a live
//     track.
//   - audio (only when the value changed, same cadence):
//       { type: "audio", audible: bool }
//     true while ANY media element on the page (audio or video) is playing,
//     unmuted and has volume > 0. The player message above only exists when the
//     page has a main video, so a hidden music/podcast tab would otherwise look
//     silent and be demoted; this signal makes the "正在发声" exemption
//     media-agnostic. The paused-default-true semantics of the player message
//     are unchanged.
//   - longtask (v2, once per 10s window, and only when at least one long task
//     was observed in that window):
//       { type: "longtask", count: int, totalMs: double }
//     PerformanceObserver("longtask") entries (>50ms main-thread blocks) are
//     counted and their durations summed; the accumulated window is posted and
//     reset on the tenth tick of the existing 1s interval.
//
// Cadence (perf batch 2026-12-12, revised same day): the layout-forcing work
// (main-video selector/rect scan and the form visibility scan) runs only every
// HIDDEN_RESCAN_TICKS-th tick; between rescans the cached main video (cheap
// isConnected re-check) supplies the player message from plain property reads.
// The cache applies to hidden AND visible playing pages — a per-second forced
// layout on a heavy bilibili page contends with the site's own part-switch
// reinit. A cache miss always rescans, so a hidden hot-restart prewarm still
// discovers its player without extra delay. The form scan keeps the 1s cadence
// only on visible pages without a playing main video (form-only tabs); audio
// and capture signals stay 1s everywhere (exemption timeliness). The first tick
// always full-scans (hidden-from-start form exemption). Becoming visible ticks
// immediately.
//
// Main-video selection (second-review revision): a known main-player selector wins;
// otherwise the video with the largest rendered area wins, with small rendered
// videos (homepage hover previews, thumbnails) ignored. That keeps an incidental
// <video> from marking the tab as an active media tab.
(() => {
    'use strict';

    try {
        if (window.__skiffMonitorInstalled) {
            return;
        }
        window.__skiffMonitorInstalled = true;

        // Only the top frame reports. Bilibili pages can host player iframes, and
        // the probe is injected into every frame: without this guard the same tab
        // would report twice and the shell would see two competing states.
        let isTopFrame = false;
        try {
            isTopFrame = window.top === window.self;
        } catch (e) {
            isTopFrame = false;
        }
        if (!isTopFrame) {
            return;
        }

        // ---- visibility-aware cadence -------------------------------------
        let hidden = document.visibilityState === 'hidden';
        let tickCount = 0;
        const HIDDEN_RESCAN_TICKS = 5;
        let cachedVideo = null;

        try {
            document.addEventListener('visibilitychange', function () {
                const nowHidden = document.visibilityState === 'hidden';
                if (nowHidden === hidden) {
                    return;
                }
                hidden = nowHidden;
                if (!hidden) {
                    // Back in the foreground: refresh every signal right away.
                    tick();
                }
            });
        } catch (e) {
            // Best effort; the periodic tick still works without the listener.
        }

        const MAIN_PLAYER_SELECTORS = [
            '.bpx-player-video-area video',
            '.bpx-player-container video',
            '.bilibili-player video',
            '#bilibili-player video'
        ];

        // A rendered area below this (or either side below the minimum) is treated
        // as a preview/thumbnail rather than the page's main video.
        const MIN_MAIN_VIDEO_AREA = 100000; // px^2, e.g. 400x250
        const MIN_MAIN_VIDEO_WIDTH = 200;
        const MIN_MAIN_VIDEO_HEIGHT = 100;

        function renderedArea(video) {
            const rect = video.getBoundingClientRect();
            if (!rect || rect.width <= 0 || rect.height <= 0) {
                return 0;
            }
            return rect.width * rect.height;
        }

        function selectMainVideo() {
            for (let i = 0; i < MAIN_PLAYER_SELECTORS.length; i++) {
                const candidates = document.querySelectorAll(MAIN_PLAYER_SELECTORS[i]);
                for (let j = 0; j < candidates.length; j++) {
                    const candidate = candidates[j];
                    if (candidate.isConnected && renderedArea(candidate) > 0) {
                        return candidate;
                    }
                }
            }

            let best = null;
            let bestArea = 0;
            const videos = document.querySelectorAll('video');
            for (let i = 0; i < videos.length; i++) {
                const video = videos[i];
                if (!video.isConnected) {
                    continue;
                }
                const rect = video.getBoundingClientRect();
                if (rect.width < MIN_MAIN_VIDEO_WIDTH || rect.height < MIN_MAIN_VIDEO_HEIGHT) {
                    continue;
                }
                const area = rect.width * rect.height;
                if (area < MIN_MAIN_VIDEO_AREA || area <= bestArea) {
                    continue;
                }
                best = video;
                bestArea = area;
            }
            return best;
        }

        // 0-based part index from Bilibili's ?p= query parameter (1 is the first
        // part in the URL); 0 when absent or unparsable.
        function readPartIndex() {
            try {
                const part = new URLSearchParams(window.location.search).get('p');
                const value = part === null ? 1 : parseInt(part, 10);
                return Number.isFinite(value) && value > 0 ? value - 1 : 0;
            } catch (e) {
                return 0;
            }
        }

        // Best-effort quality label; Bilibili's bpx player exposes the current
        // quality text in this element. Returns null rather than guessing.
        function readQualityLabel() {
            try {
                const element = document.querySelector('.bpx-player-ctrl-quality-result');
                if (!element || !element.textContent) {
                    return null;
                }
                const label = element.textContent.trim();
                return label.length === 0 ? null : label.slice(0, 32);
            } catch (e) {
                return null;
            }
        }

        function readBufferedEnd(video) {
            try {
                const ranges = video.buffered;
                return ranges && ranges.length > 0 ? ranges.end(ranges.length - 1) : 0;
            } catch (e) {
                return 0;
            }
        }

        function readFullscreen() {
            return !!(document.fullscreenElement || document.webkitFullscreenElement);
        }

        function postMessage(message) {
            try {
                if (window.chrome && window.chrome.webview && window.chrome.webview.postMessage) {
                    window.chrome.webview.postMessage(message);
                }
            } catch (e) {
                // Never let reporting break the page it observes.
            }
        }

        // Between rescans the cached element supplies the player state through
        // plain property reads (no querySelectorAll/getBoundingClientRect, so no
        // forced layout). A disconnected or missing cache always rescans. The
        // cache applies to VISIBLE pages too: a playing bilibili page carries
        // preview videos and editables, and a per-second forced layout there
        // contends with the site's own part-switch reinit work.
        function selectMainVideoCached(fullScan) {
            if (!fullScan && cachedVideo && cachedVideo.isConnected) {
                return cachedVideo;
            }
            cachedVideo = selectMainVideo();
            return cachedVideo;
        }

        function reportPlayer(fullScan) {
            try {
                const video = selectMainVideoCached(fullScan);
                if (!video) {
                    return;
                }

                postMessage({
                    type: 'player',
                    url: window.location.href,
                    currentTime: Number.isFinite(video.currentTime) ? video.currentTime : 0,
                    playbackRate: video.playbackRate,
                    volume: video.volume,
                    muted: !!video.muted,
                    paused: !!video.paused,
                    fullscreen: readFullscreen(),
                    partIndex: readPartIndex(),
                    qualityLabel: readQualityLabel(),
                    readyState: video.readyState,
                    bufferedEnd: readBufferedEnd(video)
                });
            } catch (e) {
                // Never let the probe break the page it observes.
            }
        }

        // ---- media audibility signal -------------------------------------
        // The player message only covers the page's main VIDEO. A hidden
        // music/podcast tab has no video at all, so without this signal the
        // lifecycle engine would demote it and playback would stop (round-3
        // finding: hidden controllers also report IsDocumentPlayingAudio=false).
        let mediaAudible = false;
        let audioDirty = true;

        function hasAudibleMedia() {
            try {
                const media = document.querySelectorAll('audio, video');
                for (let i = 0; i < media.length; i++) {
                    const element = media[i];
                    if (!element || !element.isConnected) {
                        continue;
                    }
                    if (element.paused || element.ended || element.muted) {
                        continue;
                    }
                    if (typeof element.volume === 'number' && element.volume > 0) {
                        return true;
                    }
                }
            } catch (e) {
                // A hostile page must not break the probe.
            }

            return false;
        }

        function refreshAudibleSignal() {
            const value = hasAudibleMedia();
            if (value !== mediaAudible) {
                mediaAudible = value;
                audioDirty = true;
            }
        }

        // ---- form signal -------------------------------------------------
        // A tab with user-typed form input must not be demoted. R24: "in-progress
        // form input" means a VISIBLE, editable element with a value, not any
        // hidden token field (CSRF defaults) or invisible off-screen honeypot.
        // The scan is event-driven for responsiveness and repeated once per
        // second so programmatic/autofill changes that fire no input event are
        // still seen.
        const EDITABLE_SELECTOR =
            'input, textarea, [contenteditable=""], [contenteditable="true"], '
            + '[contenteditable="plaintext-only"]';

        // Types whose value is not user-authored text; a page full of checkboxes
        // must not count as "form input in progress". type=hidden is the main
        // source of site default values (tokens) and is excluded here.
        const NON_TEXT_INPUT_TYPES = [
            'button', 'checkbox', 'color', 'file', 'hidden', 'image',
            'radio', 'range', 'reset', 'submit'
        ];

        function isEditable(element) {
            if (!element) {
                return false;
            }

            const tag = element.tagName;
            if (tag === 'INPUT') {
                const type = (element.getAttribute('type') || 'text').toLowerCase();
                if (NON_TEXT_INPUT_TYPES.indexOf(type) >= 0) {
                    return false;
                }
                return !element.disabled && !element.readOnly;
            }

            if (tag === 'TEXTAREA') {
                return !element.disabled && !element.readOnly;
            }

            return element.isContentEditable === true;
        }

        function hasNonEmptyValue(element) {
            if (element.tagName === 'INPUT' || element.tagName === 'TEXTAREA') {
                return typeof element.value === 'string' && element.value.length > 0;
            }

            // Contenteditable elements have no value property; browsers leave a
            // stray <br> behind after clearing, hence the trim.
            return (element.textContent || '').trim().length > 0;
        }

        // A layout box with non-zero area plus computed display/visibility
        // excludes type=hidden (no box), display:none ancestors, visibility:hidden
        // ancestors and invisible honeypots. If visibility cannot be proven, the
        // element is not counted (no false exemption).
        function isVisible(element) {
            try {
                if (typeof element.getClientRects !== 'function') {
                    return false;
                }

                const rects = element.getClientRects();
                if (!rects || rects.length === 0) {
                    return false;
                }

                let hasArea = false;
                for (let i = 0; i < rects.length; i++) {
                    if (rects[i].width > 0 && rects[i].height > 0) {
                        hasArea = true;
                        break;
                    }
                }
                if (!hasArea) {
                    return false;
                }

                const style = window.getComputedStyle(element);
                if (!style) {
                    return false;
                }

                return style.display !== 'none'
                    && style.visibility !== 'hidden'
                    && style.visibility !== 'collapse';
            } catch (e) {
                return false;
            }
        }

        function scanFormInput() {
            try {
                const elements = document.querySelectorAll(EDITABLE_SELECTOR);
                for (let i = 0; i < elements.length; i++) {
                    const element = elements[i];
                    if (isEditable(element)
                        && hasNonEmptyValue(element)
                        && isVisible(element)) {
                        return true;
                    }
                }
            } catch (e) {
                // A hostile page must not break the probe.
            }

            return false;
        }

        let formHasInput = false;
        let formDirty = true;

        function refreshFormSignal() {
            const value = scanFormInput();
            if (value !== formHasInput) {
                formHasInput = value;
                formDirty = true;
            }
        }

        function onFormEvent() {
            refreshFormSignal();
        }

        try {
            document.addEventListener('focusin', onFormEvent, true);
            document.addEventListener('focusout', onFormEvent, true);
            document.addEventListener('input', onFormEvent, true);
            document.addEventListener('change', onFormEvent, true);
        } catch (e) {
            // Best effort; the periodic scan still works without listeners.
        }

        // ---- capture signal ----------------------------------------------
        // Hook getUserMedia and getDisplayMedia so an active camera/mic/screen
        // capture exempts the tab. Live track state is re-read every tick, which
        // also catches MediaStreamTrack.stop() (it does not fire an "ended" event).
        const captureStreams = [];
        let captureActive = false;
        let captureDirty = true;

        function hasLiveCapture() {
            for (let i = 0; i < captureStreams.length; i++) {
                try {
                    const tracks = captureStreams[i].getTracks();
                    for (let j = 0; j < tracks.length; j++) {
                        if (tracks[j].readyState === 'live') {
                            return true;
                        }
                    }
                } catch (e) {
                    // Ignore a stream whose tracks disappeared.
                }
            }

            return false;
        }

        function refreshCaptureSignal() {
            const value = hasLiveCapture();
            if (value !== captureActive) {
                captureActive = value;
                captureDirty = true;
            }
        }

        function instrumentMediaRequest(mediaDevices, methodName) {
            try {
                if (!mediaDevices || typeof mediaDevices[methodName] !== 'function') {
                    return;
                }

                const original = mediaDevices[methodName].bind(mediaDevices);
                mediaDevices[methodName] = function (constraints) {
                    const pending = original(constraints);
                    try {
                        pending.then(function (stream) {
                            captureStreams.push(stream);
                            refreshCaptureSignal();
                        }, function () {
                            // A denied/failed request is not a capture.
                        });
                    } catch (e) {
                        // Ignore instrumentation failures.
                    }
                    return pending;
                };
            } catch (e) {
                // Method may be non-writable (insecure origin); best effort.
            }
        }

        try {
            const mediaDevices = navigator.mediaDevices;
            instrumentMediaRequest(mediaDevices, 'getUserMedia');
            instrumentMediaRequest(mediaDevices, 'getDisplayMedia');
        } catch (e) {
            // navigator.mediaDevices may be missing (insecure origin).
        }

        // ---- longtask signal (v2) ----------------------------------------
        // Long tasks are main-thread blocks longer than 50ms: the closest page
        // signal to "the UI felt stuck". Entries accumulate here and are posted
        // once per 10s window; a quiet window posts nothing.
        const LONG_TASK_REPORT_TICKS = 10;
        let longTaskCount = 0;
        let longTaskTotalMs = 0;
        let longTaskTicks = 0;

        try {
            if (typeof PerformanceObserver === 'function') {
                const longTaskObserver = new PerformanceObserver(function (list) {
                    try {
                        const entries = list.getEntries();
                        for (let i = 0; i < entries.length; i++) {
                            const duration = entries[i].duration;
                            if (typeof duration === 'number' && isFinite(duration) && duration > 0) {
                                longTaskCount++;
                                longTaskTotalMs += duration;
                            }
                        }
                    } catch (e) {
                        // A malformed entry must not break the probe.
                    }
                });
                longTaskObserver.observe({ entryTypes: ['longtask'] });
            }
        } catch (e) {
            // "longtask" is unsupported in some engines; the report stays empty.
        }

        function reportLongTasks() {
            longTaskTicks++;
            if (longTaskTicks < LONG_TASK_REPORT_TICKS) {
                return;
            }

            longTaskTicks = 0;
            if (longTaskCount === 0) {
                return;
            }

            const count = longTaskCount;
            const totalMs = longTaskTotalMs;
            longTaskCount = 0;
            longTaskTotalMs = 0;
            postMessage({ type: 'longtask', count: count, totalMs: totalMs });
        }

        function reportSignals(fullScan) {
            // The form scan forces layout (getClientRects/getComputedStyle per
            // editable). It runs every tick only where the exemption cannot
            // wait: a visible page with no playing main video (form-only tabs).
            // Hidden pages and playing video pages rescan every 5th tick; the
            // 10s lifecycle tick still sees the signal in time. Audio and
            // capture are cheap property reads and stay every-tick so the
            // lifecycle exemptions remain timely.
            const videoPlaying = !!(cachedVideo && cachedVideo.isConnected && !cachedVideo.paused);
            if (fullScan || (!hidden && !videoPlaying)) {
                refreshFormSignal();
            }
            refreshCaptureSignal();
            refreshAudibleSignal();

            if (formDirty) {
                formDirty = false;
                postMessage({ type: 'form', hasInput: formHasInput });
            }

            if (captureDirty) {
                captureDirty = false;
                postMessage({ type: 'capture', active: captureActive });
            }

            if (audioDirty) {
                audioDirty = false;
                postMessage({ type: 'audio', audible: mediaAudible });
            }
        }

        // Shared helpers used by HotRestartService's post-load seek and playback
        // restore scripts, so they target exactly the video the reporter selected.
        window.__skiff = {
            mainVideo: selectMainVideo,
            audible: hasAudibleMedia,
            seek: function (seconds) {
                const video = selectMainVideo();
                if (!video) {
                    return 'no-video';
                }
                try {
                    video.currentTime = Number(seconds);
                    return 'ok';
                } catch (e) {
                    return 'error';
                }
            }
        };

        function tick() {
            tickCount++;
            // The first tick always full-scans even when the document starts
            // hidden (session-restored background tab): the form exemption must
            // exist before the first lifecycle tick can demote the tab. Later
            // rescans (selector/rect work) run every 5th tick; between them the
            // cached main video supplies player state without forced layout.
            const fullScan = tickCount === 1 || (tickCount % HIDDEN_RESCAN_TICKS === 0);
            reportPlayer(fullScan);
            reportSignals(fullScan);
            reportLongTasks();
        }

        tick();
        window.setInterval(tick, 1000);
    } catch (e) {
        // Monitoring is best-effort; never break the host page.
    }
})();

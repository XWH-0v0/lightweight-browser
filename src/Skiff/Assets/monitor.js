// Skiff page monitor v0 (M0-3).
// Injected once per document by CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync
// (see src/Skiff/Services/MonitorScript.cs).
//
// Contract: every second, when the page has a "main" video, post one WebMessage:
//   { type: "player", url, currentTime, playbackRate, volume, muted, fullscreen,
//     partIndex, qualityLabel, readyState, bufferedEnd }
// No main video -> send nothing. MonitorScript clears its cache on navigation, so
// "no message" is what a non-video page or a Bilibili player rewrite looks like.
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

        function report() {
            try {
                const video = selectMainVideo();
                if (!video) {
                    return;
                }

                const message = {
                    type: 'player',
                    url: window.location.href,
                    currentTime: Number.isFinite(video.currentTime) ? video.currentTime : 0,
                    playbackRate: video.playbackRate,
                    volume: video.volume,
                    muted: !!video.muted,
                    fullscreen: readFullscreen(),
                    partIndex: readPartIndex(),
                    qualityLabel: readQualityLabel(),
                    readyState: video.readyState,
                    bufferedEnd: readBufferedEnd(video)
                };

                if (window.chrome && window.chrome.webview && window.chrome.webview.postMessage) {
                    window.chrome.webview.postMessage(message);
                }
            } catch (e) {
                // Never let the probe break the page it observes.
            }
        }

        // Shared helpers used by HotRestartService's post-load seek and playback
        // restore scripts, so they target exactly the video the reporter selected.
        window.__skiff = {
            mainVideo: selectMainVideo,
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

        report();
        window.setInterval(report, 1000);
    } catch (e) {
        // Monitoring is best-effort; never break the host page.
    }
})();

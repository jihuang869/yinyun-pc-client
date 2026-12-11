/**
 * 主页面 ⇄ 客户端桥 (Bridge)
 * ------------------------------------------------------------
 * 现在浮动播放条和桌面歌词都是「独立的客户端窗口」（不在页面内），
 * 因此本脚本只做两件事：
 *   1. 把当前播放状态（歌名/歌手/封面/进度/播放态/歌词）postMessage 给 C# 客户端；
 *   2. 暴露 window.LxBridge.command(action)，让客户端窗口发来的按钮指令
 *      能作用到本页唯一的 <audio> 上。
 *
 * 上报使用 audio 的 timeupdate 等事件（媒体播放会阻止后台节流），
 * 所以即使主窗口隐藏到托盘，浮动条/桌面歌词也能持续刷新。
 */
(function () {
    'use strict';

    let lastSentAt = 0;
    const MIN_GAP = 200;   // 节流：最快 200ms 一次

    function txtOf(el) {
        if (!el) return '';
        return (((el.dataset && el.dataset.text) || el.textContent) || '').trim();
    }

    function lyricLine(lines, i) {
        if (!lines || i < 0 || i >= lines.length) return '';
        const l = lines[i];
        if (l && typeof l === 'object') return (l.text || l.content || '') || '';
        return l ? String(l) : '';
    }

    /**
     * 计算歌词信息：当前行文本、下一行文本。
     * 优先用 LinePlayer 解析出的行（每行有 ms 时间），否则退回 window.currentLyricLines。
     */
    function buildLyricInfo() {
        const lp = (typeof lyricPlayer !== 'undefined' && lyricPlayer) ? lyricPlayer : null;
        const lines = (lp && Array.isArray(lp.lines)) ? lp.lines : null;
        const a = document.getElementById('audio-player');
        const tMs = (a && Number.isFinite(a.currentTime)) ? a.currentTime * 1000 : 0;

        if (!lines || !lines.length) {
            const fb = window.currentLyricLines || [];
            const idx = (typeof window.currentLyricIndex === 'number') ? window.currentLyricIndex : -1;
            return { cur: lyricLine(fb, idx), next: lyricLine(fb, idx + 1) };
        }

        let idx = -1;
        for (let i = 0; i < lines.length; i++) {
            if ((lines[i].time || 0) <= tMs) idx = i;
            else break;
        }
        if (idx < 0) {
            return { cur: '', next: (lines[0] && lines[0].text) || '' };
        }

        const line = lines[idx];
        const nextLine = lines[idx + 1];
        return {
            cur: line.text || '',
            next: nextLine ? (nextLine.text || '') : ''
        };
    }

    function buildState() {
        const a = document.getElementById('audio-player');
        const dur = (a && Number.isFinite(a.duration) && a.duration > 0) ? a.duration : 0;
        const cur = (a && Number.isFinite(a.currentTime)) ? a.currentTime : 0;
        const playing = !!(a && !a.paused);

        const li = buildLyricInfo();

        return {
            type: 'state',
            title: txtOf(document.getElementById('player-title')),
            artist: txtOf(document.getElementById('player-artist')),
            cover: (document.getElementById('player-cover') || {}).src || '',
            playing: playing,
            cur: Math.round(cur * 10) / 10,
            dur: Math.round(dur * 10) / 10,
            lyricCur: li.cur,
            lyricNext: li.next
        };
    }

    function hasBridge() {
        return !!(window.chrome && window.chrome.webview && window.chrome.webview.postMessage);
    }

    function send() {
        if (!hasBridge()) return;
        try { window.chrome.webview.postMessage(buildState()); } catch (e) { /* 忽略 */ }
    }

    function sendThrottled() {
        const now = Date.now();
        if (now - lastSentAt < MIN_GAP) return;
        lastSentAt = now;
        send();
    }

    // 供 C# 客户端窗口调用：window.LxBridge.command('toggle'|'next'|'prev'|'seek', ratio)
    function command(action, arg) {
        const a = document.getElementById('audio-player');
        if (action === 'toggle') {
            if (typeof window.togglePlay === 'function') window.togglePlay();
        } else if (action === 'next') {
            if (typeof window.playNext === 'function') window.playNext();
        } else if (action === 'prev') {
            if (typeof window.playPrev === 'function') window.playPrev();
        } else if (action === 'seek' && a && a.duration && Number.isFinite(a.duration)) {
            const r = Math.max(0, Math.min(1, Number(arg) || 0));
            a.currentTime = r * a.duration;
        }
        setTimeout(send, 120);
    }

    function init() {
        const a = document.getElementById('audio-player');
        if (a) {
            ['timeupdate', 'play', 'pause', 'ended', 'loadedmetadata', 'durationchange', 'seeked']
                .forEach(function (ev) { a.addEventListener(ev, sendThrottled); });
        }
        // 兜底：歌名/封面不是 audio 事件，低频同步（1s）
        setInterval(send, 1000);

        window.LxBridge = {
            command: command,
            state: buildState,
            push: send
        };

        send();
    }

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', init);
    } else {
        init();
    }
})();

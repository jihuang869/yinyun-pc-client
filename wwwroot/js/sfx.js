/**
 * uiSfx —— 音云播放器 UI 交互音效
 *
 * 用途：为播放/暂停、切歌、收藏、加入队列、提示成功失败等操作增加轻量提示音。
 *
 * 音频素材：uisfx (https://github.com/romainsimon/uisfx) v0.4.0
 * 许可：MIT（代码）/ CC0 1.0（音频，免署名），见 sounds/LICENSE-AUDIO.txt
 *
 * 说明：
 * - 音云自带的 js/sound-effects.js 是「均衡器 / 变调 / 混响」，处理的是音乐本身，
 *   与本文件的「交互提示音」是两回事，两者互不干扰。
 * - 本文件不触碰 audio-player 元素，避免与 soundEffects.init() 的
 *   createMediaElementSource 冲突（同一元素只能接入一次）。
 * - 全部使用独立 HTMLAudio 播放，不占用音云的 AudioContext 通道。
 */
(function (global) {
    'use strict';

    // ============================================================
    // 配置
    // ============================================================

    const STORAGE_KEY = 'yinyun.uiSfx.settings';

    /** 素材根路径。/_player/xxx 会映射到 wwwroot/xxx（PC 客户端与 NAS 端一致） */
    const BASE_PATH = '/_player/sounds/';

    /** 可选音色包 */
    const PACKS = [
        { id: 'minimal', label: '简洁', desc: '干爽精准，专业系统感' },
        { id: 'soft', label: '柔和', desc: '圆润温暖，舒缓放松' },
        { id: 'glass', label: '通透', desc: '明亮晶莹，媒体质感' },
        { id: 'studio', label: '工作室', desc: '编辑台手感，克制有力' },
        { id: 'zen', label: '禅意', desc: '纸感木质，安静专注' }
    ];

    const DEFAULTS = {
        enabled: true,
        pack: 'minimal',
        volume: 0.5
    };

    /** 播放器语义 → 素材 cue 文件名（uisfx 的 78 个语义提示） */
    const CUE_MAP = {
        play: 'play',
        pause: 'pause',
        next: 'skip-next',
        prev: 'skip-previous',
        seek: 'seek',
        volume: 'volume-change',
        'favorite-on': 'toggle-on',
        'favorite-off': 'toggle-off',
        'queue-add': 'drop',
        queued: 'queued',
        click: 'select',
        press: 'press',
        success: 'success',
        error: 'error',
        warning: 'warning',
        info: 'info',
        notification: 'notification',
        complete: 'complete',
        loading: 'loading',
        streaming: 'streaming',
        copy: 'copy',
        delete: 'delete',
        open: 'open',
        close: 'close',
        back: 'back'
    };

    /** 需要持续播放的状态音 */
    const LOOP_CUES = new Set(['loading', 'streaming']);

    /** 同一 cue 的最小触发间隔（ms），防止连点造成爆音 */
    const RATE_LIMIT = 70;

    /** 每个 cue 的播放实例数，保证音效可以重叠 */
    const POOL_SIZE = 3;

    // ============================================================
    // 内部状态
    // ============================================================

    let settings = loadSettings();
    let ctx = null;                 // 懒创建的 AudioContext，仅用于激活页面音频权限
    let unlocked = false;
    const pools = new Map();        // "pack/cue" -> HTMLAudioElement[]
    const lastPlayed = new Map();   // "pack/cue" -> timestamp
    const loops = new Map();        // "pack/cue" -> HTMLAudioElement(循环中)

    // ============================================================
    // 设置持久化
    // ============================================================

    function loadSettings() {
        try {
            const raw = localStorage.getItem(STORAGE_KEY);
            if (raw) {
                const obj = JSON.parse(raw);
                const merged = Object.assign({}, DEFAULTS, obj || {});
                if (!PACKS.some(p => p.id === merged.pack)) merged.pack = DEFAULTS.pack;
                merged.volume = Math.max(0, Math.min(1, Number(merged.volume) || 0));
                return merged;
            }
        } catch (e) {
            console.warn('[uiSfx] 读取设置失败，使用默认值', e);
        }
        return Object.assign({}, DEFAULTS);
    }

    function saveSettings() {
        try {
            localStorage.setItem(STORAGE_KEY, JSON.stringify(settings));
        } catch (e) {
            console.warn('[uiSfx] 保存设置失败', e);
        }
    }

    // ============================================================
    // 音频解锁
    // ============================================================

    /**
     * 浏览器自动播放策略：首次用户交互后页面才获得播放权限。
     * 这里在第一次 pointerdown/keydown 时激活，保证「自动切下一首」这类
     * 非手势触发的音效也能正常发声。
     */
    function unlock() {
        if (unlocked) return;
        unlocked = true;
        try {
            if (!ctx) {
                const AC = global.AudioContext || global.webkitAudioContext;
                if (AC) ctx = new AC();
            }
            if (ctx && ctx.state === 'suspended') ctx.resume().catch(() => { });
        } catch (e) { /* 忽略 */ }

        // 预热一个播放实例，触发浏览器对页面的音频许可
        try {
            const warm = new Audio();
            warm.preload = 'auto';
            warm.volume = 0;
            warm.addEventListener('canplaythrough', () => {
                warm.play().catch(() => { });
                setTimeout(() => { try { warm.src = ''; } catch (e) { } }, 50);
            }, { once: true });
            warm.src = BASE_PATH + 'minimal/click.mp3';
        } catch (e) { /* 忽略 */ }
    }

    ['pointerdown', 'keydown', 'touchstart'].forEach(ev => {
        document.addEventListener(ev, unlock, { once: true, passive: true });
    });

    // ============================================================
    // 播放
    // ============================================================

    function resolveCue(name) {
        return CUE_MAP[name] || name;
    }

    function cueUrl(pack, cue) {
        return BASE_PATH + pack + '/' + cue + '.mp3';
    }

    /** 取得（或创建）某 cue 的播放实例池 */
    function getPool(pack, cue) {
        const key = pack + '/' + cue;
        let pool = pools.get(key);
        if (!pool) {
            pool = [];
            for (let i = 0; i < POOL_SIZE; i++) {
                const el = new Audio();
                el.preload = 'auto';
                el.src = cueUrl(pack, cue);
                pool.push(el);
            }
            pools.set(key, pool);
        }
        return pool;
    }

    /** 预加载某个包的全部常用 cue（切换音色包时调用，避免首次播放卡顿） */
    function preload(pack) {
        const list = pack || settings.pack;
        Object.keys(CUE_MAP).forEach(cue => {
            try {
                const el = new Audio();
                el.preload = 'auto';
                el.src = cueUrl(list, cue);
            } catch (e) { /* 忽略 */ }
        });
    }

    /**
     * 播放一个音效
     * @param {string} name 语义名（play/pause/next/...）或直接给 cue 文件名
     * @param {object} [opts] { pack: 指定音色包, force: 忽略限频 }
     * @returns {boolean} 是否真的播放了
     */
    function play(name, opts) {
        if (!settings.enabled) return false;
        const o = opts || {};
        const cue = resolveCue(name);
        const pack = o.pack || settings.pack;
        const key = pack + '/' + cue;

        const now = Date.now();
        const minGap = (o.minInterval != null) ? o.minInterval : RATE_LIMIT;
        if (!o.force && now - (lastPlayed.get(key) || 0) < minGap) return false;
        lastPlayed.set(key, now);

        const isLoop = LOOP_CUES.has(cue);
        try {
            if (isLoop) {
                // 循环音：复用同一个实例，重复触发时从头开始
                let el = loops.get(key);
                if (!el) {
                    el = new Audio();
                    el.preload = 'auto';
                    el.loop = true;
                    el.src = cueUrl(pack, cue);
                    el.volume = settings.volume;
                    loops.set(key, el);
                }
                el.currentTime = 0;
                el.volume = settings.volume;
                const p = el.play();
                if (p && p.catch) p.catch(() => { });
                return true;
            }

            // 普通音效：从池里取一个空闲实例
            const pool = getPool(pack, cue);
            let el = null;
            for (const cand of pool) {
                if (cand.paused || cand.ended) { el = cand; break; }
            }
            if (!el) el = pool[0];
            el.currentTime = 0;
            el.volume = settings.volume;
            const p = el.play();
            if (p && p.catch) p.catch(() => { });
            return true;
        } catch (e) {
            console.warn('[uiSfx] 播放失败:', e);
            return false;
        }
    }

    /** 停止某个循环状态音 */
    function stop(name, opts) {
        const o = opts || {};
        const cue = resolveCue(name);
        const pack = o.pack || settings.pack;
        const key = pack + '/' + cue;
        const el = loops.get(key);
        if (el) {
            try {
                el.pause();
                el.currentTime = 0;
            } catch (e) { /* 忽略 */ }
            loops.delete(key);
        }
    }

    /** 停止所有循环音 */
    function stopAll() {
        loops.forEach(el => {
            try { el.pause(); el.currentTime = 0; } catch (e) { }
        });
        loops.clear();
    }

    // ============================================================
    // 对外设置接口
    // ============================================================

    function setEnabled(on) {
        settings.enabled = !!on;
        if (!settings.enabled) stopAll();
        saveSettings();
        emitChange();
        return settings.enabled;
    }

    function setPack(pack) {
        if (!PACKS.some(p => p.id === pack)) return settings.pack;
        settings.pack = pack;
        stopAll();
        saveSettings();
        preload(pack);
        emitChange();
        return settings.pack;
    }

    function setVolume(v) {
        const vol = Math.max(0, Math.min(1, Number(v) || 0));
        settings.volume = vol;
        saveSettings();
        // 正在播放的实例同步音量
        pools.forEach(pool => pool.forEach(el => { if (!el.paused) el.volume = vol; }));
        loops.forEach(el => { if (!el.paused) el.volume = vol; });
        emitChange();
        return vol;
    }

    function getSettings() {
        return Object.assign({}, settings);
    }

    const listeners = [];
    function onChange(fn) {
        if (typeof fn === 'function') listeners.push(fn);
    }
    function emitChange() {
        listeners.forEach(fn => {
            try { fn(getSettings()); } catch (e) { /* 忽略 */ }
        });
    }

    // ============================================================
    // 导出
    // ============================================================

    global.uiSfx = {
        PACKS: PACKS,
        CUE_MAP: CUE_MAP,
        play: play,
        stop: stop,
        stopAll: stopAll,
        preload: preload,
        unlock: unlock,
        setEnabled: setEnabled,
        setPack: setPack,
        setVolume: setVolume,
        getSettings: getSettings,
        onChange: onChange,
        get packs() { return PACKS; }
    };

    // 首次解锁后预热当前音色包
    ['pointerdown', 'keydown', 'touchstart'].forEach(ev => {
        document.addEventListener(ev, function once() {
            setTimeout(() => preload(settings.pack), 200);
        }, { once: true, passive: true });
    });

    console.log('[uiSfx] 已加载，音色包:', settings.pack, '启用:', settings.enabled);
})(window);

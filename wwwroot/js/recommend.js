/* 每日推荐 v2 — 本地口味画像 + 全网多路召回 + 打分排序 + 反馈闭环 */
(function () {
  'use strict';

  var API_BASE = '/api/v1/player/music';
  var LB_BASE = API_BASE + '/leaderboard';
  var SL_BASE = API_BASE + '/songList';
  var SOURCES = ['wy', 'tx', 'kg', 'kw', 'mg'];
  var LOCAL_LIMIT = 8;   // 混合档里本地熟歌最多几首
  var NET_LIMIT = 22;    // 其余必须来自网络召回

  var TIERS = [
    { id: 'mixed', name: '混合推荐', desc: '按你的口味从全网挑，每天一批新的' },
    { id: 'familiar', name: '最像你的', desc: '你常听和收藏的歌，老歌重听' },
    { id: 'similar', name: '相似延伸', desc: '按高频歌手和相似歌单找新歌' },
    { id: 'explore', name: '新歌探索', desc: '跨平台热门榜，碰点没听过的' }
  ];

  function dateSeed() {
    var d = new Date();
    return d.getFullYear() * 10000 + (d.getMonth() + 1) * 100 + d.getDate();
  }

  var state = {
    profile: null,
    lists: { mixed: [], familiar: [], similar: [], explore: [] },
    active: 'mixed',
    seed: dateSeed(),
    generated: false,
    loading: false,
    lastError: ''
  };

  function authHeaders() {
    var h = { 'Content-Type': 'application/json' };
    try {
      if (typeof window.getUserAuthHeaders === 'function') Object.assign(h, window.getUserAuthHeaders());
    } catch (e) {}
    return h;
  }

  async function fetchJson(url, timeoutMs) {
    var ctl = new AbortController();
    var t = setTimeout(function () { ctl.abort(); }, timeoutMs || 9000);
    try {
      var res = await fetch(url, { headers: authHeaders(), signal: ctl.signal });
      if (!res.ok) throw new Error('HTTP ' + res.status);
      return await res.json();
    } finally {
      clearTimeout(t);
    }
  }

  function esc(s) {
    return String(s == null ? '' : s)
      .replace(/&/g, '&amp;').replace(/"/g, '&quot;')
      .replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/'/g, '&#39;');
  }

  function jsonAttr(song) {
    var o = {};
    Object.keys(song).forEach(function (k) {
      if (k.charAt(0) !== '_') o[k] = song[k];
    });
    return JSON.stringify(o).replace(/"/g, '&quot;');
  }

  function normKey(song) {
    if (!song) return '';
    var n = String(song.name || '').replace(/[\s\u3000]/g, '').toLowerCase();
    var g = String(song.singer || '').replace(/[\s\u3000]/g, '').toLowerCase();
    return song.source + '|' + n + '|' + g;
  }

  // 判断是否听过时忽略音源，避免同名同歌手换个平台又被推荐
  function heardKey(song) {
    if (!song) return '';
    var n = String(song.name || '').replace(/[\s\u3000·.、（）()]/g, '').toLowerCase();
    var g = String(song.singer || '').replace(/[\s\u3000·.、（）()]/g, '').toLowerCase();
    return n + '|' + g;
  }

  function idOf(song, idx) {
    return song.id && song.id !== 'undefined' ? song.id
      : (song.songmid || song.songId || song.hash || song.copyrightId || song.mid || song.mediaMid || ('rec_' + Date.now() + '_' + idx));
  }

  function formatSong(raw, source, idx) {
    var s = Object.assign({}, raw);
    s.source = s.source || source;
    s.id = idOf(s, idx);
    s.name = s.name || '未知歌曲';
    s.singer = s.singer || '未知歌手';
    return s;
  }

  function shuffle(arr, seed) {
    var a = arr.slice();
    var x = (seed * 2654435761) >>> 0;
    function rnd() { x = (x * 1664525 + 1013904223) >>> 0; return x / 4294967296; }
    for (var i = a.length - 1; i > 0; i--) {
      var j = Math.floor(rnd() * (i + 1));
      var tmp = a[i]; a[i] = a[j]; a[j] = tmp;
    }
    return a;
  }

  // 稳定伪随机：同分打散，但同一天结果一致
  function pseudoRandom(seed, str) {
    var h = (seed >>> 0) ^ 2166136261;
    for (var i = 0; i < str.length; i++) h = Math.imul(h ^ str.charCodeAt(i), 16777619);
    return ((h >>> 0) % 1000) / 1000;
  }

  function decayWeight(playedAt) {
    if (!playedAt) return 0.3;
    var days = (Date.now() - playedAt) / 86400000;
    if (days < 0) days = 0;
    return 1 / (1 + days / 7);
  }

  function safeArray(v) { return Array.isArray(v) ? v : []; }

  function loadProfile() {
    var history = [];
    try { history = safeArray(JSON.parse(localStorage.getItem('play_history') || '[]')); } catch (e) {}

    var love = [], defaults = [], userLists = [];
    try {
      var ld = (typeof window.getActiveListData === 'function' && window.getActiveListData()) || window.currentListData || window.myPersonalListData || null;
      if (ld) {
        love = safeArray(ld.loveList);
        defaults = safeArray(ld.defaultList);
        userLists = safeArray(ld.userList);
      }
    } catch (e) {}

    var favArtists = [];
    try { favArtists = safeArray(window.libraryData && window.libraryData.artists); } catch (e) {}

    var fb = { blacklist: {}, liked: {}, songs: {} };
    try { if (window.RecFeedback) fb = window.RecFeedback.signals() || fb; } catch (e) {}

    var singerMap = Object.create(null);
    var sourceCount = Object.create(null);
    var heard = Object.create(null);

    function addSinger(name, source, w) {
      if (!name) return;
      var k = String(name).toLowerCase();
      if (!singerMap[k]) singerMap[k] = { name: String(name), source: source || 'wy', weight: 0 };
      singerMap[k].weight += w;
    }

    history.forEach(function (s, i) {
      var stat = fb.songs[heardKey(s)] || {};
      var w = decayWeight(s.playedAt) * 1.5;
      w += Math.min(3, (stat.ms || 0) / 60000) * 0.4;   // 听过的分钟数
      w += (stat.finishes || 0) * 0.8;                  // 听完是强正反馈
      w -= (stat.skips || 0) * 0.5;                     // 切歌是负反馈
      if (w < 0.1) w = 0.1;
      addSinger(s.singer, s.source, w);
      if (s.source) sourceCount[s.source] = (sourceCount[s.source] || 0) + w;
      heard[heardKey(s)] = 1;
    });
    love.forEach(function (s) {
      addSinger(s.singer, s.source, 3);
      if (s.source) sourceCount[s.source] = (sourceCount[s.source] || 0) + 3;
      heard[heardKey(s)] = 1;
    });
    defaults.forEach(function (s) { addSinger(s.singer, s.source, 0.6); });
    favArtists.forEach(function (a) { addSinger(a.name, a.source, 2.5); });
    userLists.forEach(function (l) {
      safeArray(l.list).forEach(function (s) { addSinger(s.singer, s.source || l.source, 0.8); });
    });
    Object.keys(fb.liked).forEach(function (k) {
      var it = fb.liked[k];
      if (it && typeof it === 'object') addSinger(it.singer, null, 4);
    });

    var singers = Object.keys(singerMap).map(function (k) { return singerMap[k]; });
    singers.sort(function (a, b) { return b.weight - a.weight; });

    var topSource = 'wy', best = -1;
    Object.keys(sourceCount).forEach(function (k) {
      if (sourceCount[k] > best) { best = sourceCount[k]; topSource = k; }
    });

    return {
      history: history, love: love, defaults: defaults,
      singers: singers, heard: heard, topSource: topSource,
      blacklist: fb.blacklist, liked: fb.liked, songs: fb.songs,
      total: history.length + love.length
    };
  }

  function scoreSong(song, profile) {
    var hk = heardKey(song);
    if (profile.blacklist[hk]) return -1000;

    var sname = String(song.singer || '').toLowerCase();
    var score = 0;
    var top = Math.min(12, profile.singers.length);
    for (var i = 0; i < top; i++) {
      var n = String(profile.singers[i].name).toLowerCase();
      if (sname && n && (sname.indexOf(n) >= 0 || n.indexOf(sname) >= 0)) {
        score += profile.singers[i].weight * (1 - i / 14);
        break;
      }
    }
    if (profile.liked[hk]) score += 4;
    var stat = profile.songs[hk];
    if (stat) {
      score += Math.min(4, (stat.ms || 0) / 60000) * 0.3;
      score += (stat.finishes || 0) * 1.2;
      score -= (stat.skips || 0) * 1.5;
      score -= 0.5;                       // 听过的略降权，避免又是老歌
    } else {
      score += 1.5;                       // 没听过的新歌加成
    }
    score += Math.max(0, 3 - (song._rank || 0) * 0.12); // 搜索/榜单名次
    return score;
  }

  // 打分 + 跨音源去重 + 同歌手最多 2 首
  function rankPool(pool, profile, seed) {
    var seen = Object.create(null);
    var scored = [];
    pool.forEach(function (s) {
      if (!s) return;
      var k = heardKey(s);
      if (!k || seen[k]) return;
      seen[k] = 1;
      scored.push(Object.assign({}, s, {
        _score: scoreSong(s, profile) + pseudoRandom(seed, k) * 0.5
      }));
    });
    scored.sort(function (a, b) { return b._score - a._score; });
    var singerCount = Object.create(null);
    var out = [];
    scored.forEach(function (s) {
      if (s._score < -100) return;
      var k = String(s.singer || '').toLowerCase();
      if ((singerCount[k] || 0) >= 2) return;
      singerCount[k] = (singerCount[k] || 0) + 1;
      out.push(s);
    });
    return out;
  }

  function localFamiliar(profile, seed) {
    var pool = [];
    profile.history.forEach(function (s, i) {
      var w = decayWeight(s.playedAt) * 2 + Math.max(0, 1 - i / 50);
      pool.push(Object.assign({}, s, { _w: w }));
    });
    profile.love.forEach(function (s) { pool.push(Object.assign({}, s, { _w: 4 })); });
    profile.defaults.forEach(function (s) { pool.push(Object.assign({}, s, { _w: 0.8 })); });

    var seen = Object.create(null), best = [];
    pool.forEach(function (s) {
      var k = heardKey(s);
      if (!k) return;
      if (!seen[k]) { seen[k] = s; best.push(s); }
      else if (s._w > seen[k]._w) { seen[k]._w = s._w; }
    });
    best.sort(function (a, b) { return b._w - a._w; });
    return best.slice(0, 30).map(function (s, i) { return formatSong(s, s.source, i); });
  }

  async function searchSongs(name, source, page) {
    var url = API_BASE + '/search?name=' + encodeURIComponent(name) +
      '&source=' + encodeURIComponent(source) + '&page=' + (page || 1) + '&type=song';
    var data = await fetchJson(url, 10000);
    if (!Array.isArray(data)) return [];
    return data.map(function (s, i) {
      var f = formatSong(s, source, i);
      f._rank = i;
      return f;
    });
  }

  // 召回一：高频歌手搜索（不再用“前两个字”硬匹配）
  async function networkSimilar(profile, seed) {
    var top = profile.singers.slice(0, 6);
    if (!top.length) return [];
    var tasks = top.map(function (sg, i) {
      var src = sg.source || profile.topSource || 'wy';
      var pg = 1 + ((seed + i) % 2);
      return searchSongs(sg.name, src, pg).then(function (list) {
        var key = String(sg.name).toLowerCase();
        return list.filter(function (s) {
          var sn = String(s.singer || '').toLowerCase();
          return (sn && key && (sn.indexOf(key) >= 0 || key.indexOf(sn) >= 0)) || s._rank < 3;
        }).slice(0, 10);
      }).catch(function () { return []; });
    });
    var results = await Promise.all(tasks);
    var pool = [];
    results.forEach(function (r) { pool = pool.concat(r); });
    return pool;
  }

  async function searchPlaylists(keyword, source) {
    var url = SL_BASE + '/search?source=' + encodeURIComponent(source) +
      '&text=' + encodeURIComponent(keyword) + '&page=1';
    var data = await fetchJson(url, 9000);
    return safeArray(data && data.list).slice(0, 4).map(function (p) {
      return { id: p.id, name: p.name, source: source };
    });
  }

  async function playlistSongs(source, id) {
    var data = await fetchJson(SL_BASE + '/detail?source=' + encodeURIComponent(source) +
      '&id=' + encodeURIComponent(id) + '&page=1', 12000);
    return safeArray(data && data.list).slice(0, 25).map(function (s, i) {
      var f = formatSong(s, source, i);
      f._rank = i;
      return f;
    });
  }

  // 召回二：按高频歌手搜网络歌单，再取歌单里的歌（近似 item-CF）
  async function networkPlaylists(profile, seed) {
    var top = profile.singers.slice(0, 4);
    if (!top.length) return [];
    var groups = await Promise.all(top.map(function (sg) {
      var src = sg.source || profile.topSource || 'wy';
      return searchPlaylists(sg.name, src).catch(function () { return []; });
    }));
    var tasks = [];
    groups.forEach(function (ps) {
      ps.slice(0, 2).forEach(function (p) {
        if (p.id) tasks.push(playlistSongs(p.source, p.id).catch(function () { return []; }));
      });
    });
    var results = await Promise.all(tasks);
    var pool = [];
    results.forEach(function (r) { pool = pool.concat(r); });
    return pool;
  }

  async function boardList(source) {
    var data = await fetchJson(LB_BASE + '/boards?source=' + encodeURIComponent(source), 9000);
    if (Array.isArray(data)) return data;
    return safeArray(data && (data.list || data.boards));
  }

  async function boardSongs(source, bangid, page) {
    var data = await fetchJson(LB_BASE + '/list?source=' + encodeURIComponent(source) +
      '&bangid=' + encodeURIComponent(bangid) + '&page=' + (page || 1), 9000);
    return safeArray(data && (data.list || data.songs)).slice(0, 25).map(function (s, i) {
      var f = formatSong(s, source, i);
      f._rank = i;
      return f;
    });
  }

  // 召回三：多平台热门榜（不再只看一个音源）
  async function networkExplore(profile, seed) {
    var chosen = [0, 1, 2].map(function (i) { return SOURCES[(seed + i) % SOURCES.length]; });
    var pools = await Promise.all(chosen.map(async function (src) {
      var boards = await boardList(src).catch(function () { return []; });
      if (!boards.length) return [];
      var picks = [boards[seed % boards.length]];
      if (boards.length > 1) picks.push(boards[(seed + 1) % boards.length]);
      var lists = await Promise.all(picks.map(function (b) {
        var bid = b.bangid || b.id;
        return bid ? boardSongs(src, bid, 1).catch(function () { return []; }) : [];
      }));
      var out = [];
      lists.forEach(function (l) { out = out.concat(l); });
      return out;
    }));
    var pool = [];
    pools.forEach(function (r) { pool = pool.concat(r); });
    if (pool.length < 15) {
      var alt = await Promise.all(['热歌', '流行'].map(function (kw) {
        return searchSongs(kw, profile.topSource || 'wy', 1).catch(function () { return []; });
      }));
      alt.forEach(function (r) { pool = pool.concat(r); });
    }
    return pool;
  }

  function container() { return document.getElementById('daily-song-list'); }
  function statusEl() { return document.getElementById('daily-status'); }
  function chipsEl() { return document.getElementById('daily-taste-chips'); }

  function setStatus(text) { if (statusEl()) statusEl().innerText = text; }

  function renderChips() {
    var el = chipsEl();
    if (!el) return;
    var top = (state.profile && state.profile.singers || []).slice(0, 6);
    if (!top.length) { el.innerHTML = '<span class="text-[10px] t-text-muted">口味画像积累中，多听几首会更准</span>'; return; }
    el.innerHTML = '<span class="text-[10px] t-text-muted mr-1">你的高频歌手</span>' + top.map(function (s) {
      return '<span class="inline-block px-2 py-0.5 rounded-full text-[10px] bg-emerald-50 dark:bg-emerald-900/30 text-emerald-600 dark:text-emerald-400 mr-1 mb-1">' + esc(s.name) + '</span>';
    }).join('');
  }

  function songRow(song, index) {
    var imgUrl = (typeof window.getImgUrl === 'function' ? window.getImgUrl(song) : (song.img || '/_player/assets/logo.svg'));
    var nameHtml = (typeof window.createMarqueeHtml === 'function') ? window.createMarqueeHtml(song.name) : '<span class="truncate">' + esc(song.name) + '</span>';
    var singerHtml = (typeof window.createMarqueeHtml === 'function') ? window.createMarqueeHtml(song.singer, 'text-[10px] t-text-muted') : '<span class="text-[10px] t-text-muted truncate">' + esc(song.singer) + '</span>';
    var tagHtml = (typeof window.getSourceTag === 'function') ? window.getSourceTag(song.source) : '';
    var qHtml = (typeof window.getQualityTags === 'function') ? window.getQualityTags(song) : '';
    var ja = jsonAttr(song);
    return '' +
      '<div class="grid grid-cols-12 gap-2 md:gap-4 p-3 rounded-xl hover:t-bg-panel group transition-colors cursor-pointer" data-song-id="' + esc(song.id) + '" onclick="playFromView(' + index + ')">' +
        '<div class="col-span-1 text-center font-mono t-text-muted text-xs md:text-sm flex items-center justify-center"><span class="index-num">' + (index + 1) + '</span></div>' +
        '<div class="col-span-2 sm:col-span-1 flex flex-wrap items-center justify-start gap-0.5 opacity-100">' +
          '<button class="p-1 sm:p-1.5 hover:bg-amber-50 rounded-lg text-amber-600 transition-colors" title="下一首播放" onclick="event.stopPropagation(); playNextAdd(' + ja + ')"><i class="fas fa-plus w-3.5 h-3.5"></i></button>' +
          '<button class="p-1 sm:p-1.5 hover:bg-emerald-50 rounded-lg text-emerald-600 transition-colors" title="播放" onclick="event.stopPropagation(); playFromView(' + index + ')"><i class="fas fa-play w-3.5 h-3.5"></i></button>' +
          '<button class="p-1 sm:p-1.5 hover:bg-blue-50 rounded-lg text-blue-600 transition-colors" title="下载" onclick="event.stopPropagation(); downloadSong(' + ja + ')"><i class="fas fa-download w-3.5 h-3.5"></i></button>' +
          '<button class="p-1 hover:bg-rose-50 rounded-lg text-rose-500 transition-colors" title="喜欢（以后多推）" onclick="event.stopPropagation(); window.DailyRecommend.like(' + ja + ')"><i class="fas fa-heart w-3.5 h-3.5"></i></button>' +
          '<button class="p-1 hover:bg-rose-50 rounded-lg text-rose-400 transition-colors" title="不感兴趣（以后少推）" onclick="event.stopPropagation(); window.DailyRecommend.dislike(' + ja + ')"><i class="fas fa-ban w-3.5 h-3.5"></i></button>' +
        '</div>' +
        '<div class="col-span-9 sm:col-span-7 md:col-span-6 lg:col-span-4 flex items-center overflow-hidden pr-2">' +
          '<div class="relative w-10 h-10 md:w-12 md:h-12 mr-3 md:mr-4 flex-shrink-0">' +
            '<img data-src="' + esc(imgUrl) + '" src="/_player/assets/logo.svg" loading="lazy" fetchpriority="low" class="lazy-image w-full h-full rounded-lg object-cover shadow-sm is-placeholder" onerror="this.src=\'/_player/assets/logo.svg\'; this.classList.add(\'is-placeholder\');">' +
          '</div>' +
          '<div class="min-w-0 flex-1 flex flex-col justify-center overflow-hidden">' +
            '<div class="font-bold t-text-main text-sm md:text-base leading-tight truncate">' + nameHtml + '</div>' +
            '<div class="flex items-center gap-1 mt-0.5 overflow-hidden">' + tagHtml + qHtml +
              '<div class="sm:hidden flex-1 min-w-0">' + singerHtml + '</div>' +
            '</div>' +
          '</div>' +
        '</div>' +
        '<div class="hidden sm:flex sm:col-span-3 t-text-muted text-sm items-center overflow-hidden truncate" title="' + esc(song.singer) + '">' + esc(song.singer) + '</div>' +
        '<div class="hidden lg:block lg:col-span-2 t-text-muted text-sm truncate" title="' + esc(song.albumName || '') + '">' + esc(song.albumName || '-') + '</div>' +
        '<div class="hidden md:flex md:col-span-1 t-text-muted text-sm font-mono items-center justify-center">' + esc(song.interval || '--:--') + '</div>' +
      '</div>';
  }

  function render() {
    var list = state.lists[state.active] || [];
    window.viewingPlaylist = list;
    var c = container();
    if (!c) return;
    document.querySelectorAll('#daily-tier-bar button').forEach(function (b) {
      if (b.getAttribute('data-tier') === state.active) {
        b.className = 'px-3 py-1.5 rounded-lg text-xs font-medium bg-emerald-500 text-white shadow-sm transition-colors';
      } else {
        b.className = 'px-3 py-1.5 rounded-lg text-xs t-text-muted hover:t-bg-track transition-colors';
      }
    });
    var desc = (TIERS.filter(function (t) { return t.id === state.active; })[0] || {}).desc || '';
    var head = '' +
      '<div class="flex items-center justify-between mb-2 px-1">' +
        '<span class="text-[11px] t-text-muted">' + esc(desc) + ' · 共 ' + list.length + ' 首</span>' +
        '<button onclick="window.updatePlaylist(window.viewingPlaylist,0,\'daily\',false)" class="text-[11px] px-3 py-1 rounded-lg bg-emerald-500 hover:bg-emerald-600 text-white transition-colors"><i class="fas fa-play mr-1"></i>播放全部</button>' +
      '</div>' +
      '<div class="grid grid-cols-12 gap-2 md:gap-4 px-3 py-2 border-b t-border-main t-bg-panel/80 text-gray-500 text-[10px] md:text-xs font-bold uppercase tracking-wider mb-1">' +
        '<div class="col-span-1 text-center">#</div>' +
        '<div class="col-span-2 sm:col-span-1 text-left">操作</div>' +
        '<div class="col-span-9 sm:col-span-7 md:col-span-6 lg:col-span-4">歌曲</div>' +
        '<div class="hidden sm:block sm:col-span-3">歌手</div>' +
        '<div class="hidden lg:block lg:col-span-2">专辑</div>' +
        '<div class="hidden md:block md:col-span-1 text-center">时长</div>' +
      '</div>';
    if (!list.length) {
      c.innerHTML = head + '<div class="flex flex-col items-center justify-center py-20 t-text-muted"><i class="fas fa-music text-5xl mb-4 opacity-20"></i><p class="text-sm">这一档还没生成出歌曲，点右上角「换一批」试试</p></div>';
      return;
    }
    c.innerHTML = head + list.map(songRow).join('');
    if (typeof window.lazyLoadImages === 'function') window.lazyLoadImages(c);
    if (typeof window.applyMarqueeChecks === 'function') window.applyMarqueeChecks(c);
  }

  async function generate(isRefresh) {
    if (state.loading) return;
    state.loading = true;
    if (isRefresh) state.seed += 1;
    setStatus('正在分析口味并从全网挑歌…');

    var profile = loadProfile();
    state.profile = profile;
    renderChips();

    var familiarRaw = localFamiliar(profile, state.seed).filter(function (s) {
      return !profile.blacklist[heardKey(s)];
    });

    // 三路召回并行；任一路失败不影响其他路
    var results = await Promise.all([
      networkSimilar(profile, state.seed).catch(function () { return []; }),
      networkPlaylists(profile, state.seed).catch(function () { return []; }),
      networkExplore(profile, state.seed).catch(function () { return []; })
    ]);
    var similarRaw = results[0].concat(results[1]);
    var exploreRaw = results[2];
    var allNet = similarRaw.concat(exploreRaw);

    var familiar = rankPool(familiarRaw, profile, state.seed).slice(0, 30);
    var similar = rankPool(similarRaw, profile, state.seed).filter(function (s) {
      return !profile.heard[heardKey(s)];
    }).slice(0, 30);
    var explore = rankPool(exploreRaw, profile, state.seed).slice(0, 30);

    if (!similar.length) {
      similar = rankPool(allNet, profile, state.seed).filter(function (s) {
        return !profile.heard[heardKey(s)];
      }).slice(0, 30);
    }
    if (!explore.length) explore = rankPool(allNet, profile, state.seed).slice(0, 30);

    // 混合档：本地熟歌最多 8 首，其余必须是网络召回的新候选
    var mixed = familiar.slice(0, LOCAL_LIMIT).concat(
      rankPool(allNet, profile, state.seed).slice(0, NET_LIMIT)
    );
    var seenSinger = Object.create(null);
    mixed = mixed.filter(function (s) {
      var k = String(s.singer || '').toLowerCase();
      if ((seenSinger[k] || 0) >= 3) return false;
      seenSinger[k] = (seenSinger[k] || 0) + 1;
      return true;
    }).slice(0, 30);

    if (!mixed.length && !familiar.length && !similar.length && !explore.length) {
      setStatus('暂时没生成出内容，请检查网络或先听几首歌');
      state.loading = false;
      render();
      return;
    }

    state.lists = { mixed: mixed, familiar: familiar, similar: similar, explore: explore };
    state.generated = true;
    state.loading = false;

    var base = profile.total
      ? ('基于你最近 ' + profile.history.length + ' 首播放、' + profile.love.length + ' 首收藏 · 全网 ' + allNet.length + ' 首候选')
      : ('数据较少，先用全网热门填充 · 候选 ' + allNet.length + ' 首');
    setStatus(base + ' · 每天自动换批');
    render();
  }

  function init() {
    if (state.generated) { render(); return; }
    generate(false);
  }

  window.DailyRecommend = {
    init: init,
    generate: generate,
    setTier: function (tier) {
      if (!TIERS.some(function (t) { return t.id === tier; })) return;
      state.active = tier;
      if (state.generated) render();
    },
    refresh: function () { generate(true); },
    dislike: function (song) {
      if (!song) return;
      try { if (window.RecFeedback) window.RecFeedback.dislike(song); } catch (e) {}
      var k = heardKey(song);
      Object.keys(state.lists).forEach(function (t) {
        state.lists[t] = state.lists[t].filter(function (s) { return heardKey(s) !== k; });
      });
      setStatus('已减少类似推荐，下次生成会更准');
      render();
    },
    like: function (song) {
      if (!song) return;
      try { if (window.RecFeedback) window.RecFeedback.like(song); } catch (e) {}
      setStatus('已记住你的偏好');
      render();
    },
    state: state
  };
})();

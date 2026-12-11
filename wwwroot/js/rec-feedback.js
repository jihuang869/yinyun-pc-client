/* 推荐反馈采集：播放时长 / 跳过 / 听完 / 喜欢 / 不感兴趣，全部存本地 localStorage */
(function () {
  'use strict';

  var KEY = 'rec_feedback_v1';

  function read() {
    try {
      var d = JSON.parse(localStorage.getItem(KEY) || '{}');
      if (!d || typeof d !== 'object' || Array.isArray(d)) d = {};
      if (!d.blacklist || typeof d.blacklist !== 'object') d.blacklist = {};
      if (!d.liked || typeof d.liked !== 'object') d.liked = {};
      if (!d.songs || typeof d.songs !== 'object') d.songs = {};
      return d;
    } catch (e) {
      return { blacklist: {}, liked: {}, songs: {} };
    }
  }

  function norm(s) {
    return String(s == null ? '' : s)
      .replace(/[\s\u3000·.、（）()\[\]【】]/g, '')
      .toLowerCase();
  }

  function keyOf(song) {
    if (!song) return '';
    return norm(song.name) + '|' + norm(song.singer);
  }

  var data = read();
  var currentKey = '';
  var lastTime = 0;
  var justFinished = false;
  var lastFlush = 0;

  function write() {
    try { localStorage.setItem(KEY, JSON.stringify(data)); } catch (e) {}
  }

  function entry(key) {
    if (!data.songs[key]) {
      data.songs[key] = { ms: 0, count: 0, skips: 0, finishes: 0, lastAt: 0 };
    }
    return data.songs[key];
  }

  window.RecFeedback = {
    keyOf: keyOf,

    /** 一首歌真正开始播放时调用（由 app.js 的 savePlayHistory 触发） */
    onPlay: function (song) {
      var key = keyOf(song);
      currentKey = key;
      lastTime = 0;
      justFinished = false;
      if (!key) return;
      var e = entry(key);
      e.count = (e.count || 0) + 1;
      e.lastAt = Date.now();
      write();
    },

    /** 播放进度推进时调用；只累计正常前进的增量，拖进度条产生的跳变忽略 */
    onTick: function (current) {
      if (!currentKey) return;
      var t = Number(current) || 0;
      if (lastTime > 0) {
        var delta = t - lastTime;
        if (delta > 0 && delta < 5) {
          var e = entry(currentKey);
          e.ms = (e.ms || 0) + delta * 1000;
        }
      }
      lastTime = t;
      var now = Date.now();
      if (now - lastFlush > 10000) {
        lastFlush = now;
        write();
      }
    },

    /** 用户主动切歌时调用；自然播完紧接着的切歌不算跳过 */
    onSkip: function () {
      if (justFinished) { justFinished = false; return; }
      if (!currentKey) return;
      var e = entry(currentKey);
      e.skips = (e.skips || 0) + 1;
      write();
    },

    /** 歌曲自然播放结束时调用 */
    onFinish: function () {
      justFinished = true;
      if (!currentKey) return;
      var e = entry(currentKey);
      e.finishes = (e.finishes || 0) + 1;
      write();
    },

    dislike: function (song) {
      var key = keyOf(song);
      if (!key) return;
      data.blacklist[key] = Date.now();
      delete data.liked[key];
      write();
    },

    like: function (song) {
      var key = keyOf(song);
      if (!key) return;
      data.liked[key] = { at: Date.now(), name: song.name || '', singer: song.singer || '' };
      delete data.blacklist[key];
      write();
    },

    isDisliked: function (song) { return !!data.blacklist[keyOf(song)]; },
    isLiked: function (song) { return !!data.liked[keyOf(song)]; },

    /** 供 recommend.js 构建画像 */
    signals: function () {
      return { blacklist: data.blacklist, liked: data.liked, songs: data.songs };
    }
  };
})();

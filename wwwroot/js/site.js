(function () {
  'use strict';

  // ------------------------------------------------------------------
  // Tema ve dil
  // ------------------------------------------------------------------
  function store(key, value) {
    try {
      if (value === undefined) return localStorage.getItem(key);
      localStorage.setItem(key, value);
    } catch (e) { return null; }
  }

  // 6 tema: her biri acik ya da koyu bir tabana sahip (data-theme), renkler theme.css'te (data-palette).
  var THEMES = [
    { id: 'dark', base: 'dark', tr: 'Koyu', en: 'Dark' },
    { id: 'light', base: 'light', tr: 'Acik', en: 'Light' },
    { id: 'turuncu', base: 'dark', tr: 'Turuncu', en: 'Orange' },
    { id: 'mor', base: 'dark', tr: 'Mor', en: 'Purple' },
    { id: 'okyanus', base: 'dark', tr: 'Okyanus', en: 'Ocean' },
    { id: 'sakura', base: 'light', tr: 'Sakura', en: 'Sakura' }
  ];
  function findTheme(id) {
    for (var i = 0; i < THEMES.length; i++) if (THEMES[i].id === id) return THEMES[i];
    return THEMES[0];
  }

  function applyTheme(id, persist) {
    var t = findTheme(id);
    var root = document.documentElement;
    root.setAttribute('data-palette', t.id);
    root.setAttribute('data-theme', t.base);
    if (persist !== false) { store('palette', t.id); store('theme', t.base); }
    document.querySelectorAll('[data-palette-option]').forEach(function (b) {
      var on = b.getAttribute('data-palette-option') === t.id;
      b.classList.toggle('active', on);
      b.setAttribute('aria-checked', on ? 'true' : 'false');
    });
  }

  function renderThemePickers() {
    var tr = (document.documentElement.lang || 'tr') !== 'en';
    document.querySelectorAll('[data-theme-picker]').forEach(function (box) {
      if (box.childElementCount) return;
      box.setAttribute('role', 'radiogroup');
      box.setAttribute('aria-label', tr ? 'Tema' : 'Theme');
      THEMES.forEach(function (t) {
        var b = document.createElement('button');
        b.type = 'button';
        b.className = 'theme-swatch';
        b.setAttribute('role', 'radio');
        b.setAttribute('data-palette-option', t.id);
        b.innerHTML = '<span class="theme-swatch-preview"></span><span class="theme-swatch-name"></span><span class="theme-swatch-check" aria-hidden="true">&#10003;</span>';
        b.querySelector('.theme-swatch-name').textContent = tr ? t.tr : t.en;
        b.addEventListener('click', function () { applyTheme(t.id); });
        box.appendChild(b);
      });
    });
  }

  renderThemePickers();
  applyTheme(store('palette') || store('theme') || 'dark');

  // Baska sekmede tema degisirse bu sekme de guncellensin.
  window.addEventListener('storage', function (e) {
    if (e.key === 'palette' && e.newValue) applyTheme(e.newValue, false);
  });

  window.setTheme = function (id) { applyTheme(id); };

  window.setLanguage = function (lang) {
    var url = new URL(window.location.href);
    url.searchParams.set('lang', lang === 'en' ? 'en' : 'tr');
    window.location.href = url.toString();
  };

  // ------------------------------------------------------------------
  // Arka plan muzigi (calma listesi)
  //  - Sarkilar wwwroot/media/music klasorundeki dosyalardir; sira sirayla (ya da karisik) calar.
  //  - Sayfa yenilense ya da baska sayfaya gecilse bile ayni sarkinin ayni saniyesinden devam eder.
  //  - Tarayicilar sesli otomatik oynatmayi engelleyebilir: o durumda ilk tiklamada kaldigi yerden baslar.
  //  - Birden fazla sekme aciksa sadece biri calar.
  // ------------------------------------------------------------------
  // Arama surerken sohbet sayfasindaki cercevede aciksa: muzik ust sayfada calar, burada calmaz.
  if (document.documentElement.classList.contains('embedded')) {
    window.setMusic = function (m) { try { window.top.setMusic(m); } catch (e) { } };
    window.setMusicVolume = function (v) { try { window.top.setMusicVolume(v); } catch (e) { } };
    document.querySelectorAll('[data-music-volume]').forEach(function (s) {
      s.addEventListener('input', function () { window.setMusicVolume(s.value); });
    });
    document.addEventListener('click', function (e) {
      var a = e.target.closest && e.target.closest('a[href]');
      if (!a || e.defaultPrevented || e.button !== 0 || e.metaKey || e.ctrlKey || e.shiftKey) return;
      var u; try { u = new URL(a.href, location.href); } catch (x) { return; }
      // Baska siteler yeni sekmede (cerceve icinde acilmasinlar)
      if (u.origin !== location.origin) { if (!a.target) { a.target = '_blank'; a.rel = 'noopener noreferrer'; } return; }
      if (/^\/Sohbet(\/\d+)?\/?$/i.test(u.pathname)) {
        e.preventDefault();
        try { window.top.WatchlyBrowse.close(u.pathname + u.search); } catch (x) { window.top.location.href = u.href; }
      }
    });
    return;
  }

  var K = { mode: 'musicMode', track: 'musicTrack', time: 'musicTime', vol: 'musicVolume', shuffle: 'musicShuffle' };
  var audio = null;
  var playlist = [];
  var index = 0;
  var restored = false;
  var waitingForGesture = false;
  var channel = null;
  var tabId = Math.random().toString(36).slice(2);
  var lang = (document.documentElement.lang || 'tr') === 'en' ? 'en' : 'tr';
  function T(tr, en) { return lang === 'en' ? en : tr; }

  function volume() {
    var v = parseFloat(store(K.vol));
    if (!isFinite(v)) v = 0.35;
    if (v > 1) v = v / 100;
    return Math.min(1, Math.max(0, v));
  }

  function isOn() { return store(K.mode) === 'on'; }

  function el() {
    if (audio) return audio;
    audio = document.createElement('audio');
    audio.id = 'global-music-player';
    audio.preload = 'auto';
    audio.volume = volume();
    audio.addEventListener('ended', function () { next(1); });
    audio.addEventListener('play', function () {
      updateUi();
      if (channel) channel.postMessage({ type: 'playing', id: tabId });
    });
    audio.addEventListener('pause', updateUi);
    audio.addEventListener('error', function () {
      // dosya acilmadiysa siradakine gec (tek sarki varsa durma)
      if (playlist.length > 1) setTimeout(function () { next(1); }, 800);
    });
    document.body.appendChild(audio);
    return audio;
  }

  function loadPlaylist() {
    if (playlist.length) return Promise.resolve(playlist);
    return fetch('/Muzik/Liste', { credentials: 'same-origin' })
      .then(function (r) { return r.ok ? r.json() : []; })
      .then(function (list) {
        // Tarayicinin calamadigi bicimleri (or. eski Safari'de .ogg) listeden cikar
        var probe = document.createElement('audio');
        var types = { mp3: 'audio/mpeg', ogg: 'audio/ogg; codecs="vorbis"', oga: 'audio/ogg', opus: 'audio/ogg; codecs="opus"', m4a: 'audio/mp4', webm: 'audio/webm' };
        playlist = (Array.isArray(list) ? list : []).filter(function (t) {
          var ext = String(t.url || '').split('?')[0].split('.').pop().toLowerCase();
          return !types[ext] || probe.canPlayType(types[ext]) !== '';
        });
        return playlist;
      })
      .catch(function () { return playlist; });
  }

  function savePosition() {
    // Sadece gercekten calarken kaydet: sayfa yeni acilip daha baslamamisken 0'a yazmasin
    if (!audio || !restored || audio.paused || !(audio.currentTime > 0)) return;
    store(K.time, String(audio.currentTime));
    var t = playlist[index];
    if (t) store(K.track, t.url);
  }

  function setTrack(i, startAt) {
    if (!playlist.length) return;
    index = (i + playlist.length) % playlist.length;
    var a = el();
    restored = false;
    a.src = playlist[index].url;
    store(K.track, playlist[index].url);
    var seek = function () {
      if (startAt > 0 && isFinite(a.duration) && startAt < a.duration - 1) {
        try { a.currentTime = startAt; } catch (e) { }
      }
      restored = true;
    };
    if (a.readyState >= 1) seek(); else a.addEventListener('loadedmetadata', seek, { once: true });
    updateUi();
  }

  function next(step) {
    if (!playlist.length) return;
    var i;
    if (store(K.shuffle) === '1' && playlist.length > 2) {
      do { i = Math.floor(Math.random() * playlist.length); } while (i === index);
    } else {
      i = index + (step || 1);
    }
    store(K.time, '0');
    setTrack(i, 0);
    play();
  }

  function play() {
    var a = el();
    var p = a.play();
    if (p && p.catch) {
      p.then(function () { waitingForGesture = false; updateUi(); })
       .catch(function () { waitingForGesture = true; updateUi(); });
    }
  }

  function start() {
    loadPlaylist().then(function () {
      if (!playlist.length) { updateUi(); return; }
      if (!audio || !audio.src) {
        var saved = store(K.track);
        var i = playlist.findIndex(function (t) { return t.url === saved; });
        var time = parseFloat(store(K.time) || '0');
        setTrack(i >= 0 ? i : 0, i >= 0 && isFinite(time) ? time : 0);
      }
      play();
    });
  }

  function stop() {
    savePosition();
    if (audio) audio.pause();
    waitingForGesture = false;
    updateUi();
  }

  function setMode(mode) {
    store(K.mode, mode === 'on' ? 'on' : 'off');
    if (mode === 'on') start(); else stop();
  }

  function setVolume(value) {
    var v = Number(value);
    if (v > 1) v = v / 100;
    v = Math.min(1, Math.max(0, isFinite(v) ? v : 0.35));
    store(K.vol, String(v));
    if (audio) audio.volume = v;
    document.querySelectorAll('[data-music-volume]').forEach(function (s) {
      if (document.activeElement !== s) s.value = String(Math.round(v * 100));
    });
  }

  // Kucuk oynatici (sol alt)
  var ui = null;
  function buildUi() {
    if (ui) return ui;
    ui = document.createElement('div');
    ui.className = 'music-mini';
    ui.hidden = true;
    ui.innerHTML =
      '<button type="button" data-m="prev" aria-label="Onceki">&#9198;</button>' +
      '<button type="button" data-m="toggle" aria-label="Oynat/Duraklat">&#9654;</button>' +
      '<button type="button" data-m="next" aria-label="Sonraki">&#9197;</button>' +
      '<span class="music-mini-title"></span>' +
      '<button type="button" data-m="shuffle" aria-label="Karisik">&#128256;</button>' +
      '<input type="range" min="0" max="100" step="1" data-music-volume aria-label="Ses" />' +
      '<button type="button" data-m="close" aria-label="Kapat">&#10005;</button>';
    document.body.appendChild(ui);
    ui.addEventListener('click', function (e) {
      var b = e.target.closest('[data-m]');
      if (!b) return;
      var m = b.dataset.m;
      if (m === 'toggle') { if (audio && !audio.paused) { store(K.mode, 'off'); stop(); } else setMode('on'); }
      else if (m === 'next') next(1);
      else if (m === 'prev') { if (audio && audio.currentTime > 5) { audio.currentTime = 0; } else next(-1); }
      else if (m === 'shuffle') { store(K.shuffle, store(K.shuffle) === '1' ? '0' : '1'); updateUi(); }
      else if (m === 'close') { setMode('off'); ui.hidden = true; }
    });
    ui.querySelector('[data-music-volume]').addEventListener('input', function () { setVolume(this.value); });
    return ui;
  }

  function updateUi() {
    var u = buildUi();
    var on = isOn();
    u.hidden = !on || !playlist.length;
    var playing = audio && !audio.paused;
    u.querySelector('[data-m="toggle"]').innerHTML = playing ? '&#10074;&#10074;' : '&#9654;';
    u.querySelector('[data-m="shuffle"]').classList.toggle('active', store(K.shuffle) === '1');
    var t = playlist[index];
    var title = u.querySelector('.music-mini-title');
    title.textContent = waitingForGesture
      ? T('Devam etmek icin sayfaya tikla', 'Click anywhere to resume')
      : (t ? t.title : '');
    title.title = t ? t.title : '';
    u.classList.toggle('waiting', waitingForGesture);
    u.querySelector('[data-music-volume]').value = String(Math.round(volume() * 100));
  }

  window.setMusic = function (mode) { if (mode === 'on' || mode === 'off') setMode(mode); };
  window.setMusicVolume = setVolume;
  window.WatchlyMusic = {
    toggle: function () { if (audio && !audio.paused) { store(K.mode, 'off'); stop(); } else setMode('on'); },
    next: function () { next(1); }
  };

  // Otomatik oynatma engellendiyse ilk etkilesimde devam et
  function onGesture() {
    if (waitingForGesture && isOn()) play();
  }
  document.addEventListener('pointerdown', onGesture, true);
  document.addEventListener('keydown', onGesture, true);

  setInterval(savePosition, 1000);
  window.addEventListener('pagehide', savePosition);
  document.addEventListener('visibilitychange', function () { if (document.hidden) savePosition(); });

  // Ayni anda iki sekme calmasin
  if ('BroadcastChannel' in window) {
    channel = new BroadcastChannel('watchly-music');
    channel.onmessage = function (e) {
      if (e.data && e.data.type === 'playing' && e.data.id !== tabId && audio && !audio.paused) {
        savePosition();
        audio.pause();
      }
    };
  }

  document.querySelectorAll('[data-music-volume]').forEach(function (s) {
    s.value = String(Math.round(volume() * 100));
    s.addEventListener('input', function () { setVolume(s.value); });
  });

  if (isOn()) start(); else updateUi();
})();


/* ---------------- Gelen arama zil sesi (ayarlardan sesi degisir) ---------------- */
(function () {
  'use strict';
  var KEY = 'ringVolume', ac = null, master = null, stopAt = null;
  function vol() {
    var v = 70;
    try { var r = localStorage.getItem(KEY); if (r !== null && r !== '') v = Number(r); } catch (e) { }
    return isFinite(v) ? Math.max(0, Math.min(100, v)) : 70;
  }
  function ctx() {
    if (!ac) {
      try { ac = new (window.AudioContext || window.webkitAudioContext)(); } catch (e) { return null; }
      master = ac.createGain();
      master.connect(ac.destination);
    }
    if (ac.state === 'suspended') ac.resume().catch(function () { });
    master.gain.value = vol() / 100 * BOOST;
    return ac;
  }
  // "Southwinds" - Johnmode, freesound.org/s/818842 (CC0: serbest kullanim)
  var URL_ = '/media/ring/southwinds.mp3?v=1', buffer = null, loading = null, src = null, seq = 0;
  var BOOST = 2.5;   // kayit kisik (tepe 0.23): %100'de patlamadan 0.57'ye cikar
  function load() {
    if (!loading) {
      loading = fetch(URL_).then(function (r) { if (!r.ok) throw new Error('zil ' + r.status); return r.arrayBuffer(); });
      loading.catch(function () { loading = null; });
    }
    return loading;
  }
  function decode() {
    if (buffer) return Promise.resolve(buffer);
    return load().then(function (data) { return ctx().decodeAudioData(data.slice(0)); }).then(function (b) { buffer = b; return b; });
  }
  function stop() {
    seq++;
    if (stopAt) { clearTimeout(stopAt); stopAt = null; }
    if (src) { try { src.stop(); } catch (e) { } src.disconnect(); src = null; }
  }
  function start(maxMs) {
    stop();
    var my = seq, c = ctx();
    if (!c) return;
    stopAt = setTimeout(stop, maxMs || 30000);
    decode().then(function (b) {
      if (my !== seq) return;   // bu arada kapatildi / yeniden baslatildi
      src = c.createBufferSource();
      src.buffer = b; src.loop = true;
      src.connect(master);
      src.start();
    }).catch(function (e) { console.warn('Zil sesi', e); });
  }
  function setVol(v) {
    try { localStorage.setItem(KEY, String(v)); } catch (e) { }
    if (master) master.gain.value = vol() / 100 * BOOST;
    document.querySelectorAll('[data-ring-volume]').forEach(function (x) { if (String(x.value) !== String(v)) x.value = v; });
  }
  window.WatchlyRing = { start: start, stop: stop, test: function () { start(6000); }, volume: vol, setVolume: setVol };
  function bind() {
    document.querySelectorAll('[data-ring-volume]').forEach(function (x) {
      x.value = vol();
      x.addEventListener('input', function () { setVol(this.value); });
      x.addEventListener('change', function () { window.WatchlyRing.test(); });
    });
    // Arama gelebilecek sayfada dosyayi onceden indir: zil gecikmesin
    if (document.getElementById('dcRing')) load().catch(function () { });
    document.querySelectorAll('[data-ring-test]').forEach(function (b) { b.addEventListener('click', function () { window.WatchlyRing.test(); }); });
  }
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', bind); else bind();
})();


/* ---------------- Listelerde arama + siralama (_ListTools.cshtml) ---------------- */
(function () {
  'use strict';
  var KEY = 'listSort';
  // "İ/ı/ş" gibi harfleri sadelestir: "sah" yazinca "Şah" da bulunsun
  function fold(v) {
    return String(v || '').toLocaleLowerCase('tr').replace(/\u0131/g, 'i').normalize('NFD').replace(/[\u0300-\u036f]/g, '');
  }
  var collator = new Intl.Collator('tr', { numeric: true, sensitivity: 'base' });
  function saved() { try { return localStorage.getItem(KEY) || 'new'; } catch (e) { return 'new'; } }
  function setup(tools) {
    var input = tools.querySelector('[data-list-search]'), select = tools.querySelector('[data-list-sort]');
    var empty = tools.querySelector('[data-list-empty]');
    var lists = Array.prototype.map.call(document.querySelectorAll(tools.dataset.listTools), function (box) {
      return {
        box: box,
        items: Array.prototype.map.call(box.querySelectorAll(':scope > [data-name]'), function (n, i) {
          return { n: n, i: i, name: n.dataset.name, key: fold(n.dataset.name) };
        })
      };
    });
    var order = saved();
    select.value = order;
    if (!select.value) { order = select.value = 'new'; }
    function sort() {
      lists.forEach(function (l) {
        // Sunucu zaten en yeniden en eskiye gonderir: ilk sira = en yeni
        l.items.slice().sort(function (a, b) {
          if (order === 'az') return collator.compare(a.name, b.name) || a.i - b.i;
          return order === 'old' ? b.i - a.i : a.i - b.i;
        }).forEach(function (x) { l.box.appendChild(x.n); });
      });
    }
    function filter() {
      var q = fold(input.value.trim()), visible = 0;
      lists.forEach(function (l) {
        l.items.forEach(function (x) {
          var ok = !q || x.key.indexOf(q) >= 0;
          x.n.classList.toggle('list-hidden', !ok);
          if (ok && !l.box.classList.contains('d-none')) visible++;
        });
        if (l.box.hasAttribute('data-only-search')) {
          l.box.hidden = !q;
          document.querySelectorAll('[data-hide-on-search]').forEach(function (h) { h.hidden = !!q; });
        }
      });
      empty.hidden = !q || visible > 0;
    }
    input.addEventListener('input', filter);
    select.addEventListener('change', function () {
      order = select.value;
      try { localStorage.setItem(KEY, order); } catch (e) { }
      document.querySelectorAll('[data-list-sort]').forEach(function (s) {
        if (s !== select && s.value !== order) { s.value = order; s.dispatchEvent(new Event('list-sort')); }
      });
      sort();
    });
    select.addEventListener('list-sort', function () { order = select.value; sort(); });
    document.addEventListener('list-tools:refresh', filter);
    if (order !== 'new') sort();
    filter();
  }
  function init() { document.querySelectorAll('[data-list-tools]').forEach(setup); }
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', init); else init();
})();

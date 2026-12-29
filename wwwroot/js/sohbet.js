/*
 * Watchly Sohbet (Discord benzeri)
 *  - Gercek zamanli mesajlar (SignalR), "yaziyor...", okundu bilgisi, cevrimici durumu
 *  - Fotograf paylasma (yapistir / surukle-birak / dosya sec)
 *  - Sesli + goruntulu arama, ekran paylasimi, aramaya kisi ekleme (WebRTC, uctan uca sifreli)
 *
 * Guvenlik: kullanicidan gelen hicbir metin innerHTML ile basilmaz (hep textContent),
 * linkler sadece http/https ise ve rel="noopener noreferrer nofollow" ile acilir.
 */
(function () {
  'use strict';

  var root = document.getElementById('dc');
  // Arama surerken acilan sayfa cercevesinde sohbet sayfasi acildiysa: ust sayfaya devret
  if (document.documentElement.classList.contains('embedded')) {
    try { window.top.WatchlyBrowse.close(location.pathname + location.search); } catch (e) { }
    return;
  }
  if (!root || !window.signalR) return;
  window.__watchlySohbet = true;

  var LANG = root.dataset.lang === 'en' ? 'en' : 'tr';
  var TOKEN = root.dataset.token;
  function T(tr, en) { return LANG === 'en' ? en : tr; }
  function $(id) { return document.getElementById(id); }

  // ------------------------------------------------------------------
  // Durum
  // ------------------------------------------------------------------
  var S = {
    me: null,
    convs: new Map(),        // id -> sohbet
    friends: [],
    incoming: [],
    outgoing: [],
    calls: {},               // convId -> [katilimcilar]
    active: null,            // acik sohbet id
    messages: new Map(),     // convId -> [mesajlar]
    hasMore: new Map(),
    typing: new Map(),       // convId -> Map(userId -> zaman)
    tab: 'online',
    pendingUpload: null,
    pickMode: null
  };

  var conn = new signalR.HubConnectionBuilder()
    .withUrl('/hubs/sohbet')
    .withAutomaticReconnect([0, 1000, 3000, 5000, 10000, 20000, 30000])
    .configureLogging(signalR.LogLevel.Warning)
    .build();

  // ------------------------------------------------------------------
  // Yardimcilar
  // ------------------------------------------------------------------
  function el(tag, cls, text) {
    var e = document.createElement(tag);
    if (cls) e.className = cls;
    if (text != null) e.textContent = text;
    return e;
  }

  function post(url, data) {
    var body = new URLSearchParams();
    Object.keys(data || {}).forEach(function (k) {
      var v = data[k];
      if (Array.isArray(v)) v.forEach(function (x) { body.append(k, x); });
      else if (v != null) body.append(k, v);
    });
    return fetch(url, {
      method: 'POST', credentials: 'same-origin',
      headers: { 'RequestVerificationToken': TOKEN, 'Content-Type': 'application/x-www-form-urlencoded' },
      body: body.toString()
    }).then(function (r) {
      return r.json().catch(function () { return {}; }).then(function (j) {
        if (!r.ok) throw new Error(j.error || T('Islem basarisiz', 'Request failed'));
        return j;
      });
    });
  }

  function getJson(url) {
    return fetch(url, { credentials: 'same-origin', headers: { 'Accept': 'application/json' } })
      .then(function (r) { if (!r.ok) throw new Error(r.status); return r.json(); });
  }

  var toastTimer = null;
  function toast(msg, ms) {
    var t = $('dcToast');
    t.textContent = msg;
    t.hidden = false;
    clearTimeout(toastTimer);
    toastTimer = setTimeout(function () { t.hidden = true; }, ms || 3500);
  }

  function hubError(e) {
    var m = (e && e.message) || '';
    var i = m.indexOf('HubException: ');
    toast(i >= 0 ? m.slice(i + 14) : (m || T('Bir hata olustu', 'Something went wrong')));
  }

  function avatar(user, cls) {
    var a = el('span', 'dc-avatar' + (cls ? ' ' + cls : ''));
    if (user && user.avatarUrl) {
      var img = el('img');
      img.src = user.avatarUrl;
      img.alt = '';
      img.loading = 'lazy';
      a.appendChild(img);
    } else {
      a.textContent = ((user && user.userName) || '?').charAt(0).toUpperCase();
      a.style.background = colorFor(user ? user.id : 0);
    }
    return a;
  }

  function fillAvatar(target, user) {
    target.textContent = '';
    target.style.background = '';
    var a = avatar(user);
    while (a.firstChild) target.appendChild(a.firstChild);
    target.style.background = a.style.background;
  }

  function colorFor(id) {
    var colors = ['#5865f2', '#3ba55d', '#faa61a', '#ed4245', '#eb459e', '#9b59b6', '#1abc9c', '#e67e22'];
    return colors[Math.abs(id || 0) % colors.length];
  }

  function withStatus(user, online) {
    var wrap = el('span', 'dc-avatar-wrap');
    wrap.appendChild(avatar(user));
    var dot = el('span', 'dc-status ' + (online ? 'on' : 'off'));
    dot.dataset.statusFor = user.id;
    wrap.appendChild(dot);
    return wrap;
  }

  function others(conv) {
    return conv.members.filter(function (m) { return !S.me || m.id !== S.me.id; });
  }

  function convTitle(conv) {
    if (conv.isGroup) {
      if (conv.name) return conv.name;
      var names = others(conv).map(function (m) { return m.userName; });
      return names.length ? names.join(', ') : T('Grup', 'Group');
    }
    var o = others(conv)[0];
    return o ? o.userName : T('Sohbet', 'Chat');
  }

  function userById(id) {
    if (S.me && S.me.id === id) return S.me;
    for (var c of S.convs.values()) {
      for (var m of c.members) if (m.id === id) return m;
    }
    for (var f of S.friends) if (f.id === id) return f;
    return { id: id, userName: '?' };
  }

  function fmtTime(iso) {
    var d = new Date(iso);
    return d.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
  }

  function fmtDay(iso) {
    var d = new Date(iso);
    var today = new Date();
    var y = new Date(); y.setDate(today.getDate() - 1);
    if (d.toDateString() === today.toDateString()) return T('Bugun', 'Today');
    if (d.toDateString() === y.toDateString()) return T('Dun', 'Yesterday');
    return d.toLocaleDateString([], { day: 'numeric', month: 'long', year: 'numeric' });
  }

  // Metni guvenli bicimde paragraf + link olarak ekle
  var URL_RE = /\bhttps?:\/\/[^\s<>"']{2,2000}/gi;
  function renderText(container, text) {
    var last = 0, m;
    URL_RE.lastIndex = 0;
    while ((m = URL_RE.exec(text)) !== null) {
      if (m.index > last) container.appendChild(document.createTextNode(text.slice(last, m.index)));
      var url = m[0].replace(/[.,!?)\]]+$/, '');
      var a = el('a', null, url);
      try {
        var u = new URL(url);
        if (u.protocol === 'http:' || u.protocol === 'https:') {
          a.href = u.href;
          a.target = '_blank';
          a.rel = 'noopener noreferrer nofollow';
        }
      } catch (e) { /* gecersiz link: duz metin kalir */ }
      container.appendChild(a);
      last = m.index + url.length;
      URL_RE.lastIndex = last;
    }
    if (last < text.length) container.appendChild(document.createTextNode(text.slice(last)));
  }

  // ------------------------------------------------------------------
  // Kisa bildirim sesleri (WebAudio). Arama zili: site.js / WatchlyRing
  // ------------------------------------------------------------------
  var audioCtx = null;
  function ctx() {
    if (!audioCtx) {
      try { audioCtx = new (window.AudioContext || window.webkitAudioContext)(); } catch (e) { return null; }
    }
    if (audioCtx.state === 'suspended') audioCtx.resume().catch(function () { });
    return audioCtx;
  }

  function beep(freqs, dur, vol) {
    var c = ctx(); if (!c) return;
    var t = c.currentTime;
    freqs.forEach(function (f, i) {
      var o = c.createOscillator(), g = c.createGain();
      o.type = 'sine'; o.frequency.value = f;
      g.gain.setValueAtTime(0.0001, t + i * dur);
      g.gain.exponentialRampToValueAtTime(vol || 0.08, t + i * dur + 0.02);
      g.gain.exponentialRampToValueAtTime(0.0001, t + (i + 1) * dur);
      o.connect(g).connect(c.destination);
      o.start(t + i * dur); o.stop(t + (i + 1) * dur + 0.02);
    });
  }

  function startRingTone() {
    stopRingTone();
    if (window.WatchlyRing) window.WatchlyRing.start(30000);
  }
  function stopRingTone() {
    if (window.WatchlyRing) window.WatchlyRing.stop();
  }

  // ------------------------------------------------------------------
  // Baslangic verisi
  // ------------------------------------------------------------------
  function loadBootstrap() {
    return getJson('/Sohbet/Api/Baslangic').then(function (d) {
      S.me = d.me;
      S.convs.clear();
      d.conversations.forEach(function (c) { S.convs.set(c.id, c); });
      S.friends = d.friends;
      S.incoming = d.incoming;
      S.outgoing = d.outgoing;
      S.calls = d.calls || {};
      renderMe();
      renderConvList();
      renderFriends();
      updateBadges();
      if (S.active && S.convs.has(S.active)) renderChatHeader();
      if (S.active && !S.convs.has(S.active)) showFriends();
    });
  }

  function refreshConversation(id) {
    return getJson('/Sohbet/Api/Sohbet/' + id).then(function (c) {
      S.convs.set(c.id, c);
      renderConvList();
      if (S.active === c.id) { renderChatHeader(); renderMembers(); }
    }).catch(function () { });
  }

  // ------------------------------------------------------------------
  // Sol liste
  // ------------------------------------------------------------------
  function renderMe() {
    if (!S.me) return;
    fillAvatar($('dcMeAvatar'), S.me);
    $('dcMeName').textContent = S.me.userName;
  }

  function sortedConvs() {
    return Array.from(S.convs.values()).sort(function (a, b) {
      return new Date(b.lastMessageAt) - new Date(a.lastMessageAt);
    });
  }

  function renderConvList() {
    var list = $('dcConvList');
    var filter = ($('dcConvFilter').value || '').trim().toLowerCase();
    list.textContent = '';
    sortedConvs().forEach(function (c) {
      var title = convTitle(c);
      if (filter && title.toLowerCase().indexOf(filter) < 0) return;
      var li = el('li');
      var b = el('button', 'dc-conv' + (S.active === c.id ? ' active' : '') + (c.unread ? ' unread' : ''));
      b.type = 'button';
      b.dataset.id = c.id;
      var o = others(c);
      if (c.isGroup) {
        var g = el('span', 'dc-avatar dc-avatar-group', String(c.members.length));
        b.appendChild(g);
      } else if (o[0]) {
        b.appendChild(withStatus(o[0], o[0].online));
      }
      var meta = el('span', 'dc-conv-meta');
      meta.appendChild(el('span', 'dc-conv-name', title));
      var sub = '';
      if (c.isGroup) sub = c.members.length + ' ' + T('uye', 'members');
      if (c.last) {
        if (c.last.deleted) sub = T('Mesaj silindi', 'Message deleted');
        else if (c.last.attachment && !c.last.body) sub = T('Fotograf', 'Photo');
        else sub = (c.isGroup && c.last.kind === 0 ? userById(c.last.senderId).userName + ': ' : '') + c.last.body;
      }
      meta.appendChild(el('span', 'dc-conv-sub', sub));
      b.appendChild(meta);
      if (S.calls[c.id] && S.calls[c.id].length) b.appendChild(el('span', 'dc-conv-call', '🔊'));
      if (c.unread) b.appendChild(el('span', 'dc-pill', c.unread > 99 ? '99+' : String(c.unread)));
      li.appendChild(b);
      list.appendChild(li);
    });
    if (!list.children.length) {
      list.appendChild(el('li', 'dc-side-empty', S.convs.size ? T('Sonuc yok', 'No results') : T('Henuz sohbet yok. Bir arkadasina mesaj at!', 'No conversations yet. Message a friend!')));
    }
  }

  $('dcConvList').addEventListener('click', function (e) {
    var b = e.target.closest('.dc-conv');
    if (b) openConversation(Number(b.dataset.id));
  });
  $('dcConvFilter').addEventListener('input', renderConvList);
  $('dcFriendsBtn').addEventListener('click', showFriends);

  function updateBadges() {
    var req = S.incoming.length;
    [$('dcReqBadge'), $('dcReqBadge2')].forEach(function (b) {
      b.hidden = !req;
      b.textContent = req;
    });
    var unread = 0;
    S.convs.forEach(function (c) { unread += c.unread || 0; });
    document.title = (unread ? '(' + unread + ') ' : '') + T('Sohbet', 'Chat') + ' - Watchly';
    document.querySelectorAll('[data-badge="chat"]').forEach(function (x) {
      var n = unread + req;
      x.textContent = n > 99 ? '99+' : (n || '');
      x.classList.toggle('show', n > 0);
    });
  }

  // ------------------------------------------------------------------
  // Arkadaslar ekrani
  // ------------------------------------------------------------------
  function showFriends() {
    S.active = null;
    $('dcFriends').hidden = false;
    $('dcChat').hidden = true;
    $('dcFriendsBtn').classList.add('active');
    history.replaceState(null, '', '/Sohbet' + (LANG === 'en' ? '?lang=en' : ''));
    renderConvList();
    renderFriends();
    closeSide();
  }

  document.querySelectorAll('.dc-tab').forEach(function (t) {
    t.addEventListener('click', function () {
      document.querySelectorAll('.dc-tab').forEach(function (x) { x.classList.toggle('active', x === t); });
      S.tab = t.dataset.tab;
      renderFriends();
      if (S.tab === 'add') $('dcUserSearch').focus();
    });
  });

  function personRow(user, online, actions, sub) {
    var li = el('li', 'dc-person');
    li.appendChild(withStatus(user, online));
    var meta = el('span', 'dc-person-meta');
    var name = el('a', 'dc-person-name', user.userName);
    name.href = '/u/' + encodeURIComponent(user.userName) + (LANG === 'en' ? '?lang=en' : '');
    meta.appendChild(name);
    meta.appendChild(el('span', 'dc-person-sub', sub || (online ? T('Cevrimici', 'Online') : T('Cevrimdisi', 'Offline'))));
    li.appendChild(meta);
    var act = el('span', 'dc-person-actions');
    actions.forEach(function (a) {
      var b = el('button', 'dc-round dc-round-sm' + (a.cls ? ' ' + a.cls : ''), a.icon);
      b.type = 'button';
      b.title = a.title;
      b.setAttribute('aria-label', a.title);
      b.addEventListener('click', function (e) { e.stopPropagation(); a.run(b); });
      act.appendChild(b);
    });
    li.appendChild(act);
    return li;
  }

  function messageAction(user) {
    return { icon: '💬', title: T('Mesaj gonder', 'Message'), run: function () { openDm(user.id); } };
  }

  function renderFriends() {
    var ul = $('dcPeople');
    var title = $('dcFriendsTitle');
    var empty = $('dcFriendsEmpty');
    ul.textContent = '';
    $('dcAddBox').hidden = S.tab !== 'add';
    empty.hidden = true;

    if (S.tab === 'add') {
      title.textContent = '';
      runUserSearch();
      return;
    }

    if (S.tab === 'pending') {
      var total = S.incoming.length + S.outgoing.length;
      title.textContent = T('BEKLEYEN', 'PENDING') + ' — ' + total;
      S.incoming.forEach(function (p) {
        ul.appendChild(personRow(p.user, p.user.online, [
          { icon: '✓', title: T('Kabul et', 'Accept'), cls: 'dc-green', run: function () { post('/Sohbet/Api/Arkadas/Kabul', { id: p.id }).then(loadBootstrap).catch(function (e) { toast(e.message); }); } },
          { icon: '✕', title: T('Reddet', 'Decline'), cls: 'dc-danger', run: function () { post('/Sohbet/Api/Arkadas/Sil', { id: p.id }).then(loadBootstrap).catch(function (e) { toast(e.message); }); } }
        ], T('Gelen arkadaslik istegi', 'Incoming friend request')));
      });
      S.outgoing.forEach(function (p) {
        ul.appendChild(personRow(p.user, p.user.online, [
          { icon: '✕', title: T('Istegi geri cek', 'Cancel request'), cls: 'dc-danger', run: function () { post('/Sohbet/Api/Arkadas/Sil', { id: p.id }).then(loadBootstrap).catch(function (e) { toast(e.message); }); } }
        ], T('Giden arkadaslik istegi', 'Outgoing friend request')));
      });
      if (!total) { empty.hidden = false; empty.textContent = T('Bekleyen arkadaslik istegi yok.', 'No pending requests.'); }
      return;
    }

    var list = S.friends.filter(function (f) { return S.tab === 'all' || f.online; });
    title.textContent = (S.tab === 'all' ? T('TUM ARKADASLAR', 'ALL FRIENDS') : T('CEVRIMICI', 'ONLINE')) + ' — ' + list.length;
    list.forEach(function (f) {
      ul.appendChild(personRow(f, f.online, [
        messageAction(f),
        { icon: '📞', title: T('Ara', 'Call'), run: function () { openDm(f.id, true); } },
        { icon: '✕', title: T('Arkadasliktan cikar', 'Remove friend'), cls: 'dc-danger', run: function () {
          if (!confirm(f.userName + ' ' + T('arkadasliktan cikarilsin mi?', 'will be removed. Continue?'))) return;
          post('/Sohbet/Api/Arkadas/Kaldir', { userId: f.id }).then(loadBootstrap).catch(function (e) { toast(e.message); });
        } }
      ]));
    });
    if (!list.length) {
      empty.hidden = false;
      empty.textContent = S.tab === 'all'
        ? T('Henuz arkadasin yok. "Arkadas Ekle" ile birini bul.', 'No friends yet. Use "Add Friend".')
        : T('Su an cevrimici arkadasin yok.', 'No friends online right now.');
    }
  }

  var searchTimer = null, searchCtl = null;
  $('dcUserSearch').addEventListener('input', function () {
    clearTimeout(searchTimer);
    searchTimer = setTimeout(runUserSearch, 250);
  });

  function runUserSearch() {
    var q = $('dcUserSearch').value.trim();
    var ul = $('dcPeople');
    var empty = $('dcFriendsEmpty');
    if (q.length < 2) {
      ul.textContent = '';
      empty.hidden = false;
      empty.textContent = T('En az 2 harf yaz.', 'Type at least 2 letters.');
      return;
    }
    if (searchCtl) searchCtl.abort();
    searchCtl = new AbortController();
    fetch('/Sohbet/Api/Kullanicilar?q=' + encodeURIComponent(q), { credentials: 'same-origin', signal: searchCtl.signal })
      .then(function (r) { return r.ok ? r.json() : []; })
      .then(function (rows) {
        if (S.tab !== 'add') return;
        ul.textContent = '';
        empty.hidden = rows.length > 0;
        empty.textContent = T('Kullanici bulunamadi.', 'No users found.');
        rows.forEach(function (r) {
          var acts = [];
          var sub = '';
          if (r.state === 'friends') { acts.push(messageAction(r.user)); sub = T('Arkadasin', 'Friend'); }
          else if (r.state === 'sent') { sub = T('Istek gonderildi', 'Request sent'); }
          else {
            if (r.state === 'received') sub = T('Sana istek gonderdi', 'Sent you a request');
            acts.push({ icon: '+', title: T('Arkadas ekle', 'Add friend'), cls: 'dc-green', run: function (btn) {
              btn.disabled = true;
              post('/Sohbet/Api/Arkadas/Ekle', { userName: r.user.userName })
                .then(function (res) { toast(res.state === 'friends' ? T('Artik arkadassiniz!', 'You are now friends!') : T('Istek gonderildi', 'Request sent')); loadBootstrap(); runUserSearch(); })
                .catch(function (e) { btn.disabled = false; toast(e.message); });
            } });
          }
          ul.appendChild(personRow(r.user, r.user.online, acts, sub || ' '));
        });
      }).catch(function () { });
  }

  // ------------------------------------------------------------------
  // Sohbet ekrani
  // ------------------------------------------------------------------
  function openDm(userId, startCall) {
    post('/Sohbet/Api/Dm', { userId: userId }).then(function (r) {
      var go = function () { openConversation(r.id); if (startCall) Call.join(r.id, false); };
      if (!S.convs.has(r.id)) refreshConversation(r.id).then(go); else go();
    }).catch(function (e) { toast(e.message); });
  }

  function openConversation(id) {
    if (!S.convs.has(id)) return;
    S.active = id;
    $('dcFriends').hidden = true;
    $('dcChat').hidden = false;
    $('dcFriendsBtn').classList.remove('active');
    history.replaceState(null, '', '/Sohbet/' + id + (LANG === 'en' ? '?lang=en' : ''));
    renderConvList();
    renderChatHeader();
    renderMembers();
    clearUpload();
    $('dcInput').value = '';
    autosize();
    closeSide();
    $('dcMoreMenu').hidden = true;

    var box = $('dcMessages');
    Array.from(box.querySelectorAll('.dc-msg, .dc-day, .dc-sys, .dc-welcome')).forEach(function (x) { x.remove(); });
    if (S.messages.has(id)) {
      renderAllMessages();
      markReadSoon();
    } else {
      loadMessages(id, null).then(markReadSoon);
    }
    Call.renderForActive();
    if (window.matchMedia('(min-width: 900px)').matches) $('dcInput').focus();
  }

  function renderChatHeader() {
    var c = S.convs.get(S.active);
    if (!c) return;
    var o = others(c);
    $('dcChatTitle').textContent = convTitle(c);
    var av = $('dcChatAvatar');
    if (c.isGroup) { av.textContent = String(c.members.length); av.style.background = '#5865f2'; }
    else fillAvatar(av, o[0]);
    $('dcChatSub').textContent = c.isGroup
      ? c.members.length + ' ' + T('uye', 'members')
      : (o[0] && o[0].online ? T('Cevrimici', 'Online') : T('Cevrimdisi', 'Offline'));
    $('dcMembersBtn').hidden = !c.isGroup;
    $('dcMembers').hidden = !c.isGroup || window.matchMedia('(max-width: 1100px)').matches;
    var menu = $('dcMoreMenu');
    menu.querySelector('[data-action="rename"]').hidden = !c.isGroup;
    menu.querySelector('[data-action="leave"]').hidden = !c.isGroup;
    menu.querySelector('[data-action="profile"]').hidden = c.isGroup;
    var locked = !c.isGroup && o[0] && !S.friends.some(function (f) { return f.id === o[0].id; });
    $('dcComposer').hidden = !!locked;
    $('dcLocked').hidden = !locked;
    $('dcInput').placeholder = (c.isGroup ? T('Mesaj gonder: ', 'Message ') : '@') + convTitle(c);
  }

  function renderMembers() {
    var c = S.convs.get(S.active);
    if (!c || !c.isGroup) return;
    $('dcMembersTitle').textContent = T('UYELER', 'MEMBERS') + ' — ' + c.members.length;
    var ul = $('dcMembersList');
    ul.textContent = '';
    c.members.slice().sort(function (a, b) { return (b.online - a.online) || a.userName.localeCompare(b.userName); })
      .forEach(function (m) {
        ul.appendChild(personRow(m, m.online, (S.me && m.id !== S.me.id && S.friends.some(function (f) { return f.id === m.id; })) ? [messageAction(m)] : []));
      });
  }

  $('dcMembersBtn').addEventListener('click', function () { $('dcMembers').hidden = !$('dcMembers').hidden; });

  $('dcMoreBtn').addEventListener('click', function (e) {
    e.stopPropagation();
    $('dcMoreMenu').hidden = !$('dcMoreMenu').hidden;
  });
  document.addEventListener('click', function (e) {
    if (!e.target.closest('#dcMoreMenu')) $('dcMoreMenu').hidden = true;
  });
  $('dcMoreMenu').addEventListener('click', function (e) {
    var b = e.target.closest('button'); if (!b) return;
    var c = S.convs.get(S.active); if (!c) return;
    $('dcMoreMenu').hidden = true;
    if (b.dataset.action === 'rename') {
      var name = prompt(T('Yeni grup adi', 'New group name'), c.name || '');
      if (name == null) return;
      post('/Sohbet/Api/Adlandir', { c: c.id, name: name }).catch(function (er) { toast(er.message); });
    } else if (b.dataset.action === 'leave') {
      if (!confirm(T('Gruptan ayrilmak istedigine emin misin?', 'Leave this group?'))) return;
      post('/Sohbet/Api/Ayril', { c: c.id }).then(function () {
        S.convs.delete(c.id); S.messages.delete(c.id); showFriends();
      }).catch(function (er) { toast(er.message); });
    } else if (b.dataset.action === 'profile') {
      var o = others(c)[0];
      if (o) location.href = '/u/' + encodeURIComponent(o.userName) + (LANG === 'en' ? '?lang=en' : '');
    }
  });

  // ------------------------------------------------------------------
  // Mesajlar
  // ------------------------------------------------------------------
  function loadMessages(c, before) {
    var url = '/Sohbet/Api/Mesajlar?c=' + c + (before ? '&before=' + before : '');
    return getJson(url).then(function (d) {
      var list = S.messages.get(c) || [];
      var ids = new Set(list.map(function (m) { return m.id; }));
      var add = d.messages.filter(function (m) { return !ids.has(m.id); });
      list = before ? add.concat(list) : list.concat(add);
      list.sort(function (a, b) { return a.id - b.id; });
      S.messages.set(c, list);
      S.hasMore.set(c, d.hasMore);
      if (S.active === c) {
        var box = $('dcMessages');
        var prevH = box.scrollHeight, prevTop = box.scrollTop;
        renderAllMessages();
        if (before) box.scrollTop = box.scrollHeight - prevH + prevTop;
      }
    }).catch(function () { toast(T('Mesajlar yuklenemedi', 'Could not load messages')); });
  }

  $('dcOlder').addEventListener('click', function () {
    var list = S.messages.get(S.active) || [];
    if (list.length) loadMessages(S.active, list[0].id);
  });

  function renderAllMessages() {
    var box = $('dcMessages');
    var stick = true;
    Array.from(box.querySelectorAll('.dc-msg, .dc-day, .dc-sys, .dc-welcome')).forEach(function (x) { x.remove(); });
    var list = S.messages.get(S.active) || [];
    $('dcOlder').hidden = !S.hasMore.get(S.active);
    if (!S.hasMore.get(S.active)) {
      var c = S.convs.get(S.active);
      var w = el('div', 'dc-welcome');
      w.appendChild(el('h2', null, convTitle(c)));
      w.appendChild(el('p', null, c && c.isGroup
        ? T('Grubun basi. Herkese merhaba de!', 'The beginning of the group. Say hi!')
        : T('Bu, ozel sohbetinizin baslangici.', 'This is the beginning of your conversation.')));
      box.appendChild(w);
    }
    var prev = null;
    list.forEach(function (m) { box.appendChild(renderMessage(m, prev)); prev = m; });
    markSeen();
    if (stick) box.scrollTop = box.scrollHeight;
  }

  function isGrouped(m, prev) {
    return prev && prev.kind === 0 && m.kind === 0 && prev.senderId === m.senderId &&
      new Date(m.at) - new Date(prev.at) < 7 * 60 * 1000 &&
      new Date(m.at).toDateString() === new Date(prev.at).toDateString();
  }

  function renderMessage(m, prev) {
    var frag = document.createDocumentFragment();
    if (!prev || new Date(prev.at).toDateString() !== new Date(m.at).toDateString()) {
      var day = el('div', 'dc-day');
      day.appendChild(el('span', null, fmtDay(m.at)));
      frag.appendChild(day);
    }

    if (m.kind === 1) {
      var sys = el('div', 'dc-sys');
      sys.dataset.id = m.id;
      sys.appendChild(el('span', 'dc-sys-ico', '→'));
      sys.appendChild(el('span', null, m.body));
      sys.appendChild(el('time', 'dc-time', fmtTime(m.at)));
      frag.appendChild(sys);
      return frag;
    }

    var grouped = isGrouped(m, prev);
    var row = el('div', 'dc-msg' + (grouped ? ' grouped' : '') + (S.me && m.senderId === S.me.id ? ' mine' : ''));
    row.dataset.id = m.id;
    var u = userById(m.senderId);
    if (!grouped) {
      row.appendChild(avatar(u, 'dc-msg-avatar'));
    } else {
      row.appendChild(el('time', 'dc-hover-time', fmtTime(m.at)));
    }
    var content = el('div', 'dc-msg-content');
    if (!grouped) {
      var head = el('div', 'dc-msg-head');
      head.appendChild(el('strong', 'dc-msg-author', u.userName));
      var t = el('time', 'dc-time', fmtDay(m.at) + ' ' + fmtTime(m.at));
      t.dateTime = m.at;
      head.appendChild(t);
      content.appendChild(head);
    }
    var body = el('div', 'dc-msg-body');
    if (m.deleted) {
      body.appendChild(el('em', 'dc-deleted', T('Bu mesaj silindi', 'This message was deleted')));
    } else {
      if (m.body) renderText(body, m.body);
      if (m.editedAt) body.appendChild(el('span', 'dc-edited', ' ' + T('(duzenlendi)', '(edited)')));
    }
    content.appendChild(body);
    if (m.attachment && !m.deleted) {
      var img = el('img', 'dc-img');
      img.src = m.attachment.url;
      img.alt = T('Paylasilan fotograf', 'Shared photo');
      img.loading = 'lazy';
      if (m.attachment.w && m.attachment.h) {
        var scale = Math.min(1, 400 / m.attachment.w, 320 / m.attachment.h);
        img.width = Math.round(m.attachment.w * scale);
        img.height = Math.round(m.attachment.h * scale);
      }
      content.appendChild(img);
    }
    row.appendChild(content);

    if (S.me && m.senderId === S.me.id && !m.deleted) {
      var tools = el('div', 'dc-msg-tools');
      if (m.body || !m.attachment) {
        var eb = el('button', null, '✎'); eb.type = 'button'; eb.title = T('Duzenle', 'Edit'); eb.dataset.edit = m.id;
        tools.appendChild(eb);
      }
      var db = el('button', null, '🗑'); db.type = 'button'; db.title = T('Sil', 'Delete'); db.dataset.del = m.id;
      tools.appendChild(db);
      row.appendChild(tools);
    }
    frag.appendChild(row);
    return frag;
  }

  function appendMessage(m) {
    var list = S.messages.get(m.c);
    if (list) {
      if (list.some(function (x) { return x.id === m.id; })) return false;
      list.push(m);
    }
    if (S.active !== m.c || !list) return true;
    var box = $('dcMessages');
    var near = box.scrollHeight - box.scrollTop - box.clientHeight < 160 || (S.me && m.senderId === S.me.id);
    box.appendChild(renderMessage(m, list[list.length - 2] || null));
    if (near) box.scrollTop = box.scrollHeight;
    markSeen();
    return true;
  }

  function replaceMessage(m) {
    var list = S.messages.get(m.c);
    if (!list) return;
    var i = list.findIndex(function (x) { return x.id === m.id; });
    if (i < 0) return;
    list[i] = m;
    if (S.active === m.c) {
      var box = $('dcMessages');
      var top = box.scrollTop;
      renderAllMessages();
      box.scrollTop = top;
    }
  }

  // "Goruldu": DM'de karsi tarafin okudugu son mesajim
  function markSeen() {
    var box = $('dcMessages');
    box.querySelectorAll('.dc-seen').forEach(function (x) { x.remove(); });
    var c = S.convs.get(S.active);
    if (!c || c.isGroup || !S.me) return;
    var o = others(c)[0]; if (!o) return;
    var readId = (c.reads || {})[o.id] || 0;
    var mine = box.querySelectorAll('.dc-msg.mine');
    var target = null;
    mine.forEach(function (x) { if (Number(x.dataset.id) <= readId) target = x; });
    if (target && target === mine[mine.length - 1]) {
      target.querySelector('.dc-msg-content').appendChild(el('div', 'dc-seen', T('Goruldu', 'Seen')));
    }
  }

  var readTimer = null;
  function markReadSoon() {
    clearTimeout(readTimer);
    readTimer = setTimeout(function () {
      if (document.hidden || !S.active) return;
      var list = S.messages.get(S.active) || [];
      var last = list[list.length - 1];
      var c = S.convs.get(S.active);
      if (!last || !c) return;
      if (c.unread) { c.unread = 0; renderConvList(); updateBadges(); }
      conn.invoke('MarkRead', S.active, last.id).catch(function () { });
    }, 400);
  }
  document.addEventListener('visibilitychange', function () { if (!document.hidden) markReadSoon(); });
  window.addEventListener('focus', markReadSoon);

  // Duzenle / sil
  $('dcMessages').addEventListener('click', function (e) {
    var img = e.target.closest('.dc-img');
    if (img) { $('dcLightboxImg').src = img.src; $('dcLightbox').hidden = false; return; }
    var ed = e.target.closest('[data-edit]');
    if (ed) {
      var id = Number(ed.dataset.edit);
      var m = (S.messages.get(S.active) || []).find(function (x) { return x.id === id; });
      var text = prompt(T('Mesaji duzenle', 'Edit message'), m ? m.body : '');
      if (text == null) return;
      conn.invoke('EditMessage', id, text).catch(hubError);
      return;
    }
    var del = e.target.closest('[data-del]');
    if (del && confirm(T('Mesaj silinsin mi?', 'Delete this message?'))) {
      conn.invoke('DeleteMessage', Number(del.dataset.del)).catch(hubError);
    }
  });
  $('dcLightbox').addEventListener('click', function () { $('dcLightbox').hidden = true; $('dcLightboxImg').removeAttribute('src'); });
  document.addEventListener('keydown', function (e) { if (e.key === 'Escape') { $('dcLightbox').hidden = true; closeModal(); } });

  // ------------------------------------------------------------------
  // Mesaj yazma + fotograf
  // ------------------------------------------------------------------
  var input = $('dcInput');
  function autosize() { input.style.height = 'auto'; input.style.height = Math.min(input.scrollHeight, 220) + 'px'; }
  input.addEventListener('input', function () { autosize(); sendTyping(); });
  input.addEventListener('keydown', function (e) {
    if (e.key === 'Enter' && !e.shiftKey && !e.isComposing) { e.preventDefault(); send(); }
    if (e.key === 'ArrowUp' && !input.value) {
      var mine = (S.messages.get(S.active) || []).filter(function (m) { return S.me && m.senderId === S.me.id && !m.deleted && m.kind === 0; });
      var last = mine[mine.length - 1];
      if (last) {
        e.preventDefault();
        var text = prompt(T('Mesaji duzenle', 'Edit message'), last.body);
        if (text != null) conn.invoke('EditMessage', last.id, text).catch(hubError);
      }
    }
  });
  $('dcComposer').addEventListener('submit', function (e) { e.preventDefault(); send(); });

  var lastTyping = 0;
  function sendTyping() {
    var now = Date.now();
    if (!S.active || now - lastTyping < 3000 || !input.value) return;
    lastTyping = now;
    conn.invoke('Typing', S.active).catch(function () { });
  }

  var sending = false;
  function send() {
    if (sending || !S.active) return;
    var text = input.value.trim();
    var up = S.pendingUpload;
    if (!text && !up) return;
    if (up && !up.id) { toast(T('Fotograf yukleniyor...', 'Uploading photo...')); return; }
    sending = true;
    var c = S.active;
    conn.invoke('SendMessage', c, text, up ? up.id : null).then(function (m) {
      input.value = '';
      autosize();
      clearUpload();
      appendMessage(m);
      var conv = S.convs.get(c);
      if (conv) { conv.last = m; conv.lastMessageAt = m.at; renderConvList(); }
    }).catch(hubError).finally(function () { sending = false; input.focus(); });
  }

  function clearUpload() {
    S.pendingUpload = null;
    var p = $('dcUploadPreview');
    p.hidden = true;
    p.textContent = '';
    $('dcFile').value = '';
  }

  function upload(file) {
    if (!file || !S.active) return;
    if (!/^image\/(jpeg|png|gif|webp)$/.test(file.type)) { toast(T('Sadece JPG, PNG, GIF veya WEBP.', 'Only JPG, PNG, GIF or WEBP.')); return; }
    if (file.size > 8 * 1024 * 1024) { toast(T('Fotograf en fazla 8 MB olabilir.', 'Max 8 MB.')); return; }
    var p = $('dcUploadPreview');
    p.textContent = '';
    p.hidden = false;
    var img = el('img');
    var url = URL.createObjectURL(file);
    img.src = url;
    img.onload = function () { URL.revokeObjectURL(url); };
    p.appendChild(img);
    var status = el('span', 'dc-upload-status', T('Yukleniyor...', 'Uploading...'));
    p.appendChild(status);
    var x = el('button', 'dc-upload-x', '✕'); x.type = 'button'; x.title = T('Kaldir', 'Remove');
    x.addEventListener('click', clearUpload);
    p.appendChild(x);
    var entry = { id: null };
    S.pendingUpload = entry;
    var fd = new FormData();
    fd.append('c', S.active);
    fd.append('file', file);
    fetch('/Sohbet/Api/Yukle', { method: 'POST', credentials: 'same-origin', headers: { 'RequestVerificationToken': TOKEN }, body: fd })
      .then(function (r) { return r.json().then(function (j) { if (!r.ok) throw new Error(j.error || 'Hata'); return j; }); })
      .then(function (j) {
        if (S.pendingUpload !== entry) return;
        entry.id = j.id;
        status.textContent = T('Hazir — Enter ile gonder', 'Ready — press Enter');
        input.focus();
      })
      .catch(function (e) { if (S.pendingUpload === entry) clearUpload(); toast(e.message); });
  }

  $('dcFile').addEventListener('change', function () { upload(this.files && this.files[0]); });
  input.addEventListener('paste', function (e) {
    var items = (e.clipboardData && e.clipboardData.files) || [];
    if (items.length) { e.preventDefault(); upload(items[0]); }
  });
  var chat = $('dcChat');
  chat.addEventListener('dragover', function (e) { if (e.dataTransfer && Array.from(e.dataTransfer.types).indexOf('Files') >= 0) { e.preventDefault(); chat.classList.add('dragging'); } });
  chat.addEventListener('dragleave', function (e) { if (e.target === chat) chat.classList.remove('dragging'); });
  chat.addEventListener('drop', function (e) {
    chat.classList.remove('dragging');
    if (e.dataTransfer && e.dataTransfer.files.length) { e.preventDefault(); upload(e.dataTransfer.files[0]); }
  });

  // "yaziyor..."
  function renderTyping() {
    var box = $('dcTyping');
    var map = S.typing.get(S.active);
    var now = Date.now();
    var names = [];
    if (map) map.forEach(function (t, uid) { if (now - t < 6000) names.push(userById(uid).userName); });
    box.textContent = names.length ? names.join(', ') + ' ' + T('yaziyor...', names.length > 1 ? 'are typing...' : 'is typing...') : '';
  }
  setInterval(renderTyping, 1500);

  // ------------------------------------------------------------------
  // Kisi ekle / yeni grup
  // ------------------------------------------------------------------
  function openPicker(mode) {
    S.pickMode = mode;
    var c = S.convs.get(S.active);
    var exclude = new Set(mode === 'add' && c ? c.members.map(function (m) { return m.id; }) : []);
    $('dcPickTitle').textContent = mode === 'add' ? T('Kisi ekle', 'Add people') : T('Yeni grup olustur', 'Create group');
    $('dcPickSub').textContent = mode === 'add'
      ? (c && !c.isGroup ? T('Ozel sohbete kisi ekleyince yeni bir grup olusur. Arama varsa herkes yeni gruba gecer.', 'Adding someone to a DM creates a new group. An active call moves there.') : T('Arkadaslarini gruba ekle.', 'Add friends to the group.'))
      : T('Arkadaslarini sec (en fazla 9).', 'Pick friends (up to 9).');
    $('dcPickName').hidden = mode !== 'group';
    $('dcPickName').value = '';
    $('dcPickOk').textContent = mode === 'add' ? T('Ekle', 'Add') : T('Grubu olustur', 'Create');
    $('dcPickFilter').value = '';
    var ul = $('dcPickList');
    ul.textContent = '';
    var friends = S.friends.filter(function (f) { return !exclude.has(f.id); });
    if (!friends.length) ul.appendChild(el('li', 'dc-muted', T('Eklenecek arkadas yok.', 'No friends to add.')));
    friends.forEach(function (f) {
      var li = el('li');
      var lab = el('label', 'dc-pick');
      lab.dataset.name = f.userName.toLowerCase();
      lab.appendChild(withStatus(f, f.online));
      lab.appendChild(el('span', 'dc-pick-name', f.userName));
      var cb = el('input'); cb.type = 'checkbox'; cb.value = f.id;
      lab.appendChild(cb);
      li.appendChild(lab);
      ul.appendChild(li);
    });
    $('dcPickModal').hidden = false;
    $('dcPickFilter').focus();
  }

  function closeModal() { $('dcPickModal').hidden = true; }
  $('dcPickModal').addEventListener('click', function (e) { if (e.target === this || e.target.closest('[data-close]')) closeModal(); });
  $('dcPickFilter').addEventListener('input', function () {
    var q = this.value.trim().toLowerCase();
    $('dcPickList').querySelectorAll('.dc-pick').forEach(function (l) { l.parentNode.hidden = q && l.dataset.name.indexOf(q) < 0; });
  });
  $('dcPickOk').addEventListener('click', function () {
    var ids = Array.from($('dcPickList').querySelectorAll('input:checked')).map(function (x) { return x.value; });
    if (!ids.length) { toast(T('Kimseyi secmedin.', 'Select someone.')); return; }
    var btn = this; btn.disabled = true;
    var req = S.pickMode === 'add'
      ? post('/Sohbet/Api/KisiEkle', { c: S.active, userIds: ids })
      : post('/Sohbet/Api/YeniGrup', { userIds: ids, name: $('dcPickName').value });
    req.then(function (r) {
      closeModal();
      return refreshConversation(r.id).then(function () { openConversation(r.id); });
    }).catch(function (e) { toast(e.message); }).finally(function () { btn.disabled = false; });
  });
  $('dcNewGroupBtn').addEventListener('click', function () { openPicker('group'); });
  $('dcAddPeopleBtn').addEventListener('click', function () { openPicker('add'); });
  $('dcStageAdd').addEventListener('click', function () {
    if (Call.conv && S.active !== Call.conv) openConversation(Call.conv);
    openPicker('add');
  });

  // Mobil: sol menu
  function closeSide() { $('dcSide').classList.remove('open'); }
  document.querySelectorAll('[data-open-side]').forEach(function (b) {
    b.addEventListener('click', function () { $('dcSide').classList.toggle('open'); });
  });

  // ==================================================================
  // ARAMA (WebRTC)
  // ==================================================================
  var Call = (function () {
    var self = {
      conv: null,
      iceServers: [],
      mic: null,          // MediaStream (mikrofon)
      cam: null,          // kamera track
      screen: null,       // ekran track
      muted: false,
      deafened: false,
      peers: new Map(),   // userId -> {pc, polite, makingOffer, ignoreOffer, audio, videoTrack, analyser}  (LiveKit'te pc yok)
      participants: [],
      lk: null,           // LiveKit odasi (SFU). null ise tarayicilar dogrudan (mesh) baglanir.
      lkMicPub: null,
      lkVideoPub: null,
      lkScreenAudioPub: null,
      lkVideoChain: Promise.resolve(),
      screenAudio: null   // paylasilan sekme/sistem sesi
    };

    // Ekran paylasimi: 1080p 60 FPS hedef, ag yavaslarsa once cozunurluk duser (FPS korunur)
    var SCREEN_BITRATE = 5000000;
    var SCREEN_FPS = 60;

    // Tarayicinin dahili ses iyilestirmeleri: yanki/gurultu engelleme, otomatik seviye, 48 kHz mono.
    var AUDIO_CONSTRAINTS = {
      echoCancellation: { ideal: true },
      noiseSuppression: { ideal: true },
      autoGainControl: { ideal: true },
      sampleRate: { ideal: 48000 },
      sampleSize: { ideal: 16 },
      channelCount: { ideal: 1 }
    };
    // Opus ayarlari: ~96 kbps konusma kalitesi, paket kaybinda FEC, DTX kapali (sessizlikte kirpma olmasin).
    var OPUS_BITRATE = 96000;
    var OPUS_PARAMS = {
      maxaveragebitrate: OPUS_BITRATE,
      useinbandfec: 1,
      usedtx: 0,
      stereo: 0,
      'sprop-stereo': 0,
      maxplaybackrate: 48000,
      minptime: 10
    };

    // Karsi tarafin SDP'sindeki Opus fmtp satirini guncelle. fmtp "bana bu sekilde gonder" demektir;
    // iki taraf da gelen SDP'yi duzelttigi icin her iki yon de yuksek bit hiziyla gider.
    function tuneOpus(desc) {
      if (!desc || !desc.sdp) return desc;
      var sdp = desc.sdp;
      var m = sdp.match(/a=rtpmap:(\d+) opus\/48000/i);
      if (!m) return desc;
      var pt = m[1];
      var re = new RegExp('a=fmtp:' + pt + ' ([^\\r\\n]*)');
      var params = {};
      var cur = sdp.match(re);
      if (cur) cur[1].split(';').forEach(function (kv) {
        var i = kv.indexOf('='); if (i > 0) params[kv.slice(0, i).trim()] = kv.slice(i + 1).trim();
      });
      Object.keys(OPUS_PARAMS).forEach(function (k) { params[k] = String(OPUS_PARAMS[k]); });
      var line = 'a=fmtp:' + pt + ' ' + Object.keys(params).map(function (k) { return k + '=' + params[k]; }).join(';');
      if (cur) sdp = sdp.replace(re, line);
      else sdp = sdp.replace(new RegExp('(a=rtpmap:' + pt + ' opus/48000[^\\r\\n]*\\r?\\n)', 'i'), '$1' + line + '\r\n');
      return { type: desc.type, sdp: sdp };
    }

    function tuneAudioSender(sender) {
      try {
        var p = sender.getParameters();
        if (!p.encodings || !p.encodings.length) p.encodings = [{}];
        p.encodings[0].maxBitrate = OPUS_BITRATE;
        p.encodings[0].priority = 'high';
        p.encodings[0].networkPriority = 'high';
        sender.setParameters(p).catch(function () { });
      } catch (e) { }
    }

    function currentVideo() { return self.screen || self.cam || null; }

    function peerState(peer) {
      if (!peer) return 'new';
      if (peer.pc) return peer.pc.connectionState;
      return peer.lkConnected ? 'connected' : 'new';
    }

    // ---------------- LiveKit (SFU) ----------------
    function ensureLkPeer(uid) {
      var peer = self.peers.get(uid);
      if (!peer) { peer = { pc: null, audio: null, videoTrack: null, analyser: null, lkConnected: false }; self.peers.set(uid, peer); }
      return peer;
    }

    // Kisi basi ses seviyesi (aramadaki kutuya sag tik)
    function userVol(uid) {
      var v = 100;
      try { var r = localStorage.getItem('callVol:' + uid); if (r !== null && r !== '') v = Number(r); } catch (e) { }
      return isFinite(v) ? Math.max(0, Math.min(200, v)) / 100 : 1;
    }
    // <audio> en fazla %100 calabilir. Ustu icin ses WebAudio kazancindan gecer ve <audio> susturulur
    // (eleman bagli kalir: Chrome uzak sesi ancak o zaman isler). Sinirlayici patlamayi onler.
    function setOutput(a, v) {
      if (!a) return;
      var stream = a.srcObject;
      var b = a._boost;
      if (b && b.stream !== stream) { dropBoost(a); b = null; }
      if (v > 1 && stream) {
        var c = ctx();
        if (c && !c._boostWatch) { c._boostWatch = true; c.addEventListener('statechange', applyAllVol); }
        if (c && c.state === 'running') {
          if (!b) {
            try {
              b = { stream: stream, src: c.createMediaStreamSource(stream), gain: c.createGain(), lim: c.createDynamicsCompressor() };
              b.lim.threshold.value = -3; b.lim.knee.value = 0; b.lim.ratio.value = 20;
              b.lim.attack.value = 0.002; b.lim.release.value = 0.12;
              // Sinirlayicinin otomatik yukseltmesini (~1.22x) geri al: %100'un hemen ustunde ses sicramasin
              b.out = c.createGain(); b.out.gain.value = 0.82;
              b.src.connect(b.gain); b.gain.connect(b.lim); b.lim.connect(b.out); b.out.connect(c.destination);
              a._boost = b;
            } catch (e) { b = null; }
          }
          if (b) { b.gain.gain.value = self.deafened ? 0 : v; a.muted = true; return; }
        }
      }
      dropBoost(a);
      a.volume = Math.min(1, v);
      a.muted = self.deafened;
    }
    function dropBoost(a) {
      var b = a && a._boost; if (!b) return;
      try { b.src.disconnect(); b.gain.disconnect(); b.lim.disconnect(); b.out.disconnect(); } catch (e) { }
      a._boost = null;
    }
    function applyPeerVol(peer, uid) {
      var v = userVol(uid);
      setOutput(peer.audio, v);
      setOutput(peer.screenAudio, v);
    }
    function applyUserVol(uid) { var peer = self.peers.get(uid); if (peer) applyPeerVol(peer, uid); }
    function applyAllVol() { self.peers.forEach(applyPeerVol); }
    function peerUid(peer) {
      var id = null;
      self.peers.forEach(function (p, k) { if (p === peer) id = k; });
      return id;
    }
    var volMenu = null;
    function closeVolMenu() { if (volMenu) { volMenu.remove(); volMenu = null; } }
    function openVolMenu(uid, x, y) {
      closeVolMenu();
      var u = userById(uid);
      volMenu = el('div', 'dc-volmenu');
      var head = el('div', 'dc-volmenu-head');
      head.appendChild(el('strong', null, u.userName));
      var val = el('span', 'dc-volmenu-val');
      head.appendChild(val);
      var range = el('input');
      range.type = 'range'; range.min = '0'; range.max = '200'; range.step = '1';
      range.value = String(Math.round(userVol(uid) * 100));
      range.setAttribute('aria-label', T('Ses seviyesi', 'Volume'));
      var show = function () { val.textContent = range.value === '0' ? T('Sessiz', 'Muted') : '%' + range.value; };
      range.addEventListener('input', function () {
        try { localStorage.setItem('callVol:' + uid, range.value); } catch (e) { }
        applyUserVol(uid); show();
      });
      show();
      volMenu.appendChild(head);
      volMenu.appendChild(el('span', 'dc-volmenu-label', T('Kullanıcı sesi', 'User volume')));
      volMenu.appendChild(range);
      var scale = el('div', 'dc-volmenu-scale');
      ['0', '100', '200'].forEach(function (x) { scale.appendChild(el('span', null, x)); });
      volMenu.appendChild(scale);
      document.body.appendChild(volMenu);
      var r = volMenu.getBoundingClientRect();
      volMenu.style.left = Math.max(8, Math.min(x, window.innerWidth - r.width - 8)) + 'px';
      volMenu.style.top = Math.max(8, Math.min(y, window.innerHeight - r.height - 8)) + 'px';
    }
    document.addEventListener('pointerdown', function (e) { if (volMenu && !volMenu.contains(e.target)) closeVolMenu(); }, true);
    document.addEventListener('keydown', function (e) { if (e.key === 'Escape') closeVolMenu(); });
    window.addEventListener('blur', closeVolMenu);
    function goProfile(uid) {
      var u = userById(uid); if (!u || !u.userName) return;
      var href = '/u/' + encodeURIComponent(u.userName) + (LANG === 'en' ? '?lang=en' : '');
      if (window.WatchlyBrowse) window.WatchlyBrowse.open(href); else location.href = href;
    }

    function onRemoteAudio(peer, track) {
      if (!peer.audio) {
        peer.audio = new Audio();
        peer.audio.autoplay = true;
        peer.audio.playsInline = true;
      }
      peer.audio.srcObject = new MediaStream([track]);
      setOutput(peer.audio, userVol(peerUid(peer)));
      peer.audio.play().catch(function () { });
      peer.analyser = makeAnalyser(peer.audio.srcObject);
    }

    function onRemoteScreenAudio(peer, track) {
      if (!peer.screenAudio) {
        peer.screenAudio = new Audio();
        peer.screenAudio.autoplay = true;
        peer.screenAudio.playsInline = true;
      }
      peer.screenAudio.srcObject = new MediaStream([track]);
      setOutput(peer.screenAudio, userVol(peerUid(peer)));
      peer.screenAudio.play().catch(function () { });
    }

    function lkIdentity(p) { var n = Number(p && p.identity); return isFinite(n) ? n : 0; }

    function connectLiveKit(info) {
      var LK = window.LivekitClient;
      var room = new LK.Room({
        adaptiveStream: false,
        dynacast: true,
        disconnectOnPageLeave: true,
        publishDefaults: {
          dtx: false,
          red: false,
          audioPreset: { maxBitrate: OPUS_BITRATE },
          videoCodec: 'vp8',
          simulcast: true
        }
      });
      self.lk = room;
      var E = LK.RoomEvent;
      room.on(E.ParticipantConnected, function (p) {
        var uid = lkIdentity(p); if (!uid) return;
        ensureLkPeer(uid).lkConnected = true; renderTiles(); renderPanel();
      });
      room.on(E.ParticipantDisconnected, function (p) {
        var uid = lkIdentity(p); if (!uid) return;
        closePeer(uid); renderTiles(); renderPanel();
      });
      room.on(E.TrackSubscribed, function (track, pub, p) {
        var uid = lkIdentity(p); if (!uid) return;
        var peer = ensureLkPeer(uid);
        peer.lkConnected = true;
        var mst = track.mediaStreamTrack;
        if (track.kind === 'audio' && pub.source === LK.Track.Source.ScreenShareAudio) onRemoteScreenAudio(peer, mst);
        else if (track.kind === 'audio') onRemoteAudio(peer, mst);
        else {
          peer.videoTrack = mst;
          mst.onunmute = renderTiles;
          mst.onmute = renderTiles;
        }
        renderTiles();
      });
      room.on(E.TrackUnsubscribed, function (track, pub, p) {
        var peer = self.peers.get(lkIdentity(p)); if (!peer) return;
        if (track.kind === 'audio' && pub.source === LK.Track.Source.ScreenShareAudio) { if (peer.screenAudio) { dropBoost(peer.screenAudio); peer.screenAudio.srcObject = null; } }
        else if (track.kind === 'audio') { if (peer.audio) { dropBoost(peer.audio); peer.audio.srcObject = null; } peer.analyser = null; }
        else if (peer.videoTrack === track.mediaStreamTrack) peer.videoTrack = null;
        renderTiles();
      });
      room.on(E.TrackMuted, renderTiles);
      room.on(E.TrackUnmuted, renderTiles);
      room.on(E.Reconnecting, renderPanel);
      room.on(E.Reconnected, renderPanel);
      var wasConnected = false;
      room.on(E.Disconnected, function () {
        if (self.lk !== room) return;   // biz kapattik
        if (!wasConnected) return;      // hic baglanamadi: connect() hatasi yedege gecer
        self.lk = null;
        if (self.conv) {
          toast(T('Arama baglantisi koptu.', 'Call connection lost.'));
          self.leave(true);
        }
      });

      return room.connect(info.url, info.token, { rtcConfig: { iceServers: self.iceServers } }).then(function () {
        if (self.lk !== room) { room.disconnect(); return null; }   // baglanirken aramadan cikildi
        wasConnected = true;
        room.remoteParticipants.forEach(function (p) { var uid = lkIdentity(p); if (uid) ensureLkPeer(uid).lkConnected = true; });
        var mic = self.mic ? self.mic.getAudioTracks()[0] : null;
        if (!mic) return null;
        return room.localParticipant.publishTrack(mic, {
          source: LK.Track.Source.Microphone,
          name: 'mic',
          dtx: false,
          red: false,
          audioPreset: { maxBitrate: OPUS_BITRATE }
        }).then(function (pub) {
          self.lkMicPub = pub;
          if (self.muted) pub.mute().catch(function () { });
        });
      });
    }

    // Kamera ya da ekran: ayni anda tek goruntu gonderilir (mesh ile ayni davranis)
    function lkUpdateVideo() {
      self.lkVideoChain = self.lkVideoChain.then(function () {
        var room = self.lk; if (!room) return;
        var LK = window.LivekitClient;
        var lp = room.localParticipant;
        var v = currentVideo();
        var old = self.lkVideoPub;
        if (old && old.track && old.track.mediaStreamTrack === v) return;
        self.lkVideoPub = null;
        var step = old && old.track ? lp.unpublishTrack(old.track, false) : Promise.resolve();
        return step.then(function () {
          if (!v || self.lk !== room) return;
          var isScreen = v === self.screen;
          return lp.publishTrack(v, isScreen ? {
            source: LK.Track.Source.ScreenShare,
            // H.264: cogu cihazda donanim hizlandirmali kodlama (60 FPS'te dusuk islemci yuku)
            videoCodec: 'h264',
            simulcast: true,
            screenShareEncoding: { maxBitrate: SCREEN_BITRATE, maxFramerate: SCREEN_FPS, priority: 'high' },
            videoEncoding: { maxBitrate: SCREEN_BITRATE, maxFramerate: SCREEN_FPS, priority: 'high' },
            // Zayif baglantidaki izleyiciler icin 720p kopya
            screenShareSimulcastLayers: [LK.ScreenSharePresets.h720fps15],
            degradationPreference: 'maintain-framerate'
          } : {
            source: LK.Track.Source.Camera,
            simulcast: true,
            videoEncoding: { maxBitrate: 1200000, maxFramerate: 30 }
          }).then(function (pub) { self.lkVideoPub = pub; });
        }).then(function () {
          // Ekran sesi (sekme/sistem sesi) ayri bir ses izi olarak gider
          var a = self.screenAudio;
          var oldA = self.lkScreenAudioPub;
          if (oldA && oldA.track && oldA.track.mediaStreamTrack === a) return;
          self.lkScreenAudioPub = null;
          var stepA = oldA && oldA.track ? lp.unpublishTrack(oldA.track, false) : Promise.resolve();
          return stepA.then(function () {
            if (!a || self.lk !== room) return;
            return lp.publishTrack(a, {
              source: LK.Track.Source.ScreenShareAudio,
              name: 'screen-audio',
              dtx: false,
              red: false,
              audioPreset: { maxBitrate: 128000 }
            }).then(function (pub) { self.lkScreenAudioPub = pub; });
          });
        });
      }).catch(function (e) { console.warn('LiveKit video', e); });
      return self.lkVideoChain;
    }

    function disconnectLiveKit() {
      var room = self.lk;
      self.lk = null;
      self.lkMicPub = null;
      self.lkVideoPub = null;
      self.lkScreenAudioPub = null;
      self.lkVideoChain = Promise.resolve();
      if (room) { try { room.disconnect(); } catch (e) { } }
    }

    function signal(to, obj) {
      conn.invoke('Signal', to, JSON.stringify(obj)).catch(function () { });
    }

    function pushState() {
      if (!self.conv) return;
      conn.invoke('UpdateCallState', self.muted, self.deafened, !!self.cam && !self.screen, !!self.screen).catch(function () { });
    }

    function createPeer(uid, initiator) {
      var pc = new RTCPeerConnection({ iceServers: self.iceServers, bundlePolicy: 'max-bundle' });
      var peer = { pc: pc, polite: S.me.id > uid, makingOffer: false, ignoreOffer: false, audio: null, videoTrack: null, analyser: null, initiator: initiator };
      self.peers.set(uid, peer);

      if (initiator) {
        var at = pc.addTransceiver('audio', { direction: 'sendrecv' });
        var vt = pc.addTransceiver('video', { direction: 'sendrecv' });
        attachLocal(at, vt);
      }

      pc.onicecandidate = function (e) { if (e.candidate) signal(uid, { t: 'ice', d: e.candidate }); };
      pc.onnegotiationneeded = function () {
        peer.makingOffer = true;
        pc.setLocalDescription().then(function () {
          signal(uid, { t: 'desc', d: pc.localDescription });
        }).catch(function () { }).finally(function () { peer.makingOffer = false; });
      };
      pc.ontrack = function (e) {
        var track = e.track;
        if (track.kind === 'audio') {
          if (!peer.audio) {
            peer.audio = new Audio();
            peer.audio.autoplay = true;
            peer.audio.playsInline = true;
          }
          peer.audio.srcObject = new MediaStream([track]);
          setOutput(peer.audio, userVol(peerUid(peer)));
          peer.audio.play().catch(function () { });
          peer.analyser = makeAnalyser(peer.audio.srcObject);
        } else {
          peer.videoTrack = track;
          track.onunmute = renderTiles;
          track.onmute = renderTiles;
          renderTiles();
        }
      };
      pc.onconnectionstatechange = function () {
        if (pc.connectionState === 'failed' && peer.initiator) {
          try { pc.restartIce(); } catch (e) { }
        }
        renderTiles();
      };
      return peer;
    }

    function attachLocal(audioTx, videoTx) {
      var micTrack = self.mic ? self.mic.getAudioTracks()[0] : null;
      if (audioTx) {
        audioTx.direction = 'sendrecv';
        audioTx.sender.replaceTrack(micTrack).catch(function () { });
        tuneAudioSender(audioTx.sender);
      }
      if (videoTx) { videoTx.direction = 'sendrecv'; setVideoOn(videoTx.sender, currentVideo()); }
    }

    function setVideoOn(sender, track) {
      sender.replaceTrack(track).catch(function () { });
      try {
        var p = sender.getParameters();
        if (!p.encodings || !p.encodings.length) p.encodings = [{}];
        var isScreen = track && track === self.screen;
        p.encodings[0].maxBitrate = isScreen ? SCREEN_BITRATE : 900000;
        p.encodings[0].maxFramerate = isScreen ? SCREEN_FPS : 30;
        p.degradationPreference = isScreen ? 'maintain-framerate' : 'balanced';
        sender.setParameters(p).catch(function () { });
      } catch (e) { }
    }

    function transceiversOf(pc) {
      var audio = null, video = null;
      pc.getTransceivers().forEach(function (t) {
        var kind = t.receiver && t.receiver.track ? t.receiver.track.kind : null;
        if (kind === 'audio' && !audio) audio = t;
        if (kind === 'video' && !video) video = t;
      });
      return { audio: audio, video: video };
    }

    function onSignal(from, raw) {
      if (!self.conv || self.lk) return;
      var msg;
      try { msg = JSON.parse(raw); } catch (e) { return; }
      var peer = self.peers.get(from) || createPeer(from, false);
      var pc = peer.pc;
      if (msg.t === 'desc' && msg.d && (msg.d.type === 'offer' || msg.d.type === 'answer')) {
        var collision = msg.d.type === 'offer' && (peer.makingOffer || pc.signalingState !== 'stable');
        peer.ignoreOffer = !peer.polite && collision;
        if (peer.ignoreOffer) return;
        pc.setRemoteDescription(tuneOpus(msg.d)).then(function () {
          if (msg.d.type === 'offer') {
            var tx = transceiversOf(pc);
            attachLocal(tx.audio, tx.video);
            return pc.setLocalDescription().then(function () { signal(from, { t: 'desc', d: pc.localDescription }); });
          }
        }).catch(function () { });
      } else if (msg.t === 'ice' && msg.d) {
        pc.addIceCandidate(msg.d).catch(function () { if (!peer.ignoreOffer) { /* yoksay */ } });
      }
    }

    function closePeer(uid) {
      var p = self.peers.get(uid);
      if (!p) return;
      if (p.pc) { try { p.pc.close(); } catch (e) { } }
      if (p.audio) { dropBoost(p.audio); p.audio.srcObject = null; }
      if (p.screenAudio) { dropBoost(p.screenAudio); p.screenAudio.srcObject = null; }
      self.peers.delete(uid);
    }

    // Konusma gostergesi
    function makeAnalyser(stream) {
      var c = ctx(); if (!c) return null;
      try {
        var src = c.createMediaStreamSource(stream);
        var an = c.createAnalyser();
        an.fftSize = 512;
        src.connect(an);
        return an;
      } catch (e) { return null; }
    }
    var localAnalyser = null;
    var buf = new Uint8Array(512);
    function level(an) {
      if (!an) return 0;
      an.getByteTimeDomainData(buf);
      var sum = 0;
      for (var i = 0; i < buf.length; i++) { var v = (buf[i] - 128) / 128; sum += v * v; }
      return Math.sqrt(sum / buf.length);
    }
    setInterval(function () {
      if (!self.conv) return;
      document.querySelectorAll('.dc-tile').forEach(function (t) {
        var uid = Number(t.dataset.uid);
        var an = S.me && uid === S.me.id ? (self.muted ? null : localAnalyser) : (self.peers.get(uid) || {}).analyser;
        t.classList.toggle('speaking', level(an) > 0.04);
      });
    }, 150);

    self.join = function (convId, withVideo) {
      if (self.conv === convId) return Promise.resolve();
      var before = self.conv ? self.leave(true) : Promise.resolve();
      return before.then(function () {
        return navigator.mediaDevices.getUserMedia({ audio: AUDIO_CONSTRAINTS }).catch(function () {
          toast(T('Mikrofona erisilemedi. Dinleyici olarak katildin.', 'No microphone access. Joined as listener.'));
          return null;
        });
      }).then(function (stream) {
        self.mic = stream;
        if (stream) stream.getAudioTracks().forEach(function (t) { try { t.contentHint = 'speech'; } catch (e) { } });
        self.muted = !stream;
        localAnalyser = stream ? makeAnalyser(stream) : null;
        return conn.invoke('JoinCall', convId);
      }).then(function (res) {
        self.conv = convId;
        self.iceServers = res.iceServers || [];
        self.participants = res.participants || [];
        hideRing();
        if (res.livekit && window.LivekitClient) {
          // Grup aramasi: herkes LiveKit sunucusuna baglanir (SFU)
          return connectLiveKit(res.livekit).catch(function (e) {
            console.warn('LiveKit', e);
            disconnectLiveKit();
            if (self.conv === convId) {
              toast(T('Arama sunucusuna baglanilamadi, dogrudan baglaniliyor.', 'Could not reach call server, connecting directly.'));
              startMesh();
            }
          }).then(function () { return afterJoin(); });
        }
        startMesh();
        return afterJoin();

        function startMesh() {
          // Yeni gelen, odadakilere baglanti teklif eder
          self.participants.forEach(function (p) { if (p.userId !== S.me.id && !self.peers.has(p.userId)) createPeer(p.userId, true); });
        }
      }).then(function () { }).catch(function (e) {
        teardown();
        self.conv = null;
        hubError(e);
      });

      function afterJoin() {
        if (self.conv !== convId) return;
        pushState();
        if (withVideo) self.toggleCam();
        self.renderForActive();
        renderPanel();
        renderConvList();
        beep([520, 780], 0.09, 0.05);
      }
    };

    function teardown() {
      resetTiles();
      self.peers.forEach(function (_, uid) { closePeer(uid); });
      disconnectLiveKit();
      stopLocal();
    }

    function stopLocal() {
      [self.mic].forEach(function (s) { if (s) s.getTracks().forEach(function (t) { t.stop(); }); });
      if (self.cam) self.cam.stop();
      if (self.screen) self.screen.stop();
      if (self.screenAudio) self.screenAudio.stop();
      self.mic = null; self.cam = null; self.screen = null; self.screenAudio = null; localAnalyser = null;
    }

    self.leave = function (silent) {
      if (!self.conv) return Promise.resolve();
      teardown();
      var was = self.conv;
      self.conv = null;
      self.participants = [];
      self.renderForActive();
      renderPanel();
      if (!silent) beep([780, 520], 0.09, 0.05);
      return conn.invoke('LeaveCall').catch(function () { }).then(function () { renderConvList(); return was; });
    };

    self.toggleMute = function () {
      if (!self.mic) { toast(T('Mikrofon yok.', 'No microphone.')); return; }
      self.muted = !self.muted;
      if (!self.muted && self.deafened) self.setDeafen(false);
      self.mic.getAudioTracks().forEach(function (t) { t.enabled = !self.muted; });
      if (self.lkMicPub) (self.muted ? self.lkMicPub.mute() : self.lkMicPub.unmute()).catch(function () { });
      pushState(); renderTiles(); renderPanel();
    };

    self.setDeafen = function (on) {
      self.deafened = on;
      applyAllVol();
      if (on && self.mic && !self.muted) {
        self.muted = true;
        self.mic.getAudioTracks().forEach(function (t) { t.enabled = false; });
        if (self.lkMicPub) self.lkMicPub.mute().catch(function () { });
      }
      pushState(); renderTiles(); renderPanel();
    };
    self.toggleDeafen = function () { self.setDeafen(!self.deafened); };

    function updateVideoSenders() {
      var v = currentVideo();
      if (self.lk) lkUpdateVideo();
      self.peers.forEach(function (p) {
        if (!p.pc) return;
        var tx = transceiversOf(p.pc);
        if (tx.video) setVideoOn(tx.video.sender, v);
      });
      pushState();
      renderTiles();
    }

    self.toggleCam = function () {
      if (!self.conv) return;
      if (self.cam) { self.cam.stop(); self.cam = null; updateVideoSenders(); return; }
      navigator.mediaDevices.getUserMedia({ video: { width: { ideal: 1280 }, height: { ideal: 720 }, frameRate: { ideal: 30 } } })
        .then(function (s) {
          self.cam = s.getVideoTracks()[0];
          self.cam.onended = function () { self.cam = null; updateVideoSenders(); };
          updateVideoSenders();
        }).catch(function () { toast(T('Kameraya erisilemedi.', 'Could not access camera.')); });
    };

    self.toggleScreen = function () {
      if (!self.conv) return;
      if (self.screen) { stopScreen(); return; }
      if (!navigator.mediaDevices.getDisplayMedia) { toast(T('Tarayicin ekran paylasimini desteklemiyor.', 'Screen sharing not supported.')); return; }
      navigator.mediaDevices.getDisplayMedia({
        video: {
          frameRate: { ideal: SCREEN_FPS, max: SCREEN_FPS },
          width: { ideal: 1920, max: 1920 },
          height: { ideal: 1080, max: 1080 }
        },
        // Sekme / sistem sesi (tarayici destekliyorsa). Isleme kapali: muzik/oyun sesi bozulmasin.
        // restrictOwnAudio: aramadakilerin sesi paylasima karisip yanki yapmasin.
        audio: { echoCancellation: false, noiseSuppression: false, autoGainControl: false, restrictOwnAudio: true },
        systemAudio: 'include',
        windowAudio: 'system',
        surfaceSwitching: 'include',
        selfBrowserSurface: 'exclude'
      }).then(function (s) {
        self.screen = s.getVideoTracks()[0];
        self.screenAudio = s.getAudioTracks()[0] || null;
        // 'motion': akici 60 FPS icin (yazilar icin 'detail' daha keskin ama FPS duser)
        try { self.screen.contentHint = 'motion'; } catch (e) { }
        self.screen.onended = stopScreen;
        if (self.screenAudio) self.screenAudio.onended = function () { self.screenAudio = null; updateVideoSenders(); };
        else warnSilentScreen();
        updateVideoSenders();
      }).catch(function () { });
    };

    // Tarayici ses vermediyse (secim penceresindeki ses dugmesi kapali ya da desteklenmiyor) paylasani uyar
    function warnSilentScreen() {
      var chromium = !!(window.chrome || (navigator.userAgentData && navigator.userAgentData.brands));
      toast(chromium
        ? T('Ekran SESSİZ paylaşılıyor. Ses için paylaşımı durdur, yeniden başlat ve seçim penceresinin altındaki ses düğmesini ("Sekme sesini / Sistem sesini de paylaş") aç.',
            'Sharing WITHOUT sound. To add sound, stop, share again and turn on the audio switch ("Also share tab / system audio") at the bottom of the picker.')
        : T('Ekran SESSİZ paylaşılıyor. Bu tarayıcı ekran sesini desteklemiyor; ses için Chrome ya da Edge kullan.',
            'Sharing WITHOUT sound. This browser cannot share screen audio; use Chrome or Edge for sound.'), 12000);
    }

    function stopScreen() {
      if (self.screen) { self.screen.onended = null; self.screen.stop(); }
      if (self.screenAudio) { self.screenAudio.onended = null; self.screenAudio.stop(); }
      self.screen = null;
      self.screenAudio = null;
      updateVideoSenders();
    }

    self.onCallUpdate = function (convId, participants) {
      if (participants && participants.length) S.calls[convId] = participants; else delete S.calls[convId];
      if (self.conv === convId) {
        self.participants = participants || [];
        var ids = new Set(self.participants.map(function (p) { return p.userId; }));
        if (!ids.has(S.me.id)) {
          // Baska sekmeden katildim ya da baglanti dustu
          teardown();
          self.conv = null;
          renderPanel();
        } else {
          self.peers.forEach(function (_, uid) { if (!ids.has(uid)) closePeer(uid); });
        }
      }
      if (!participants || !participants.length) { if (ringConv === convId) hideRing(); }
      renderConvList();
      self.renderForActive();
    };

    function participantState(uid) {
      return self.participants.find(function (p) { return p.userId === uid; }) || {};
    }

    // Karolar her guncellemede bastan cizilmez: video elemanlari korunur (tam ekran bozulmaz, goruntu titremez)
    var tileEls = new Map();   // uid -> {tile, video, avatarBox, avatarKey, label, fsBtn, track}

    function fsElement() { return document.fullscreenElement || document.webkitFullscreenElement || null; }
    function exitFs() {
      if (document.exitFullscreen) return document.exitFullscreen().catch(function () { });
      if (document.webkitExitFullscreen) document.webkitExitFullscreen();
    }
    function toggleFs(tile) {
      if (fsElement()) { exitFs(); return; }
      var req = tile.requestFullscreen || tile.webkitRequestFullscreen;
      if (req) { var r = req.call(tile); if (r && r.catch) r.catch(function () { }); return; }
      // iPhone: yalnizca video elemani tam ekran olabilir
      var v = tile.querySelector('video');
      if (v && v.webkitEnterFullscreen) { try { v.webkitEnterFullscreen(); } catch (e) { } }
    }
    function syncFsButtons() {
      var fs = fsElement();
      tileEls.forEach(function (rec) {
        var on = fs === rec.tile;
        rec.fsBtn.innerHTML = on ? '&#10005; ' + T('Tam ekrandan cik', 'Exit full screen') : '&#9974;';
        rec.fsBtn.title = on ? T('Tam ekrandan cik (Esc)', 'Exit full screen (Esc)') : T('Tam ekran', 'Full screen');
        rec.fsBtn.classList.toggle('dc-tile-fs-exit', on);
      });
    }
    document.addEventListener('fullscreenchange', syncFsButtons);
    document.addEventListener('webkitfullscreenchange', syncFsButtons);

    function makeTile(uid) {
      var tile = el('div', 'dc-tile');
      tile.dataset.uid = uid;
      var video = el('video');
      video.autoplay = true; video.playsInline = true; video.muted = true;
      video.hidden = true;
      var avatarBox = el('div', 'dc-tile-avatar-box');
      var label = el('div', 'dc-tile-label');
      var fsBtn = el('button', 'dc-tile-fs');
      fsBtn.type = 'button';
      fsBtn.addEventListener('click', function (e) { e.stopPropagation(); toggleFs(tile); });
      // Sol tik: paylasilan ekransa tam ekran, degilse profil. Sag tik (kendin haric): ses seviyesi.
      tile.addEventListener('click', function (e) {
        if (e.target.closest('.dc-tile-fs')) return;
        if (fsElement()) return;
        if (tile.classList.contains('screen')) { toggleFs(tile); return; }
        goProfile(uid);
      });
      tile.addEventListener('contextmenu', function (e) {
        if (S.me && uid === S.me.id) return;
        e.preventDefault();
        openVolMenu(uid, e.clientX, e.clientY);
      });
      tile.appendChild(video);
      tile.appendChild(avatarBox);
      tile.appendChild(label);
      tile.appendChild(fsBtn);
      return { tile: tile, video: video, avatarBox: avatarBox, avatarKey: '', label: label, fsBtn: fsBtn, track: null };
    }

    function resetTiles() {
      if (fsElement()) exitFs();
      tileEls.forEach(function (rec) { rec.video.srcObject = null; rec.tile.remove(); });
      tileEls.clear();
    }
    self.resetTiles = resetTiles;

    function renderTiles() {
      var box = $('dcTiles');
      if (!self.conv || S.active !== self.conv) return;
      var list = self.participants.slice();
      box.dataset.count = list.length;
      var seen = new Set();
      var screens = 0;
      list.forEach(function (p, idx) {
        var uid = p.userId;
        seen.add(uid);
        var isMe = S.me && uid === S.me.id;
        var u = userById(uid);
        var rec = tileEls.get(uid);
        if (!rec) { rec = makeTile(uid); tileEls.set(uid, rec); }
        if (box.children[idx] !== rec.tile) box.insertBefore(rec.tile, box.children[idx] || null);

        var track = isMe ? currentVideo() : (self.peers.get(uid) || {}).videoTrack;
        var showVideo = track && (isMe ? true : (p.video || p.screen) && !track.muted);
        var isScreen = !!(p.screen || (isMe && self.screen));
        if (showVideo) {
          if (rec.track !== track) {
            rec.video.srcObject = new MediaStream([track]);
            rec.track = track;
            rec.video.play().catch(function () { });
          }
          rec.video.hidden = false;
          rec.avatarBox.hidden = true;
          rec.video.classList.toggle('mirror', !!(isMe && !self.screen));
        } else {
          if (rec.track) { rec.video.srcObject = null; rec.track = null; }
          rec.video.hidden = true;
          rec.avatarBox.hidden = false;
        }
        rec.tile.classList.toggle('has-video', !!showVideo);
        rec.tile.classList.toggle('screen', !!showVideo && isScreen);
        if (showVideo && isScreen) screens++;

        var avKey = u.userName + '|' + (u.avatarUrl || u.avatar || '');
        if (rec.avatarKey !== avKey) {
          rec.avatarBox.textContent = '';
          rec.avatarBox.appendChild(avatar(u, 'dc-tile-avatar'));
          rec.avatarKey = avKey;
        }

        var label = rec.label;
        label.textContent = '';
        label.appendChild(el('span', null, u.userName + (isMe ? ' (' + T('sen', 'you') + ')' : '')));
        if (p.muted || (isMe && self.muted)) label.appendChild(el('span', 'dc-tile-ico', '🔇'));
        if (p.deafened || (isMe && self.deafened)) label.appendChild(el('span', 'dc-tile-ico', '🔕'));
        if (p.screen) label.appendChild(el('span', 'dc-tile-live', T('CANLI', 'LIVE')));
        if (isMe && self.screen && !self.screenAudio) label.appendChild(el('span', 'dc-tile-ico', T('🔇 ekran sesi yok', '🔇 no screen sound')));
        if (!isMe) {
          var st = peerState(self.peers.get(uid));
          if (st !== 'connected') label.appendChild(el('span', 'dc-tile-ico', st === 'failed' ? '⚠' : '…'));
        }
      });
      tileEls.forEach(function (rec, uid) {
        if (!seen.has(uid)) {
          if (fsElement() === rec.tile) exitFs();
          rec.video.srcObject = null;
          rec.tile.remove();
          tileEls.delete(uid);
        }
      });
      // Ekran paylasimi varsa buyuk gosterilir, digerleri altta kucuk serit olur
      box.classList.toggle('has-screen', screens > 0 && list.length > 1);
      box.style.setProperty('--others', String(Math.max(1, list.length - screens)));
      syncFsButtons();
      $('dcMute').classList.toggle('off', self.muted);
      $('dcDeafen').classList.toggle('off', self.deafened);
      $('dcCam').classList.toggle('on', !!self.cam);
      $('dcScreen').classList.toggle('on', !!self.screen);
      if (window.WatchlyBrowseRender) window.WatchlyBrowseRender();
    }
    self.renderTiles = renderTiles;

    // Gezinirken kucuk onizleme: once paylasilan ekran, yoksa bir kamera
    self.featured = function () {
      var best = null;
      self.participants.forEach(function (p) {
        if (S.me && p.userId === S.me.id) return;
        var peer = self.peers.get(p.userId);
        var t = peer && peer.videoTrack;
        if (!t || t.readyState === 'ended' || !(p.video || p.screen)) return;
        if (!best || (p.screen && !best.screen)) best = { track: t, screen: !!p.screen, userId: p.userId };
      });
      return best;
    };

    self.renderForActive = function () {
      var inThis = self.conv && S.active === self.conv;
      $('dcStage').hidden = !inThis;
      var others_ = S.active ? (S.calls[S.active] || []) : [];
      var banner = $('dcJoinBanner');
      banner.hidden = inThis || !S.active || !others_.length;
      if (!banner.hidden) {
        $('dcJoinText').textContent = others_.map(function (p) { return userById(p.userId).userName; }).join(', ') + ' ' + T('aramada', 'in call');
      }
      if (inThis) renderTiles();
    };

    function renderPanel() {
      var panel = $('dcVoicePanel');
      panel.hidden = !self.conv;
      if (self.conv) {
        var c = S.convs.get(self.conv);
        $('dcVoiceWhere').textContent = c ? convTitle(c) : '';
        var connected = Array.from(self.peers.values()).some(function (p) { return peerState(p) === 'connected'; });
        if (self.lk && self.lk.state === 'reconnecting') connected = false;
        $('dcVoiceStatus').textContent = self.participants.length <= 1 ? T('Bekleniyor...', 'Waiting...') : (connected ? T('Ses baglandi', 'Voice connected') : T('Baglaniyor...', 'Connecting...'));
      }
      $('dcMeMute').classList.toggle('off', self.muted && !!self.conv);
      $('dcMeDeafen').classList.toggle('off', self.deafened);
    }
    setInterval(function () { if (self.conv) renderPanel(); }, 2000);

    window.addEventListener('beforeunload', function (e) {
      if (self.conv) { e.preventDefault(); e.returnValue = ''; }
    });

    $('dcVoiceWhere').addEventListener('click', function (e) { e.preventDefault(); if (self.conv) openConversation(self.conv); });
    conn.on('signal', onSignal);
    return self;
  })();

  $('dcCallBtn').addEventListener('click', function () { if (S.active) Call.join(S.active, false); });
  $('dcVideoBtn').addEventListener('click', function () { if (S.active) Call.join(S.active, true); });
  $('dcJoinBtn').addEventListener('click', function () { if (S.active) Call.join(S.active, false); });
  $('dcHangup').addEventListener('click', function () { Call.leave(); });
  $('dcPanelHangup').addEventListener('click', function () { Call.leave(); });
  $('dcMute').addEventListener('click', function () { Call.toggleMute(); });
  $('dcMeMute').addEventListener('click', function () { Call.toggleMute(); });
  $('dcDeafen').addEventListener('click', function () { Call.toggleDeafen(); });
  $('dcMeDeafen').addEventListener('click', function () { Call.toggleDeafen(); });
  $('dcCam').addEventListener('click', function () { Call.toggleCam(); });
  $('dcScreen').addEventListener('click', function () { Call.toggleScreen(); });

  // Arama penceresi boyutu: surukle-birak ya da kucult/buyut (tercih hatirlanir)
  (function () {
    var stage = $('dcStage'), handle = $('dcStageResize'), sizeBtn = $('dcStageSize');
    function get(k) { try { return localStorage.getItem(k); } catch (e) { return null; } }
    function set(k, v) { try { localStorage.setItem(k, v); } catch (e) { } }
    function applyCompact(on) {
      stage.classList.toggle('compact', on);
      sizeBtn.innerHTML = on ? '&#8862;' : '&#8863;';
      sizeBtn.title = on ? T('Arama penceresini buyut', 'Expand call view') : T('Arama penceresini kucult', 'Shrink call view');
      sizeBtn.setAttribute('aria-label', sizeBtn.title);
    }
    var h = parseInt(get('callStageH'), 10);
    if (h >= 150) stage.style.setProperty('--stage-h', h + 'px');
    applyCompact(get('callStageCompact') === '1');
    sizeBtn.addEventListener('click', function () {
      var on = !stage.classList.contains('compact');
      applyCompact(on);
      set('callStageCompact', on ? '1' : '0');
    });
    handle.addEventListener('pointerdown', function (e) {
      e.preventDefault();
      var startY = e.clientY, startH = stage.getBoundingClientRect().height;
      var maxH = stage.parentElement.getBoundingClientRect().height * 0.78;
      stage.classList.add('resizing');
      handle.setPointerCapture(e.pointerId);
      function move(ev) {
        var nh = Math.max(150, Math.min(maxH, startH + ev.clientY - startY));
        stage.style.setProperty('--stage-h', Math.round(nh) + 'px');
      }
      function up() {
        stage.classList.remove('resizing');
        handle.removeEventListener('pointermove', move);
        handle.removeEventListener('pointerup', up);
        handle.removeEventListener('pointercancel', up);
        set('callStageH', String(Math.round(stage.getBoundingClientRect().height)));
      }
      handle.addEventListener('pointermove', move);
      handle.addEventListener('pointerup', up);
      handle.addEventListener('pointercancel', up);
    });
    handle.addEventListener('dblclick', function () { stage.style.removeProperty('--stage-h'); set('callStageH', ''); });
  })();

  // ------------------------------------------------------------------
  // Arama surerken siteyi gezme: sayfalar sohbetin ustunde bir cercevede acilir,
  // arama (ses/goruntu) bu sayfada calismaya devam eder. Kosede kucuk arama kutusu durur.
  // ------------------------------------------------------------------
  var Browse = (function () {
    var wrap = null, frame = null, mini = null, miniVideo = null, miniTrack = null;
    var CHAT_RE = /^\/Sohbet(\/\d+)?\/?$/i;

    function toUrl(href) {
      try { var u = new URL(href, location.href); return u.origin === location.origin ? u : null; } catch (e) { return null; }
    }
    function isOpen() { return !!wrap && !wrap.hidden; }
    function chatPath() { return '/Sohbet' + (S.active ? '/' + S.active : '') + (LANG === 'en' ? '?lang=en' : ''); }

    function layout() {
      if (!wrap) return;
      var nav = document.querySelector('body > header .navbar');
      wrap.style.top = (nav ? Math.max(0, nav.getBoundingClientRect().bottom) : 0) + 'px';
    }

    function btn(cls, html, title, fn) {
      var b = el('button', 'dc-float-btn ' + cls);
      b.type = 'button'; b.innerHTML = html; b.title = title; b.setAttribute('aria-label', title);
      b.addEventListener('click', fn);
      return b;
    }

    function build() {
      if (wrap) return;
      wrap = el('div', 'dc-browse');
      wrap.hidden = true;
      frame = el('iframe', 'dc-browse-frame');
      frame.title = T('Sayfa', 'Page');
      frame.addEventListener('load', onFrameLoad);
      wrap.appendChild(frame);
      document.body.appendChild(wrap);

      mini = el('div', 'dc-float');
      mini.hidden = true;
      miniVideo = el('video', 'dc-float-video');
      miniVideo.muted = true; miniVideo.autoplay = true; miniVideo.playsInline = true; miniVideo.hidden = true;
      miniVideo.title = T('Sohbete don', 'Back to chat');
      miniVideo.addEventListener('click', function () { backToCall(); });
      var info = el('div', 'dc-float-info');
      info.appendChild(el('span', 'dc-float-status'));
      info.appendChild(el('strong', 'dc-float-title'));
      var btns = el('div', 'dc-float-btns');
      btns.appendChild(btn('dc-f-mute', '&#127908;', T('Mikrofon', 'Microphone'), function () { Call.toggleMute(); render(); }));
      btns.appendChild(btn('dc-f-deaf', '&#127911;', T('Sesi kapat', 'Deafen'), function () { Call.toggleDeafen(); render(); }));
      btns.appendChild(btn('dc-f-screen', '&#128421;', T('Ekran paylas', 'Share screen'), function () { Call.toggleScreen(); setTimeout(render, 300); }));
      btns.appendChild(btn('dc-f-hang dc-danger', '&#9742;', T('Aramadan cik', 'Leave call'), function () { Call.leave(); }));
      // Butonlarin disina tiklayinca konusulan sohbete don
      mini.title = T('Sohbete don', 'Back to chat');
      mini.addEventListener('click', function (e) {
        if (e.target.closest('.dc-float-btn') || e.target === miniVideo) return;
        backToCall();
      });
      mini.appendChild(miniVideo);
      mini.appendChild(info);
      mini.appendChild(btns);
      document.body.appendChild(mini);
      window.addEventListener('resize', layout);
    }

    function open(href, push) {
      var u = toUrl(href); if (!u) return;
      build();
      var path = u.pathname + u.search + u.hash;
      if (frame.getAttribute('data-path') !== path) { frame.setAttribute('data-path', path); frame.src = path; }
      wrap.hidden = false;
      document.documentElement.classList.add('dc-browsing');
      layout();
      if (push !== false) history.pushState({ browse: path }, '', path);
      render();
    }

    function close(url, push) {
      if (isOpen()) {
        wrap.hidden = true;
        frame.removeAttribute('data-path');
        frame.src = 'about:blank';
        document.documentElement.classList.remove('dc-browsing');
        document.title = T('Sohbet', 'Chat') + ' - Watchly';
      }
      var m = url && /\/Sohbet\/(\d+)/i.exec(url);
      if (m) {
        var id = Number(m[1]);
        if (S.convs.has(id)) openConversation(id);
        else refreshConversation(id).then(function () { openConversation(id); }).catch(function () { });
      }
      if (push !== false) history.pushState(null, '', chatPath());
      render();
    }

    function backToCall() {
      var id = Call.conv;
      close();
      if (id && S.active !== id) {
        if (S.convs.has(id)) openConversation(id);
        else refreshConversation(id).then(function () { openConversation(id); }).catch(function () { });
        history.replaceState(null, '', chatPath());
      }
    }

    function onFrameLoad() {
      if (!isOpen()) return;
      try {
        var loc = frame.contentWindow.location;
        if (loc.href === 'about:blank') return;
        var path = loc.pathname + loc.search + loc.hash;
        frame.setAttribute('data-path', path);
        history.replaceState({ browse: path }, '', path);
        document.title = frame.contentDocument.title || document.title;
      } catch (e) { }
    }

    function render() {
      if (!mini) return;
      var inCall = !!Call.conv;
      mini.hidden = !(inCall && isOpen());
      if (mini.hidden) { if (miniTrack) { miniVideo.srcObject = null; miniTrack = null; } return; }
      var c = S.convs.get(Call.conv);
      mini.querySelector('.dc-float-title').textContent = c ? convTitle(c) : '';
      var n = Call.participants.length;
      mini.querySelector('.dc-float-status').textContent = n <= 1 ? T('Bekleniyor...', 'Waiting...') : T('Aramada', 'In call') + ' · ' + n + ' ' + T('kisi', 'people');
      mini.querySelector('.dc-f-mute').classList.toggle('off', Call.muted);
      mini.querySelector('.dc-f-deaf').classList.toggle('off', Call.deafened);
      mini.querySelector('.dc-f-screen').classList.toggle('on', !!Call.screen);
      var f = Call.featured();
      var t = f ? f.track : null;
      if (t !== miniTrack) {
        miniTrack = t;
        miniVideo.srcObject = t ? new MediaStream([t]) : null;
        if (t) miniVideo.play().catch(function () { });
      }
      miniVideo.hidden = !t;
      mini.classList.toggle('has-video', !!t);
    }

    // Arama bittiyse cercevedeki sayfaya normal sekilde gec
    setInterval(function () {
      if (isOpen() && !Call.conv) {
        var p = frame.getAttribute('data-path');
        location.href = p || chatPath();
        return;
      }
      render();
    }, 1000);

    // Aramadayken site ici linkler cercevede acilir
    document.addEventListener('click', function (e) {
      if (!Call.conv || e.defaultPrevented || e.button !== 0 || e.metaKey || e.ctrlKey || e.shiftKey || e.altKey) return;
      var a = e.target.closest && e.target.closest('a[href]');
      if (!a || (a.target && a.target !== '_self') || a.hasAttribute('download')) return;
      var raw = a.getAttribute('href') || '';
      if (!raw || raw.charAt(0) === '#' || /^(javascript|mailto|tel):/i.test(raw)) return;
      var u = toUrl(a.href); if (!u) return;
      if (/^\/(media|uploads|Sohbet\/Api)\//i.test(u.pathname)) return;
      e.preventDefault();
      if (CHAT_RE.test(u.pathname)) close(u.pathname);
      else open(u.href);
    });

    window.addEventListener('popstate', function (e) {
      if (e.state && e.state.browse) open(e.state.browse, false);
      else if (isOpen()) close(null, false);
    });

    window.WatchlyBrowse = { open: function (href) { open(href); }, close: function (url) { close(url); }, isOpen: isOpen };
    window.WatchlyBrowseRender = render;
    return { open: open, close: close, isOpen: isOpen, render: render };
  })();
  $('dcMusicBtn').addEventListener('click', function () { if (window.WatchlyMusic) window.WatchlyMusic.toggle(); });

  // Gelen arama
  var ringConv = null, ringTimeout = null;
  function showRing(convId, fromId) {
    if (Call.conv === convId) return;
    var c = S.convs.get(convId);
    var u = userById(fromId);
    ringConv = convId;
    fillAvatar($('dcRingAvatar'), u);
    $('dcRingName').textContent = c && c.isGroup ? convTitle(c) + ' — ' + u.userName : u.userName;
    $('dcRing').hidden = false;
    startRingTone();
    clearTimeout(ringTimeout);
    ringTimeout = setTimeout(hideRing, 30000);
    if (document.hidden && 'Notification' in window && Notification.permission === 'granted') {
      try { new Notification('Watchly', { body: u.userName + ' ' + T('seni ariyor', 'is calling you'), tag: 'call-' + convId }); } catch (e) { }
    }
  }
  function hideRing() { ringConv = null; $('dcRing').hidden = true; stopRingTone(); }
  $('dcRingAccept').addEventListener('click', function () {
    var c = ringConv; hideRing();
    if (c) { openConversation(c); Call.join(c, false); }
  });
  $('dcRingDecline').addEventListener('click', hideRing);

  // ------------------------------------------------------------------
  // Sunucudan gelen olaylar
  // ------------------------------------------------------------------
  conn.on('message', function (m) {
    var c = S.convs.get(m.c);
    if (!c) { refreshConversation(m.c); return; }
    var added = appendMessage(m);
    c.last = m;
    c.lastMessageAt = m.at;
    var mine = S.me && m.senderId === S.me.id;
    if (!mine && added && m.kind === 0) {
      if (S.active === m.c && !document.hidden) markReadSoon();
      else {
        c.unread = (c.unread || 0) + 1;
        beep([880], 0.08, 0.04);
        if (document.hidden && 'Notification' in window && Notification.permission === 'granted') {
          try { new Notification(userById(m.senderId).userName, { body: m.body || T('Fotograf', 'Photo'), tag: 'c' + m.c }); } catch (e) { }
        }
      }
    }
    var map = S.typing.get(m.c); if (map) map.delete(m.senderId);
    renderConvList();
    updateBadges();
    renderTyping();
  });

  conn.on('messageUpdated', replaceMessage);

  conn.on('typing', function (c, uid) {
    if (!S.typing.has(c)) S.typing.set(c, new Map());
    S.typing.get(c).set(uid, Date.now());
    if (S.active === c) renderTyping();
  });

  conn.on('read', function (c, uid, msgId) {
    var conv = S.convs.get(c); if (!conv) return;
    conv.reads = conv.reads || {};
    conv.reads[uid] = Math.max(conv.reads[uid] || 0, msgId);
    if (S.me && uid === S.me.id) { conv.unread = 0; renderConvList(); updateBadges(); }
    if (S.active === c) markSeen();
  });

  conn.on('presence', function (uid, online) {
    S.friends.forEach(function (f) { if (f.id === uid) f.online = online; });
    S.convs.forEach(function (c) { c.members.forEach(function (m) { if (m.id === uid) m.online = online; }); });
    document.querySelectorAll('[data-status-for="' + uid + '"]').forEach(function (d) { d.className = 'dc-status ' + (online ? 'on' : 'off'); });
    if (S.tab === 'online' && !$('dcFriends').hidden) renderFriends();
    if (S.active) { renderChatHeader(); renderMembers(); }
  });

  conn.on('friends', function () { loadBootstrap(); });
  conn.on('conversation', function (id) { refreshConversation(id); });
  conn.on('conversationRemoved', function (id) { S.convs.delete(id); if (S.active === id) showFriends(); else renderConvList(); });
  conn.on('call', function (c, participants) { Call.onCallUpdate(c, participants); });
  conn.on('ring', function (c, from) { if (!S.convs.has(c)) refreshConversation(c).then(function () { showRing(c, from); }); else showRing(c, from); });
  conn.on('callMoved', function (from, to) {
    if (Call.conv !== from) return;
    refreshConversation(to).then(function () {
      Call.leave(true).then(function () { openConversation(to); Call.join(to, false); });
    });
  });

  conn.onreconnecting(function () { toast(T('Baglanti koptu, yeniden baglaniliyor...', 'Reconnecting...')); });
  conn.onreconnected(function () {
    var wasInCall = Call.conv;
    loadBootstrap().then(function () {
      if (S.active) { S.messages.delete(S.active); openConversation(S.active); }
      if (wasInCall) { Call.leave(true).then(function () { Call.join(wasInCall, false); }); }
    });
  });

  // ------------------------------------------------------------------
  // Baslat
  // ------------------------------------------------------------------
  conn.start().then(loadBootstrap).then(function () {
    var a = Number(root.dataset.active);
    if (a && S.convs.has(a)) {
      openConversation(a);
      if (root.dataset.autojoin === '1') Call.join(a, false);
    } else {
      showFriends();
      if (S.incoming.length) document.querySelector('.dc-tab[data-tab="pending"]').click();
    }
    // Bildirim izni (bir kere, ilk etkilesimde)
    if ('Notification' in window && Notification.permission === 'default') {
      document.addEventListener('click', function ask() {
        Notification.requestPermission().catch(function () { });
        document.removeEventListener('click', ask);
      });
    }
  }).catch(function () {
    toast(T('Sohbete baglanilamadi. Sayfayi yenile.', 'Could not connect. Refresh the page.'));
  });
})();

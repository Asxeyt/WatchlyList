/*
 * Sitenin her sayfasinda (giris yapmissa): sohbet rozetleri, yeni mesaj bildirimi ve gelen arama.
 * Sohbet sayfasinda bu isi sohbet.js yapar.
 */
(function () {
  'use strict';
  if (window.__watchlySohbet || /^\/Sohbet/i.test(location.pathname) || !window.signalR) return;
  // Sohbet sayfasindaki cercevede (arama surerken gezinme): bildirimleri ust sayfa gosterir
  if (document.documentElement.classList.contains('embedded')) return;

  var lang = (document.documentElement.lang || 'tr') === 'en' ? 'en' : 'tr';
  function T(tr, en) { return lang === 'en' ? en : tr; }
  var count = 0;

  function setBadge(n) {
    count = Math.max(0, n);
    document.querySelectorAll('[data-badge="chat"]').forEach(function (x) {
      x.textContent = count > 99 ? '99+' : (count || '');
      x.classList.toggle('show', count > 0);
    });
  }

  function refresh() {
    fetch('/Social/Badges', { credentials: 'same-origin' })
      .then(function (r) { return r.ok ? r.json() : null; })
      .then(function (d) { if (d) setBadge(d.chat || 0); })
      .catch(function () { });
  }

  var box = null;
  function notify(text, href, actionText, sticky) {
    if (!box) {
      box = document.createElement('div');
      box.className = 'rt-toasts';
      document.body.appendChild(box);
    }
    var t = document.createElement('div');
    t.className = 'rt-toast' + (sticky ? ' rt-call' : '');
    var span = document.createElement('span');
    span.textContent = text;
    t.appendChild(span);
    if (href) {
      var a = document.createElement('a');
      a.href = href;
      a.textContent = actionText || T('Ac', 'Open');
      t.appendChild(a);
    }
    var x = document.createElement('button');
    x.type = 'button';
    x.textContent = '✕';
    x.setAttribute('aria-label', T('Kapat', 'Close'));
    x.addEventListener('click', function () { t.remove(); if (sticky && window.WatchlyRing) window.WatchlyRing.stop(); });
    t.appendChild(x);
    box.appendChild(t);
    setTimeout(function () { t.remove(); }, sticky ? 30000 : 6000);
  }

  var me = null;
  var conn = new signalR.HubConnectionBuilder()
    .withUrl('/hubs/sohbet')
    .withAutomaticReconnect()
    .configureLogging(signalR.LogLevel.None)
    .build();

  conn.on('message', function (m) {
    if (me !== null && m.senderId === me) return;
    if (m.kind !== 0) return;
    setBadge(count + 1);
    fetch('/Sohbet/Api/Sohbet/' + m.c, { credentials: 'same-origin' })
      .then(function (r) { return r.ok ? r.json() : null; })
      .then(function (c) {
        if (!c) return;
        var sender = c.members.find(function (x) { return x.id === m.senderId; });
        var name = sender ? sender.userName : '';
        notify(name + ': ' + (m.body ? m.body.slice(0, 80) : T('Fotograf', 'Photo')), '/Sohbet/' + m.c, T('Cevapla', 'Reply'));
      }).catch(function () { });
  });

  conn.on('ring', function (c, from) {
    fetch('/Sohbet/Api/Sohbet/' + c, { credentials: 'same-origin' })
      .then(function (r) { return r.ok ? r.json() : null; })
      .then(function (conv) {
        var u = conv && conv.members.find(function (x) { return x.id === from; });
        notify((u ? u.userName : T('Biri', 'Someone')) + ' ' + T('seni ariyor', 'is calling you'), '/Sohbet/' + c + '?katil=1', T('Katil', 'Join'), true);
        if (window.WatchlyRing) window.WatchlyRing.start(30000);
      }).catch(function () { });
  });

  conn.on('friends', refresh);

  refresh();
  conn.start().then(function () {
    return fetch('/Sohbet/Api/Baslangic', { credentials: 'same-origin' })
      .then(function (r) { return r.ok ? r.json() : null; })
      .then(function (d) { if (d && d.me) me = d.me.id; });
  }).catch(function () { setInterval(refresh, 60000); });
})();

// nsgHomeControl – the overview: shows what the devices do and sends what is pressed. The server knows the words; here are only the controls.
(function () {
  'use strict';
  var root = document.querySelector('[data-home]');
  if (!root) { return; }
  var token = root.querySelector('input[name="__RequestVerificationToken"]').value;
  var offline = root.querySelector('[data-offline]');
  var cards = {};
  var timer = 0, reading = false, failed = 0, quick = 0;

  // ---- one device

  function Card(el) {
    this.el = el;
    this.id = el.getAttribute('data-device');
    this.name = el.querySelector('.mat-card__title').textContent.trim();
    this.held = {};   // what was asked for and is not confirmed yet: key -> { value, until }
    this.touched = 0; // somebody moves a slider or types right now
    this.now = null;
    this.bind();
    this.show(JSON.parse(el.getAttribute('data-now')));
  }

  Card.prototype.find = function (name) { return this.el.querySelector('[data-' + name + ']'); };

  // A control shows what was asked for until the device has done it, so it does not jump back in between.
  Card.prototype.value = function (key) {
    var held = this.held[key];
    if (held && (this.now[key] === held.value || Date.now() > held.until)) { delete this.held[key]; held = null; }
    return held ? held.value : this.now[key];
  };

  Card.prototype.show = function (now) {
    var card = this;
    this.now = now;
    text(this.find('status'), now.status);
    text(this.find('climate'), now.climate);
    text(this.find('note'), now.note);
    this.find('busy').hidden = !now.busy;
    this.el.classList.toggle('is-off', !now.ready);
    var rules = this.find('rules');
    if (rules) {
      rules.hidden = !(now.why || now.observed);
      text(this.find('why'), now.why);
      text(this.find('observed'), now.observed);
      this.find('observed-row').hidden = !now.observed;
      this.find('resume').hidden = !now.byHand;
    }

    this.range('position', now);
    this.range('slats', now);

    var on = this.value('on'), power = this.find('on');
    if (power) { power.checked = on === true; power.disabled = !now.ready; }
    var usable = now.ready && on !== false;
    var mode = this.value('mode');
    this.el.querySelectorAll('[data-mode]').forEach(function (b) {
      b.setAttribute('aria-pressed', String(on === true && b.getAttribute('data-mode') === mode));
      b.disabled = !now.ready;
    });
    var hint = this.find('off-hint');
    if (hint) { hint.hidden = !(now.ready && on === false); }

    var target = this.find('target');
    if (target && Date.now() > this.touched) {
      var degrees = this.value('target');
      target.value = degrees === undefined ? '' : degrees;
      // Without a target temperature (fan only) there is nothing to set.
      target.disabled = !usable || mode === 'Fan';
      MatUi.refresh(target.closest('.mat-field'));
    }
    ['fan', 'air'].forEach(function (key) {
      var select = card.find(key);
      if (!select || document.activeElement === select && Date.now() < card.touched) { return; }
      var value = card.value(key);
      if (value === undefined) { select.selectedIndex = -1; } else { select.value = value; }
      select.disabled = !usable;
    });
    this.el.querySelectorAll('[data-send]').forEach(function (b) { b.disabled = !now.ready; });
    var my = this.find('my');
    if (my) { my.setAttribute('data-tip', 'my-Position' + (now.my ? ': ' + now.my : '')); }
  };

  Card.prototype.range = function (key, now) {
    var input = this.find(key);
    if (!input) { return; }
    input.disabled = !now.ready;
    if (Date.now() < this.touched) { return; }
    var value = this.value(key);
    input.value = value === undefined ? 0 : value;
    this.fill(key, value);
  };

  Card.prototype.fill = function (key, value) {
    var input = this.find(key);
    input.style.setProperty('--mat-range', input.value + '%');
    text(this.find(key + '-out'), value === undefined ? 'unbekannt' : value + ' %');
  };

  Card.prototype.bind = function () {
    var card = this;
    this.el.addEventListener('click', function (e) {
      if (e.target.closest('[data-resume]')) {
        post('/home/devices/' + card.id + '/resume').then(function (problem) { if (problem) { MatUi.toast(problem, { tone: 'danger' }); } }).then(soon);
        return;
      }
      var button = e.target.closest('[data-send],[data-mode]');
      if (!button || button.disabled) { return; }
      if (button.hasAttribute('data-send')) {
        var command = JSON.parse(button.getAttribute('data-send'));
        // After a stop, and on its way to the position in the motor, the device tells where it is.
        if (command.stop || command.my) { card.held = {}; }
        card.send(command);
      } else {
        var mode = button.getAttribute('data-mode');
        card.send(card.value('on') === true ? { mode: mode } : { on: true, mode: mode });
      }
    });

    ['position', 'slats'].forEach(function (key) {
      var input = card.find(key);
      if (!input) { return; }
      input.addEventListener('input', function () { card.touched = Date.now() + 5000; card.fill(key, +input.value); });
      input.addEventListener('change', function () {
        card.touched = 0;
        var command = {};
        command[key] = +input.value;
        // On its way down a blind closes its slats: with the height goes the angle they shall have at the end.
        var slats = key === 'position' && +input.value > 0 && card.find('slats') ? card.value('slats') : undefined;
        if (slats !== undefined) { command.slats = slats; }
        card.send(command);
      });
    });

    var power = this.find('on');
    if (power) { power.addEventListener('change', function () { card.send({ on: power.checked }); }); }

    var target = this.find('target');
    if (target) {
      var wait = 0;
      var later = function () {
        clearTimeout(wait);
        card.touched = Date.now() + 3000;
        // Several steps in a row are one command.
        wait = setTimeout(function () {
          card.touched = 0;
          if (target.value !== '' && target.checkValidity() && +target.value !== card.value('target')) { card.send({ target: +target.value }); }
          else { card.show(card.now); }
        }, 900);
      };
      target.addEventListener('input', later);
      target.addEventListener('change', later);
    }

    ['fan', 'air'].forEach(function (key) {
      var select = card.find(key);
      if (!select) { return; }
      select.addEventListener('focus', function () { card.touched = Date.now() + 15000; });
      select.addEventListener('blur', function () { card.touched = 0; });
      select.addEventListener('change', function () {
        card.touched = 0;
        var command = {};
        command[key] = select.value;
        card.send(command);
      });
    });
  };

  Card.prototype.send = function (command) {
    var card = this;
    Object.keys(command).forEach(function (key) { if (key !== 'stop' && key !== 'my') { card.held[key] = { value: command[key], until: Date.now() + 90000 }; } });
    this.now = Object.assign({}, this.now, { busy: true });
    this.show(this.now);
    post('/home/devices/' + this.id, command).then(function (problem) {
      if (!problem) { return; }
      card.held = {};
      card.show(Object.assign({}, card.now, { busy: false }));
      MatUi.toast(card.name + ': ' + problem, { tone: 'danger' });
    }).then(soon);
  };

  // ---- the server

  function post(url, body) {
    return fetch(url, {
      method: 'POST', credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json', 'RequestVerificationToken': token },
      body: JSON.stringify(body || {})
    }).then(function (r) {
      if (r.ok) { return null; }
      if (r.status === 401) { location.reload(); return null; }
      if (r.status === 429) { return 'Das waren zu viele Befehle auf einmal. Bitte warte einen Moment.'; }
      return r.json().then(function (a) { return a.problem; }, function () { return 'Der Befehl ist fehlgeschlagen.'; });
    }, function () { return 'nsgHomeControl ist nicht erreichbar. Der Befehl wurde nicht gesendet.'; });
  }

  function read() {
    if (reading || document.hidden) { return; }
    clearTimeout(timer);
    reading = true;
    fetch('/home/state', { credentials: 'same-origin', cache: 'no-store' }).then(function (r) {
      if (r.status === 401) { location.reload(); }
      if (!r.ok) { throw new Error('state ' + r.status); }
      return r.json();
    }).then(function (state) {
      failed = 0;
      offline.hidden = true;
      // Another device, name or room: the page is built by the server, so it comes anew.
      if (state.layout !== root.getAttribute('data-layout')) { location.reload(); return; }
      var busy = false;
      state.devices.forEach(function (d) {
        busy = busy || d.busy;
        if (cards[d.id]) { cards[d.id].show(d); }
      });
      if (busy) { quick = Math.max(quick, Date.now() + 2000); }
      if (state.top !== root.getAttribute('data-top')) { return top(state.top); }
    }).catch(function () {
      failed++;
      offline.hidden = failed < 3;
    }).then(function () {
      reading = false;
      timer = setTimeout(read, Date.now() < quick ? 1000 : 3000);
    });
  }

  function top(stamp) {
    return fetch('/?handler=Top', { credentials: 'same-origin', cache: 'no-store' }).then(function (r) { return r.ok ? r.text() : null; }).then(function (html) {
      if (html === null) { return; }
      root.querySelector('[data-top-area]').innerHTML = html;
      root.setAttribute('data-top', stamp);
    });
  }

  function soon() { quick = Date.now() + 8000; clearTimeout(timer); timer = setTimeout(read, 300); }

  function text(el, value) { if (el && el.textContent !== (value || '')) { el.textContent = value || ''; } }

  // ---- start

  root.querySelectorAll('[data-device]').forEach(function (el) { cards[el.getAttribute('data-device')] = new Card(el); });

  var up = document.querySelector('[data-blinds-up]');
  if (up) {
    up.addEventListener('click', function () {
      MatUi.confirm('Alle Außenjalousien fahren ganz hoch.', { title: 'Alle Jalousien hochfahren?', ok: 'Hochfahren' }).then(function (yes) {
        if (!yes) { return; }
        post('/home/blinds/up').then(function (problem) {
          MatUi.toast(problem || 'Alle Jalousien fahren hoch.', { tone: problem ? 'danger' : 'success' });
        }).then(soon);
      });
    });
  }

  // A scene says at once that it is on its way; how far the devices are, their cards tell.
  root.querySelectorAll('[data-scene]').forEach(function (button) {
    var name = '„' + button.getAttribute('data-name') + '“';
    button.addEventListener('click', function () {
      button.disabled = true;
      post('/home/scenes/' + button.getAttribute('data-scene')).then(function (problem) {
        MatUi.toast(problem ? name + ': ' + problem : name + ' ist gestartet.', { tone: problem ? 'danger' : 'success' });
        button.disabled = false;
      }).then(soon);
    });
  });

  // Pausing the rules: from the menu above, going on from the notice.
  document.addEventListener('click', function (e) {
    var button = e.target.closest('[data-automation]');
    if (!button) { return; }
    var hours = button.getAttribute('data-automation');
    post('/home/automation/' + hours).then(function (problem) {
      MatUi.toast(problem || (hours === '0' ? 'Die Automatik läuft wieder.' : 'Die Automatik ist pausiert.'), { tone: problem ? 'danger' : 'success' });
    }).then(soon);
  });

  document.addEventListener('visibilitychange', function () { if (!document.hidden) { read(); } });
  timer = setTimeout(read, 1000);
})();

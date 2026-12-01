// Near-real-time refresh by polling (docs/MESSAGING.md, "Inbox"). Without JavaScript nothing here runs and the pages stay as drawn
// (each has an "Actualizar" link or a reload, and no read receipt is sent). Driven by data attributes the server writes:
//  - [data-poll-url]: the inbox list. Asks for the rows with the last ETag; a 304 changes nothing, a 200 replaces the block's content.
//  - [data-version-url][data-version]: the chat of an open conversation. When the API's version differs (a new message, a status change,
//    an advisor assigned, the assistant taking over, the 24-hour window opening or closing), the page is fetched again and the chat is
//    replaced. A composer is replaced only while nobody is using it (none of its fields focused or holding typed text); one that was in use
//    is replaced on a later poll, once it is free, so the advisor never loses focus, cursor or text mid-sentence.
//  - [data-read-url]: posted when the page is visible to mark the customer's messages as read (only drawn when the company has it on), and
//    posted again after a refresh that brought a new message from the customer.
//  - textarea[data-typing-url]: "the advisor is typing", posted at most once every 20 seconds while the person types.
// Lifecycle: every element gets a generation token, so Blazor's enhanced navigation never starts a second loop or a second listener on it;
// a navigation aborts the requests in flight; errors back off exponentially (capped at 60 s); a 401 or 403 stops the loop and shows a hint
// to sign in again; polling pauses while the tab is hidden. Manual checklist: docs/MESSAGING.md, "Inbox".
(function () {
  'use strict';

  var TYPING_INTERVAL_MS = 20000;
  var MAX_BACKOFF_MS = 60000;
  var generation = 0;
  var controller = null;
  var timers = [];

  function stopAll() {
    timers.forEach(function (t) { clearTimeout(t); });
    timers = [];
    if (controller) {
      controller.abort();
    }
    controller = typeof AbortController === 'function' ? new AbortController() : null;
  }

  function signal() {
    return controller ? controller.signal : undefined;
  }

  // Each timer leaves the list when it fires, so a tab open for hours keeps only the timers still pending.
  function schedule(fn, ms) {
    var id = setTimeout(function () {
      var at = timers.indexOf(id);
      if (at >= 0) {
        timers.splice(at, 1);
      }
      fn();
    }, ms);
    timers.push(id);
  }

  function seconds(el) {
    var value = parseInt(el.getAttribute('data-poll-seconds') || '5', 10);
    return isNaN(value) || value < 2 ? 5 : value;
  }

  // Listeners and the read receipt are bound once per element for good (an element Blazor keeps across navigations is not bound twice).
  function bindOnce(el, kind) {
    var key = 'data-' + kind + '-bound';
    if (el.hasAttribute(key)) {
      return false;
    }
    el.setAttribute(key, '');
    return true;
  }

  // Loops are claimed per generation: init() of a new generation restarts them (the old ones see they are stale and stop).
  function claim(el, kind) {
    var key = 'data-' + kind + '-gen';
    if (el.getAttribute(key) === String(generation)) {
      return false;
    }
    el.setAttribute(key, String(generation));
    return true;
  }

  function antiforgery() {
    var token = document.querySelector('input[name="__RequestVerificationToken"]');
    var body = new FormData();
    if (token) {
      body.append('__RequestVerificationToken', token.value);
    }
    return body;
  }

  function signedOut(block) {
    if (block.querySelector('[data-testid="poll-signed-out"]')) {
      return;
    }
    var hint = document.createElement('p');
    hint.className = 'muted';
    hint.setAttribute('data-testid', 'poll-signed-out');
    hint.textContent = 'Tu sesión terminó o ya no tienes acceso: la lista dejó de actualizarse. Vuelve a iniciar sesión y recarga la página.';
    block.appendChild(hint);
  }

  // One polling loop: tick() returns a promise of the next delay (or null to stop). Pauses while hidden; backs off on errors.
  function loop(el, interval, tick, mine) {
    var failures = 0;

    function run() {
      if (mine !== generation || !document.body.contains(el)) {
        return;
      }
      if (document.hidden) {
        schedule(run, interval);
        return;
      }
      tick().then(function (outcome) {
        if (outcome === 'stop') {
          return;
        }
        failures = outcome === 'error' ? failures + 1 : 0;
        schedule(run, failures === 0 ? interval : Math.min(interval * Math.pow(2, failures), MAX_BACKOFF_MS));
      });
    }

    schedule(run, interval);
  }

  function outcomeOf(response, block) {
    if (response.status === 401 || response.status === 403) {
      signedOut(block);
      return 'stop';
    }
    return response.ok || response.status === 304 ? 'ok' : 'error';
  }

  function pollList(block, mine) {
    var etag = null;
    loop(block, seconds(block) * 1000, function () {
      var headers = { 'Accept': 'text/html' };
      if (etag) {
        headers['If-None-Match'] = etag;
      }
      return fetch(block.getAttribute('data-poll-url'), { headers: headers, credentials: 'same-origin', cache: 'no-cache', signal: signal() })
        .then(function (response) {
          var outcome = outcomeOf(response, block);
          if (response.status === 200) {
            etag = response.headers.get('ETag');
            return response.text().then(function (html) {
              if (mine === generation) {
                block.innerHTML = html;
              }
              return outcome;
            });
          }
          return outcome;
        })
        .catch(function () { return 'error'; });
    }, mine);
  }

  var COMPOSERS = ['[data-testid="composer"]', '[data-testid="template-composer"]'];

  // A composer is in use while one of its fields has the focus or holds text the person typed (a value the server drew is not typed text).
  function inUse(composer) {
    if (composer.contains(document.activeElement) && document.activeElement !== document.body) {
      return true;
    }
    return Array.prototype.some.call(composer.querySelectorAll('textarea, input[type="text"]'), function (field) {
      return field.value !== field.defaultValue;
    });
  }

  function anyInUse() {
    return COMPOSERS.some(function (selector) {
      var composer = document.querySelector(selector);
      return composer && inUse(composer);
    });
  }

  function lastInbound(root) {
    var inbound = root.querySelectorAll('[data-testid="chat-message"][data-direction="Inbound"]');
    return inbound.length ? inbound[inbound.length - 1].getAttribute('data-message-id') : null;
  }

  // Replaces the chat with the fresh page's, and each composer nobody is using. A composer in use is left as it is and the card is marked
  // stale, so a later poll fetches the page again (even without a new version) and replaces it once it is free.
  function refreshConversation(card, fresh) {
    var stale = false;
    COMPOSERS.forEach(function (selector) {
      var current = document.querySelector(selector);
      var next = fresh.querySelector(selector);
      if (!current || !next) {
        return;
      }
      if (inUse(current)) {
        stale = true;
      } else {
        current.replaceWith(document.importNode(next, true));
      }
    });

    var before = lastInbound(card);
    var freshCard = fresh.querySelector('[data-testid="chat-card"]');
    card.innerHTML = freshCard.innerHTML;
    card.setAttribute('data-version', freshCard.getAttribute('data-version') || '');
    if (freshCard.getAttribute('data-read-url')) {
      card.setAttribute('data-read-url', freshCard.getAttribute('data-read-url'));
    } else {
      card.removeAttribute('data-read-url');
    }
    if (stale) {
      card.setAttribute('data-composer-stale', '');
    } else {
      card.removeAttribute('data-composer-stale');
    }
    document.querySelectorAll('textarea[data-typing-url]').forEach(typing);

    // A new message from the customer arrived with this refresh: mark it as read too (the first receipt covered only what was drawn then).
    var after = lastInbound(card);
    if (after && after !== before && card.getAttribute('data-read-url')) {
      markRead(card);
    }
  }

  function pollConversation(card, mine) {
    var interval = seconds(card) * 1000;
    loop(card, interval, function () {
      return fetch(card.getAttribute('data-version-url'), { headers: { 'Accept': 'application/json' }, credentials: 'same-origin', cache: 'no-cache', signal: signal() })
        .then(function (response) {
          var outcome = outcomeOf(response, card);
          if (!response.ok) {
            return outcome;
          }
          return response.json().then(function (body) {
            // Same version: nothing to do, unless a composer was left stale and is free now (no page fetch while the person still types).
            if (!body || (body.version === card.getAttribute('data-version') && !(card.hasAttribute('data-composer-stale') && !anyInUse()))) {
              return outcome;
            }
            return fetch(location.href, { credentials: 'same-origin', cache: 'no-cache', signal: signal() })
              .then(function (page) { return page.ok ? page.text() : null; })
              .then(function (html) {
                var fresh = html ? new DOMParser().parseFromString(html, 'text/html') : null;
                if (fresh && fresh.querySelector('[data-testid="chat-card"]') && mine === generation) {
                  refreshConversation(card, fresh);
                }
                return outcome;
              });
          });
        })
        .catch(function () { return 'error'; });
    }, mine);
  }

  // Posts the read receipt once the tab is visible. One wait per card at most: a second call while hidden does not add a second listener.
  function markRead(card) {
    if (card.readPending) {
      return;
    }
    var post = function () {
      document.removeEventListener('visibilitychange', post);
      if (document.hidden) {
        card.readPending = true;
        document.addEventListener('visibilitychange', post);
        return;
      }
      card.readPending = false;
      var url = card.getAttribute('data-read-url');
      if (!url || !document.body.contains(card)) {
        return;
      }
      // Fire and forget: whatever happens, nothing changes for the advisor (the API logs a failure and waits before trying again).
      fetch(url, { method: 'POST', body: antiforgery(), credentials: 'same-origin', signal: signal() }).catch(function () { });
    };
    post();
  }

  function typing(area) {
    if (!bindOnce(area, 'typing')) {
      return;
    }
    var last = 0;
    area.addEventListener('input', function () {
      var now = Date.now();
      if (now - last < TYPING_INTERVAL_MS || !area.value.trim()) {
        return;
      }
      last = now;
      fetch(area.getAttribute('data-typing-url'), { method: 'POST', body: antiforgery(), credentials: 'same-origin', signal: signal() }).catch(function () { });
    });
  }

  function init() {
    generation += 1;
    var mine = generation;
    stopAll();
    document.querySelectorAll('[data-poll-url]').forEach(function (block) {
      if (claim(block, 'poll')) {
        pollList(block, mine);
      }
    });
    document.querySelectorAll('[data-version-url][data-version]').forEach(function (card) {
      if (claim(card, 'poll')) {
        pollConversation(card, mine);
      }
      if (card.getAttribute('data-read-url') && bindOnce(card, 'read')) {
        markRead(card);
      }
    });
    document.querySelectorAll('textarea[data-typing-url]').forEach(typing);
  }

  if (document.readyState === 'loading') { document.addEventListener('DOMContentLoaded', init); } else { init(); }
  if (window.Blazor && window.Blazor.addEventListener) { window.Blazor.addEventListener('enhancedload', init); }
})();

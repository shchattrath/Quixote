// Shared by every template. All data goes in as text, never as HTML.
window.qxt = (function () {
  var saved = null, revision = 0, key = "";
  var status = document.createElement("p");
  status.className = "status sub";
  status.setAttribute("role", "status");

  function h(tag, attrs) {
    var el = document.createElement(tag);
    for (var k in attrs || {}) if (attrs[k] !== undefined) el.setAttribute(k, attrs[k]);
    for (var i = 2; i < arguments.length; i++) {
      var c = arguments[i];
      if (Array.isArray(c)) c.forEach(function (n) { if (n) el.append(n); });
      else if (c || c === 0) el.append(typeof c === "object" ? c : String(c));
    }
    return el;
  }
  function list(v) { return Array.isArray(v) ? v : []; }
  // A choice only counts for the data it was made on.
  function hash(s) { for (var n = 5381, i = 0; i < s.length; i++) n = (n * 33) ^ s.charCodeAt(i); return String(n >>> 0); }

  function paint() {
    var chosen = saved && saved.for === key ? saved.choice : null;
    document.querySelectorAll("button[data-choice]").forEach(function (b) {
      b.setAttribute("aria-pressed", String(b.dataset.choice === chosen));
    });
    status.textContent = chosen ? "Saved. Reply in chat to continue." : "";
  }

  async function load() {
    var s = await window.quixote.getState();
    saved = s.state; revision = s.revision;
  }

  async function choose(id, label) {
    status.textContent = "Saving…";
    var next = { choice: id, label: label, for: key };
    try {
      var result;
      result = await window.quixote.commitState(next, revision);
      saved = next; revision = result.revision;
      paint();
    } catch (e) {
      // Never resend: the choice was made on what is now out of date.
      if (e.code === "STALE_REVISION") {
        await load().then(paint).catch(function () {});
        status.textContent = "This window changed. Please choose again.";
      } else status.textContent = "Could not save. Please try again.";
    }
  }

  function button(a, primary) {
    var id = String(a.id || a.label);
    var b = h("button", { type: "button", "data-choice": id, class: primary ? "primary" : undefined },
      a.label || id, a.detail ? h("div", { class: "sub" }, a.detail) : null);
    b.onclick = function () { choose(id, String(a.label || id)); };
    return b;
  }
  function actions(items) {
    return list(items).length ? h("div", { class: "actions" }, list(items).map(function (a) { return button(a, a.primary); })) : null;
  }

  function render(view) {
    var main = document.querySelector("main");
    window.quixote.onData(function (data) {
      var focused = document.activeElement && document.activeElement.dataset.choice;
      var next = hash(JSON.stringify(data || {}));
      var changed = key !== "" && key !== next;
      key = next;
      main.replaceChildren.apply(main, view(data || {}).filter(Boolean));
      // The status line stays in the page so screen readers hear it change.
      if (!status.isConnected) main.after(status);
      if (changed) { saved = null; load().then(paint).catch(function () {}); }
      paint();
      if (focused) main.querySelectorAll("button[data-choice]").forEach(function (b) { if (b.dataset.choice === focused) b.focus(); });
    });
    load().then(paint).catch(function () {});
  }

  return { h: h, list: list, button: button, actions: actions, render: render };
})();

(() => {
  const host = document.createElement('div');
  host.style.cssText = 'position:fixed;right:12px;top:56px;z-index:2147483646';
  const ui = host.attachShadow({mode:'closed'});
  ui.innerHTML = `<style>
  section{display:flex;gap:4px;background:#202427;padding:5px;border-radius:12px;box-shadow:0 2px 10px #0003}
  button{border:0;border-radius:8px;background:#373e43;color:white;font:13px system-ui;padding:7px;cursor:pointer}
  button[aria-pressed=true]{background:#116951}button:hover{filter:brightness(1.3)}
  output{display:block;max-width:240px;background:#202427;color:white;font:13px system-ui;border-radius:7px}
  output:not(:empty){padding:6px}</style>
  <section><button id="read">🔊 Read latest</button><button id="stop">Stop</button><button id="auto">Auto on</button><button id="hide" title="Collapse controls">−</button></section>
  <output aria-live="polite"></output>`;
  document.body.append(host);
  const el = id => ui.getElementById(id);
  let auto = true, url = '', baselineUntil = 0, candidate = '', since = 0, last = '', dirty = true;
  const status = text => { ui.querySelector('output').textContent = text; };
  function latest() {
    // The deployed web fork uses nested 86% / 100% / 100% incoming bubbles.
    // Outgoing copy frames are 84%. Do not read timestamps or artifact buttons.
    let bottom = -Infinity, text = '';
    for (const column of document.querySelectorAll('div')) {
      if (getComputedStyle(column).maxWidth !== '86%') continue;
      const frame = column.firstElementChild, bubble = frame?.firstElementChild;
      if (!bubble || getComputedStyle(frame).maxWidth !== '100%') continue;
      const style = getComputedStyle(bubble);
      if (style.borderTopLeftRadius !== '20px' || style.paddingLeft !== '14px' ||
          style.paddingTop !== '7px' || !bubble.getClientRects().length) continue;
      const rect = bubble.getBoundingClientRect();
      if (rect.bottom < 0 || rect.top >= innerHeight || rect.bottom < bottom) continue;
      const value = bubble.innerText.trim();
      if (value) { bottom = rect.bottom; text = value; }
    }
    return text;
  }
  async function send(action, text='') {
    try {
      const response = await chrome.runtime.sendMessage({action,text:text.slice(0,24000)});
      status(response?.error || response?.reason || 'Stopped');
    } catch { status('Reload Happy Web to reconnect the reader.'); }
  }
  function reset() {
    url = location.href; last = candidate = ''; dirty = true;
    baselineUntil = Date.now()+2500;
  }
  function toggle(value) {
    auto = value; el('auto').textContent = auto?'Auto on':'Auto off';
    el('auto').setAttribute('aria-pressed',String(auto)); reset();
  }
  chrome.storage.local.get({enabled:true}).then(x=>toggle(x.enabled));
  el('auto').onclick = () => { toggle(!auto); chrome.storage.local.set({enabled:auto}); };
  el('read').onclick = () => {
    last = candidate = latest();
    if (last) send('read',last); else status('Scroll to a Happy assistant reply first.');
  };
  el('stop').onclick = () => { last = candidate = latest(); send('stop'); };
  el('hide').onclick = () => {
    const small = el('hide').textContent === '−';
    for (const id of ['read','stop','auto']) el(id).style.display = small?'none':'';
    el('hide').textContent = small?'🔊':'−'; status('');
  };
  new MutationObserver(()=>dirty=true).observe(document.body,{subtree:true,childList:true,characterData:true});
  document.addEventListener('visibilitychange',reset);
  document.addEventListener('wheel',reset,{capture:true,passive:true});
  setInterval(()=>{
    if (url !== location.href) reset();
    if (!auto || document.hidden) return;
    const now = Date.now();
    if (dirty) {
      dirty = false;
      const next = latest();
      if (next !== candidate) { candidate = next; since = now; }
    }
    if (now < baselineUntil) { last = candidate; return; }
    if (candidate && candidate !== last && now-since >= 1500) {
      last = candidate; send('read',candidate);
    }
  },350);
})();

// Keeps the page still between scans. Without this, every scan loads a new page, and a code scanned during that
// moment would be lost without a sign. Scans wait in a queue and are sent one at a time. Each keeps its own key,
// so sending it again after a lost connection cannot count it twice. The page also works without this script.
const queue = [];
let busy = false;

const scanForm = () => document.querySelector('form[data-scan]');
const isOurs = form => form.matches('form[data-scan], form[data-stay]');

document.addEventListener('submit', event => {
  const form = event.target;
  if (!isOurs(form) || event.submitter?.name === 'Next') return;
  event.preventDefault();
  const body = new URLSearchParams(new FormData(form));
  if (event.submitter?.name) body.set(event.submitter.name, event.submitter.value);
  if (form.matches('[data-scan]')) {
    if (!body.get('Text').trim()) return;
    // One key for each press of Enter, made here because several can come from the same page.
    body.set('ScanKey', crypto.randomUUID?.() ?? newKey());
    form.elements.Text.value = '';
  }
  queue.push({ url: form.action, body });
  say();
  send();
});

async function send() {
  if (busy) return;
  busy = true;
  while (queue.length > 0) {
    let response;
    try {
      response = await fetch(queue[0].url, { method: 'POST', body: queue[0].body });
    } catch {
      say(true);
      await new Promise(resolve => setTimeout(resolve, 2000));
      continue;
    }
    const sent = queue.shift();
    const page = new DOMParser().parseFromString(await response.text(), 'text/html');
    // Finished elsewhere, signed out or refused: show that page as it is.
    if (!page.querySelector('form[data-scan]')) { location.assign(response.url); return; }
    show(page, response, sent);
  }
  busy = false;
}

function show(page, response, sent) {
  // Whatever was typed while waiting moves to the new field.
  const typing = document.activeElement === scanForm()?.elements.Text;
  const typed = scanForm()?.elements.Text.value ?? '';
  // The same for amounts and prices that this request did not carry. Scanning the next item must not drop them.
  const unsaved = [...document.querySelectorAll('form[data-stay] input[id]')].filter(i => i.value !== i.defaultValue && i.value !== sent.body.get(i.name));
  const at = unsaved.find(i => i === document.activeElement)?.id;
  document.querySelector('main').replaceWith(page.querySelector('main'));
  for (const old of unsaved) { const field = document.getElementById(old.id); if (field) field.value = old.value; }
  if (response.redirected) history.replaceState(null, '', response.url);
  const field = scanForm().elements.Text;
  field.value = typed;
  const next = at ? document.getElementById(at) : queue.length > 0 || typed ? field : document.querySelector('main [autofocus]') ?? (typing ? field : null);
  next?.focus();
  say();
}

function say(offline = false) {
  const status = document.querySelector('[data-waiting]');
  if (!status) return;
  status.hidden = queue.length === 0;
  status.textContent = queue.length === 0 ? '' : (offline ? status.dataset.offline : status.dataset.waiting).replace('#', queue.length);
}

// Leaving with unsent scans would lose them.
addEventListener('beforeunload', event => { if (queue.length > 0) event.preventDefault(); });

// randomUUID exists only on secure pages. A shop may open the app by plain address on its own network.
function newKey() {
  const b = crypto.getRandomValues(new Uint8Array(16));
  b[6] = b[6] & 15 | 64; b[8] = b[8] & 63 | 128;
  const h = [...b].map(x => x.toString(16).padStart(2, '0')).join('');
  return `${h.slice(0, 8)}-${h.slice(8, 12)}-${h.slice(12, 16)}-${h.slice(16, 20)}-${h.slice(20)}`;
}
